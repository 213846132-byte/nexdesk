import crypto from 'node:crypto';
import http from 'node:http';
import type { AddressInfo } from 'node:net';
import { WebSocket, WebSocketServer } from 'ws';
import {
  ALL_PERMISSION_SCOPES,
  DEFAULT_ASSIST_SCOPES,
  NXV1_MAX_PAYLOAD_BYTES,
  RTC_OFFER_INTERVAL_MS,
  watchLiveness,
  parseVideoRelay,
  REQUIRED_SCOPE_BY_METHOD,
  assessCommandRisk,
  formatHostForUrl,
  generateAssistCode,
  generateAssistPin,
  hasRequiredScope,
  normalizeAssistCode,
} from '@nexdesk/protocol';
import type {
  AgentMode,
  AssistInvite,
  AuditEvent,
  DeviceInfo,
  EndpointKind,
  NetworkEndpoint,
  PermissionScope,
  RiskLevel,
  RpcMethod,
  RpcRequestFrame,
  RpcResponseFrame,
  StreamCapabilities,
  TrustGrantPayload,
  WireMessage,
} from '@nexdesk/protocol';
import { AccountError, AccountStore, LEGACY_OWNER_ID, type ResolvedOwner } from './accounts.js';
import { createStateStore } from './store.js';
import type { PersistedAuditEvent, PersistedDevice, TrustedBinding } from './store.js';

export const SIGNALING_SERVER_VERSION = '0.1.0';

const DEFAULT_PORT = 18790;
const DEFAULT_OWNER_TOKEN = 'nexdesk-dev-token';
const DEFAULT_ASSIST_TTL_MS = 30 * 60 * 1000;
const DEFAULT_ASSIST_APPROVAL_TIMEOUT_MS = 60 * 1000;
const TRUST_VERIFICATION_TIMEOUT_MS = 10_000;
const DEFAULT_MAX_AUDIT_EVENTS = 500;
const DEFAULT_DIRECT_TOKEN_TTL_MS = 12 * 60 * 60 * 1000;
const DEFAULT_MAX_PERSISTED_AUDIT_EVENTS = 500;
const MAX_ASSIST_PIN_ATTEMPTS = 5;
const MAX_WS_PAYLOAD_BYTES = 32 * 1024 * 1024;

const VALID_SCOPES = new Set<string>(ALL_PERMISSION_SCOPES);
const ENDPOINT_KINDS = new Set<EndpointKind>(['ipv6', 'ipv4_lan', 'easytier', 'tailscale', 'relay']);
const PLATFORMS = new Set<DeviceInfo['platform']>(['win32', 'android', 'linux', 'darwin']);

const CORS_HEADERS: Record<string, string> = {
  'access-control-allow-origin': '*',
  'access-control-allow-methods': 'GET,POST,OPTIONS',
  'access-control-allow-headers': 'Authorization,Content-Type',
  'access-control-max-age': '86400',
};

export interface SignalingServerOptions {
  /** Bind host. Defaults to NEXDESK_HOST or "::". */
  host?: string;
  /** Bind port. Defaults to NEXDESK_PORT or 18790. Use 0 for a random port in tests. */
  port?: number;
  /** Shared owner token. Defaults to NEXDESK_OWNER_TOKEN or "nexdesk-dev-token". */
  ownerToken?: string;
  /** How long an assist code/PIN stays valid. Defaults to 30 minutes. */
  assistTtlMs?: number;
  /** How long an assist request waits for the host decision. Defaults to 60 seconds. */
  assistApprovalTimeoutMs?: number;
  /** Number of audit events retained. Defaults to 500. */
  maxAuditEvents?: number;
  /** Optional directory for restoring/persisting owned device history and audit events. */
  dataDir?: string;
  /** Lifetime of a direct session ticket. Defaults to 12 hours. */
  directTokenTtlMs?: number;
  /** Optional diagnostic logger. */
  logger?: (message: string) => void;
}

export interface SignalingAddress {
  host: string;
  port: number;
  family: string;
  ipv6: boolean;
  httpUrl: string;
  wsUrl: string;
}

export interface SignalingStats {
  agentsOnline: number;
  controllersOnline: number;
  ownerControllers: number;
  activeSessions: number;
  pendingSessions: number;
  assistCodesActive: number;
  auditEventCount: number;
  uptimeSec: number;
  boundHost: string;
  boundPort: number;
  ipv6: boolean;
}

export interface SignalingServer {
  server: http.Server;
  wss: WebSocketServer;
  start(): Promise<SignalingAddress>;
  stop(): Promise<void>;
  getStats(): SignalingStats;
  getDevices(): DeviceInfo[];
  getAuditEvents(): AuditEvent[];
}

type SessionKind = 'owned' | 'assist' | 'trusted';
type SessionStatus = 'pending' | 'active';

interface AgentState {
  routeMeasure?: boolean;
  rtc?: boolean;
  ws: WebSocket;
  deviceId: string;
  name: string;
  hostname: string;
  platform: DeviceInfo['platform'];
  arch: string;
  osVersion: string;
  mode: AgentMode;
  ownerId?: string;
  accountTokenHash?: string;
  allowAssistCode: boolean;
  identityHash?: string;
  macAddresses?: string[];
  endpoints: NetworkEndpoint[];
  stream: StreamCapabilities;
  directControlPort?: number;
  registeredAt: number;
  lastSeenAt: number;
  remoteAddress?: string;
  assistCode?: string;
  activeSessionId?: string;
}

interface ControllerState {
  binaryVideo: boolean;
  ws: WebSocket;
  controllerId: string;
  label: string;
  ownerId?: string;
  accountTokenHash?: string;
  legacy: boolean;
  authedAt: number;
}

interface AssistRecord {
  code: string;
  pin: string;
  deviceId: string;
  expiresAt: number;
  failedAttempts: number;
}

interface SessionState {
  sessionId: string;
  requestId: string;
  kind: SessionKind;
  status: SessionStatus;
  deviceId: string;
  controller: WebSocket;
  videoNeedsKeyframe?: boolean;
  negotiation?: string;
  lastOfferAt?: number;
  controllerId: string;
  controllerLabel: string;
  requestedScopes: PermissionScope[];
  grantedScopes: PermissionScope[];
  createdAt: number;
  assistCode?: string;
  directToken?: string;
  directTokenExpiresAt?: number;
  approvalTimer?: ReturnType<typeof setTimeout>;
  trustedRequestId?: string;
  trustId?: string;
}

interface PendingRpc {
  requestId: string;
  sessionId: string;
  deviceId: string;
  controller: WebSocket;
  actor: string;
  method: RpcMethod;
  riskLevel: RiskLevel;
  summary: string;
  startedAt: number;
  internal?: boolean;
  timeout?: ReturnType<typeof setTimeout>;
  resolve?: (response: RpcResponseFrame) => void;
}

interface BindingInfo {
  host: string;
  port: number;
  family: string;
  ipv6: boolean;
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function isNonEmptyString(value: unknown): value is string {
  return typeof value === 'string' && value.trim().length > 0;
}

function isOpen(ws: WebSocket): boolean {
  return ws.readyState === WebSocket.OPEN;
}

function secureEqualString(left: string, right: string): boolean {
  const leftBuffer = Buffer.from(left, 'utf8');
  const rightBuffer = Buffer.from(right, 'utf8');
  if (leftBuffer.length !== rightBuffer.length) {
    return false;
  }
  return crypto.timingSafeEqual(leftBuffer, rightBuffer);
}

function hashSecret(secret: string): string {
  return crypto.createHash('sha256').update(secret).digest('hex');
}

function sanitizeScopes(input: unknown, fallback: readonly PermissionScope[]): PermissionScope[] {
  if (!Array.isArray(input)) {
    return [...fallback];
  }
  const result: PermissionScope[] = [];
  for (const item of input) {
    if (typeof item === 'string' && VALID_SCOPES.has(item) && !result.includes(item as PermissionScope)) {
      result.push(item as PermissionScope);
    }
  }
  return result;
}

function parseEndpoints(input: unknown): NetworkEndpoint[] {
  if (!Array.isArray(input)) {
    return [];
  }
  const endpoints: NetworkEndpoint[] = [];
  for (const item of input) {
    if (!isRecord(item)) {
      continue;
    }
    const kind = item.kind;
    const host = item.host;
    const port = item.port;
    if (
      typeof kind !== 'string' ||
      !ENDPOINT_KINDS.has(kind as EndpointKind) ||
      !isNonEmptyString(host) ||
      typeof port !== 'number' ||
      !Number.isInteger(port) ||
      port <= 0 ||
      port > 65535
    ) {
      continue;
    }
    const endpoint: NetworkEndpoint = {
      kind: kind as EndpointKind,
      host: host.trim(),
      port,
      priority: typeof item.priority === 'number' && Number.isFinite(item.priority) ? item.priority : 100,
    };
    if (typeof item.interfaceName === 'string' && item.interfaceName.trim()) {
      endpoint.interfaceName = item.interfaceName.trim();
    }
    if (typeof item.rttMs === 'number' && Number.isFinite(item.rttMs)) {
      endpoint.rttMs = item.rttMs;
    }
    endpoints.push(endpoint);
  }
  return endpoints;
}

function parseStreamCapabilities(input: unknown): StreamCapabilities {
  const raw = isRecord(input) ? input : {};
  const codecs = Array.isArray(raw.codecs)
    ? raw.codecs.filter((codec): codec is string => typeof codec === 'string')
    : [];
  const stream: StreamCapabilities = {
    apolloInstalled: raw.apolloInstalled === true,
    apolloRunning: raw.apolloRunning === true,
    apolloPort:
      typeof raw.apolloPort === 'number' && Number.isInteger(raw.apolloPort) && raw.apolloPort > 0
        ? raw.apolloPort
        : 47989,
    virtualDisplayAvailable: raw.virtualDisplayAvailable === true,
    codecs,
    maxFps: typeof raw.maxFps === 'number' && raw.maxFps > 0 ? raw.maxFps : 60,
    supports444: raw.supports444 === true,
    supportsHdr: raw.supportsHdr === true,
  };
  if (typeof raw.moonlightPath === 'string' && raw.moonlightPath.trim()) {
    stream.moonlightPath = raw.moonlightPath;
  }
  if (typeof raw.apolloWebUrl === 'string' && raw.apolloWebUrl.trim()) {
    stream.apolloWebUrl = raw.apolloWebUrl;
  }
  return stream;
}

function parsePlatform(value: unknown): DeviceInfo['platform'] {
  return typeof value === 'string' && PLATFORMS.has(value as DeviceInfo['platform'])
    ? (value as DeviceInfo['platform'])
    : 'win32';
}

function isRpcMethod(value: unknown): value is RpcMethod {
  return typeof value === 'string' && Object.prototype.hasOwnProperty.call(REQUIRED_SCOPE_BY_METHOD, value);
}

function riskForRequest(method: RpcMethod, params: unknown): RiskLevel {
  if (method === 'shell.exec' && isRecord(params) && typeof params.command === 'string') {
    return assessCommandRisk(params.command).level;
  }
  return 'safe';
}

function summarizeRequest(method: RpcMethod, params: unknown): string {
  if (method === 'shell.exec' && isRecord(params) && typeof params.command === 'string') {
    return params.command.trim().slice(0, 200);
  }
  if (isRecord(params) && typeof params.path === 'string') {
    return `${method}: ${params.path.slice(0, 160)}`;
  }
  return method;
}

function normalizeAuditEvent(
  raw: Record<string, unknown>,
  fallbackDeviceId: string,
  fallbackSessionId: string,
): AuditEvent {
  const riskLevel: RiskLevel =
    raw.riskLevel === 'blocked' || raw.riskLevel === 'confirm' ? raw.riskLevel : 'safe';
  const status = raw.status === 'denied' || raw.status === 'error' ? raw.status : 'ok';
  const event: AuditEvent = {
    id: isNonEmptyString(raw.id) ? raw.id : crypto.randomUUID(),
    timestamp: typeof raw.timestamp === 'number' && Number.isFinite(raw.timestamp) ? raw.timestamp : Date.now(),
    deviceId: isNonEmptyString(raw.deviceId) ? raw.deviceId : fallbackDeviceId,
    sessionId: isNonEmptyString(raw.sessionId) ? raw.sessionId : fallbackSessionId,
    actor: isNonEmptyString(raw.actor) ? raw.actor : 'unknown',
    method: isNonEmptyString(raw.method) ? raw.method : 'unknown',
    summary: typeof raw.summary === 'string' ? raw.summary : '',
    riskLevel,
    status,
  };
  if (typeof raw.durationMs === 'number' && Number.isFinite(raw.durationMs)) {
    event.durationMs = raw.durationMs;
  }
  if (typeof raw.errorMessage === 'string' && raw.errorMessage) {
    event.errorMessage = raw.errorMessage;
  }
  return event;
}

function isIpv6Family(family: string, host: string): boolean {
  return family === 'IPv6' || family === '6' || host.includes(':');
}

/**
 * Create a NexDesk signaling & coordination server.
 *
 * The returned HTTP server is not listening until `start()` is called.
 */
export function createSignalingServer(options: SignalingServerOptions = {}): SignalingServer {
  const configuredHost = options.host ?? (process.env.NEXDESK_HOST || '::');
  const configuredPort = options.port ?? Number(process.env.NEXDESK_PORT || DEFAULT_PORT);
  const port = Number.isInteger(configuredPort) && configuredPort >= 0 && configuredPort <= 65535
    ? configuredPort
    : DEFAULT_PORT;
  const ownerToken = options.ownerToken ?? process.env.NEXDESK_OWNER_TOKEN ?? DEFAULT_OWNER_TOKEN;
  const assistTtlMs = options.assistTtlMs ?? DEFAULT_ASSIST_TTL_MS;
  const assistApprovalTimeoutMs = options.assistApprovalTimeoutMs ?? DEFAULT_ASSIST_APPROVAL_TIMEOUT_MS;
  const maxAuditEvents = options.maxAuditEvents ?? DEFAULT_MAX_AUDIT_EVENTS;
  const directTokenTtlMs = options.directTokenTtlMs ?? DEFAULT_DIRECT_TOKEN_TTL_MS;
  const dataDir = options.dataDir ?? process.env.NEXDESK_DATA_DIR;
  const store = dataDir ? createStateStore(dataDir) : undefined;
  const accounts = new AccountStore(dataDir, ownerToken);
  const logger = options.logger ?? ((message: string) => console.warn(message));

  const createdAt = Date.now();
  let startedAt: number | null = null;
  let binding: BindingInfo | null = null;
  let startPromise: Promise<SignalingAddress> | null = null;
  let stopPromise: Promise<void> | null = null;

  const agents = new Map<string, AgentState>();
  const agentsBySocket = new Map<WebSocket, AgentState>();
  const controllers = new Map<WebSocket, ControllerState>();
  const sessions = new Map<string, SessionState>();
  const assistCodes = new Map<string, AssistRecord>();
  const pendingRpc = new Map<string, PendingRpc>();
  const auditEvents: PersistedAuditEvent[] = [];
  const offlineDevices = new Map<string, PersistedDevice>();
  const trustedBindings = new Map<string, Map<string, TrustedBinding>>();
  const pendingTrust = new Map<string, SessionState>();
  const remoteAddresses = new Map<WebSocket, string>();
  let stateLoaded = false;
  let persistenceTask: Promise<void> = Promise.resolve();

  const server = http.createServer((req, res) => {
    handleHttpRequest(req, res);
  });

  const wss = new WebSocketServer({
    noServer: true,
    clientTracking: true,
    maxPayload: MAX_WS_PAYLOAD_BYTES,
  });

  server.on('error', (error) => {
    logger(`[signaling] http server error: ${error.message}`);
  });

  server.on('upgrade', (req, socket, head) => {
    let pathname = '/';
    try {
      pathname = new URL(req.url ?? '/', 'http://localhost').pathname;
    } catch {
      pathname = '/';
    }
    if (pathname !== '/ws' && pathname !== '/ws/') {
      socket.write('HTTP/1.1 404 Not Found\r\nConnection: close\r\nContent-Length: 0\r\n\r\n');
      socket.destroy();
      return;
    }
    wss.handleUpgrade(req, socket, head, (ws) => {
      wss.emit('connection', ws, req);
    });
  });

  wss.on('connection', (ws, req) => {
    watchLiveness(ws);
    const remoteAddress = req.socket.remoteAddress;
    if (remoteAddress) {
      remoteAddresses.set(ws, remoteAddress);
    }

    ws.on('message', (data, isBinary) => {
      if (isBinary) {
        const frame = Buffer.isBuffer(data) ? parseVideoRelay(data) : undefined;
        if (!frame) return;
        const session = sessions.get(frame.sessionId);
        if (!session || session.status !== 'active' || agentsBySocket.get(ws)?.deviceId !== session.deviceId ||
            !controllers.get(session.controller)?.binaryVideo || !isOpen(session.controller) ||
            !hasRequiredScope(session.grantedScopes, 'video.start')) return;
        if (session.controller.bufferedAmount > 4 * 1024 * 1024) {
          session.videoNeedsKeyframe = true;
          return;
        }
        if (session.videoNeedsKeyframe && !frame.header.keyFrame) return;
        session.controller.send(data, {binary: true});
        session.videoNeedsKeyframe = false;
        return;
      }
      let parsed: unknown;
      try {
        parsed = JSON.parse(data.toString());
      } catch {
        sendError(ws, 'BAD_JSON', 'Message must be valid JSON');
        return;
      }
      if (!isRecord(parsed) || typeof parsed.type !== 'string') {
        sendError(ws, 'BAD_MESSAGE', 'Message must be an object with a string type');
        return;
      }
      const frame = parsed as unknown as WireMessage;
      try {
        dispatchFrame(ws, frame);
      } catch (error) {
        const message = error instanceof Error ? error.message : String(error);
        logger(`[signaling] failed to handle ${frame.type}: ${message}`);
        sendError(ws, 'INTERNAL_ERROR', 'Failed to process signaling frame');
      }
    });

    ws.on('error', (error) => {
      logger(`[signaling] websocket error: ${error.message}`);
    });

    ws.on('close', () => {
      handleSocketClosed(ws);
    });
  });

  // ============================================================
  // HTTP
  // ============================================================

  function handleHttpRequest(req: http.IncomingMessage, res: http.ServerResponse): void {
    for (const [name, value] of Object.entries(CORS_HEADERS)) {
      res.setHeader(name, value);
    }

    if (req.method === 'OPTIONS') {
      res.writeHead(204);
      res.end();
      return;
    }

    let url: URL;
    try {
      url = new URL(req.url ?? '/', 'http://localhost');
    } catch {
      writeJson(res, 400, { error: 'bad_request' });
      return;
    }

    if (url.pathname.startsWith('/api/accounts/')) {
      res.setHeader('cache-control', 'no-store');
      void handleAccountRequest(req, res, url.pathname);
      return;
    }

    if (req.method === 'POST' && url.pathname === '/api/wol') {
      const owner = resolveHttpOwner(req, url);
      if (!owner) {
        writeJson(res, 401, { error: 'unauthorized' });
        return;
      }
      void handleWolRequest(req, res, owner.ownerId);
      return;
    }

    if (req.method !== 'GET') {
      writeJson(res, 405, { error: 'method_not_allowed' });
      return;
    }

    if (url.pathname === '/health') {
      const stats = getStats();
      writeJson(res, 200, {
        ok: true,
        version: SIGNALING_SERVER_VERSION,
        uptimeSec: stats.uptimeSec,
        agentsOnline: stats.agentsOnline,
        activeSessions: stats.activeSessions,
      });
      return;
    }

    if (url.pathname === '/api/devices') {
      const owner = resolveHttpOwner(req, url);
      if (!owner) {
        writeJson(res, 401, { error: 'unauthorized' });
        return;
      }
      writeJson(res, 200, { devices: getOwnedDevices(owner.ownerId) });
      return;
    }

    if (url.pathname === '/api/audit') {
      const owner = resolveHttpOwner(req, url);
      if (!owner) {
        writeJson(res, 401, { error: 'unauthorized' });
        return;
      }
      const events = auditEvents.filter((event) => auditVisibleTo(event, owner.ownerId))
        .map(({ ownerIds: _ownerIds, ...event }) => event);
      writeJson(res, 200, { events });
      return;
    }

    if (url.pathname === '/api/stats') {
      if (resolveHttpOwner(req, url)?.ownerId !== LEGACY_OWNER_ID) {
        writeJson(res, 401, { error: 'unauthorized' });
        return;
      }
      writeJson(res, 200, getStats());
      return;
    }

    writeJson(res, 404, { error: 'not_found' });
  }

  function writeJson(res: http.ServerResponse, statusCode: number, body: unknown): void {
    const payload = JSON.stringify(body);
    res.writeHead(statusCode, {
      'content-type': 'application/json; charset=utf-8',
      'content-length': Buffer.byteLength(payload),
    });
    res.end(payload);
  }

  function bearerToken(req: http.IncomingMessage): string | undefined {
    return /^Bearer\s+(\S+)$/i.exec(req.headers.authorization?.trim() ?? '')?.[1];
  }

  function resolveHttpOwner(req: http.IncomingMessage, url: URL): ResolvedOwner | null {
    const bearer = accounts.resolveOwner(bearerToken(req));
    if (bearer) return bearer;
    const legacy = accounts.resolveOwner(url.searchParams.get('token'));
    return legacy?.ownerId === LEGACY_OWNER_ID ? legacy : null;
  }

  function disconnectAccountTokens(hashes: string[]): void {
    const revoked = new Set(hashes);
    const sockets = new Set([...agentsBySocket.values(), ...controllers.values()]
      .filter((connection) => connection.accountTokenHash && revoked.has(connection.accountTokenHash))
      .map((connection) => connection.ws));
    for (const socket of sockets) {
      handleSocketClosed(socket);
      socket.close(4003, 'account token revoked');
    }
  }

  async function handleAccountRequest(
    req: http.IncomingMessage, res: http.ServerResponse, pathname: string,
  ): Promise<void> {
    const token = bearerToken(req) ?? '';
    const source = req.socket.remoteAddress ?? 'unknown';
    try {
      switch (req.method + ' ' + pathname) {
        case 'GET /api/accounts/status':
          writeJson(res, 200, { ok: true, ...accounts.status() });
          return;
        case 'GET /api/accounts/me': {
          const account = accounts.resolveOwner(bearerToken(req))?.account;
          if (!account) throw new AccountError(401, '账号令牌无效');
          writeJson(res, 200, { ok: true, account });
          return;
        }
        case 'GET /api/accounts/security': {
          writeJson(res, 200, { ok: true, ...accounts.security(token) });
          return;
        }
        case 'POST /api/accounts/logout': {
          if (!token || !accounts.revoke(token)) throw new AccountError(401, '账号令牌无效');
          disconnectAccountTokens([hashSecret(token)]);
          writeJson(res, 200, { ok: true });
          return;
        }
        case 'POST /api/accounts/devices/revoke':
        case 'POST /api/accounts/recovery-code':
        case 'POST /api/accounts/reset':
        case 'POST /api/accounts/register':
        case 'POST /api/accounts/login': {
          const chunks: Buffer[] = [];
          let size = 0;
          for await (const chunk of req) {
            const buffer = Buffer.from(chunk);
            size += buffer.length;
            if (size > 8192) throw new AccountError(413, '请求体过大');
            chunks.push(buffer);
          }
          let input: unknown;
          try {
            input = JSON.parse(Buffer.concat(chunks).toString('utf8'));
          } catch {
            throw new AccountError(400, '请求体必须是 JSON 对象');
          }
          if (!isRecord(input)) throw new AccountError(400, '请求体必须是 JSON 对象');
          if (pathname.endsWith('/devices/revoke')) {
            disconnectAccountTokens([accounts.revokeDevice(token, input.deviceId)]);
            writeJson(res, 200, { ok: true });
            return;
          }
          if (pathname.endsWith('/recovery-code')) {
            const recoveryCode = accounts.generateRecoveryCode(token, input.password, source);
            writeJson(res, 200, { ok: true, recoveryCode });
            return;
          }
          if (pathname.endsWith('/reset')) {
            disconnectAccountTokens(accounts.reset(input, source));
            writeJson(res, 200, { ok: true });
            return;
          }
          const register = pathname.endsWith('/register');
          const result = register ? accounts.register(input) : accounts.login(input, source);
          writeJson(res, register ? 201 : 200, { ok: true, ...result });
          return;
        }
        default:
          writeJson(res, 404, { ok: false, error: '接口不存在' });
      }
    } catch (error) {
      if (error instanceof AccountError) {
        writeJson(res, error.status, { ok: false, error: error.message });
      } else {
        logger('[signaling] account request failed');
        writeJson(res, 500, { ok: false, error: '账号中心暂时不可用' });
      }
    }
  }

  async function handleWolRequest(
    req: http.IncomingMessage, res: http.ServerResponse, ownerId: string,
  ): Promise<void> {
    let rawBody = '';
    try {
      for await (const chunk of req) {
        rawBody += chunk.toString();
        if (Buffer.byteLength(rawBody) > 64 * 1024) {
          writeJson(res, 413, { error: 'payload_too_large' });
          return;
        }
      }
      const body: unknown = rawBody ? JSON.parse(rawBody) : {};
      if (!isRecord(body)) {
        writeJson(res, 400, { error: 'bad_request', message: 'Expected a JSON object' });
        return;
      }
      const targetId = isNonEmptyString(body.deviceId) ? body.deviceId.trim() : undefined;
      const target = targetId ? (agents.get(targetId)?.mode === 'owned'
        ? toPersistedDevice(agents.get(targetId)!)
        : offlineDevices.get(targetId)) : undefined;
      if (targetId && (!target || target.mode === 'assist' || (target.ownerId ?? LEGACY_OWNER_ID) !== ownerId)) {
        writeJson(res, 404, { error: 'device_not_found' });
        return;
      }
      const mac = isNonEmptyString(body.mac) ? body.mac.trim() : target?.macAddresses?.[0];
      if (!mac || !isValidMac(mac)) {
        writeJson(res, 400, { error: 'bad_request', message: 'A valid mac or known deviceId is required' });
        return;
      }
      const relayId = isNonEmptyString(body.relayDeviceId) ? body.relayDeviceId.trim() : undefined;
      const candidates = [...agents.values()].filter((candidate) =>
        candidate.mode === 'owned' && candidate.ownerId === ownerId &&
        candidate.deviceId !== targetId && isOpen(candidate.ws) &&
        (!target || shareLocalNetwork(target.endpoints, candidate.endpoints)));
      const relay = relayId ? candidates.find((candidate) => candidate.deviceId === relayId) : candidates[0];
      if (!relay) {
        writeJson(res, 404, { error: 'relay_unavailable' });
        return;
      }
      const params = {
        mac,
        ...(isNonEmptyString(body.broadcast) ? { broadcast: body.broadcast.trim() } : {}),
        ...(typeof body.port === 'number' && Number.isInteger(body.port) && body.port >= 1 && body.port <= 65535
          ? { port: body.port }
          : {}),
      };
      const rpcResponse = await sendInternalWol(relay, params);
      if (rpcResponse.ok) {
        writeJson(res, 200, { ok: true, relayDeviceId: relay.deviceId, result: rpcResponse.result ?? null });
      } else {
        writeJson(res, rpcResponse.error?.code === 'RPC_TIMEOUT' ? 504 : 502, {
          ok: false,
          relayDeviceId: relay.deviceId,
          error: rpcResponse.error ?? { code: 'RPC_FAILED', message: 'WOL relay failed' },
        });
      }
    } catch (error) {
      const message = error instanceof Error ? error.message : String(error);
      writeJson(res, 400, { error: 'bad_request', message });
    }
  }

  function sendInternalWol(
    relay: AgentState,
    params: { mac: string; broadcast?: string; port?: number },
  ): Promise<RpcResponseFrame> {
    const requestId = `wol_${crypto.randomUUID()}`;
    const sessionId = `wol_${crypto.randomUUID()}`;
    return new Promise((resolve) => {
      const pending: PendingRpc = {
        requestId,
        sessionId,
        deviceId: relay.deviceId,
        controller: relay.ws,
        actor: 'owner:wol-api',
        method: 'power.wol',
        riskLevel: 'safe',
        summary: `power.wol ${params.mac}`,
        startedAt: Date.now(),
        internal: true,
        resolve,
      };
      pending.timeout = setTimeout(() => {
        if (pendingRpc.delete(requestId)) {
          resolve({
            type: 'rpc.response', requestId, sessionId, ok: false,
            error: { code: 'RPC_TIMEOUT', message: 'WOL relay timed out after 10 seconds' },
            durationMs: Date.now() - pending.startedAt,
          });
        }
      }, 10_000);
      pending.timeout.unref?.();
      pendingRpc.set(requestId, pending);
      const frame: RpcRequestFrame<'power.wol'> = {
        type: 'rpc.request', requestId, sessionId, actor: 'owner:wol-api', method: 'power.wol', params,
      };
      if (!sendFrame(relay.ws, frame)) {
        clearTimeout(pending.timeout);
        pendingRpc.delete(requestId);
        resolve({
          type: 'rpc.response', requestId, sessionId, ok: false,
          error: { code: 'DEVICE_OFFLINE', message: 'Relay device disconnected' }, durationMs: 0,
        });
      }
    });
  }

  function isValidMac(value: string): boolean {
    return /^(?:[0-9a-f]{2}[:-]){5}[0-9a-f]{2}$/i.test(value);
  }

  function shareLocalNetwork(targetEndpoints: NetworkEndpoint[], relayEndpoints: NetworkEndpoint[]): boolean {
    const ipv4 = (host: string): string | undefined => {
      const match = /^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})$/.exec(host);
      if (!match || match.slice(1).some((part) => Number(part) > 255)) return undefined;
      return match.slice(1, 4).join('.');
    };
    const ipv6Prefix = (host: string): string | undefined => {
      const normalized = host.toLowerCase().split('%')[0];
      const parts = normalized.split(':');
      if (parts.length < 3 || !normalized.includes(':')) return undefined;
      return parts.slice(0, 4).join(':');
    };
    return targetEndpoints.some((targetEndpoint) => relayEndpoints.some((relayEndpoint) => {
      if (targetEndpoint.kind !== 'ipv4_lan' || relayEndpoint.kind !== 'ipv4_lan') return false;
      const targetPrefix = ipv4(targetEndpoint.host);
      return targetPrefix !== undefined && targetPrefix === ipv4(relayEndpoint.host);
    }) || targetEndpoint.kind === 'ipv6' && relayEndpoints.some((relayEndpoint) => {
      if (relayEndpoint.kind !== 'ipv6') return false;
      const targetPrefix = ipv6Prefix(targetEndpoint.host);
      return targetPrefix !== undefined && targetPrefix === ipv6Prefix(relayEndpoint.host);
    }));
  }

  // ============================================================
  // Frame dispatch
  // ============================================================

  function dispatchFrame(ws: WebSocket, frame: WireMessage): void {
    switch (frame.type) {
      case 'agent.register':
        handleAgentRegister(ws, frame);
        break;
      case 'agent.heartbeat':
        handleAgentHeartbeat(ws, frame);
        break;
      case 'assist.refresh':
        handleAssistRefresh(ws, frame);
        break;
      case 'assist.decision':
        handleAssistDecision(ws, frame);
        break;
      case 'assist.revoke':
        handleSessionTermination(ws, frame, 'assist.revoke');
        break;
      case 'trust.grant_active':
        handleTrustGrantActive(ws, frame);
        break;
      case 'trust.revoked':
        handleTrustRevoked(ws, frame);
        break;
      case 'trust.verified':
        handleTrustVerified(ws, frame);
        break;
      case 'controller.hello':
      case 'controller.auth':
        handleControllerAuth(ws, frame);
        break;
      case 'devices.list':
        handleDevicesList(ws, frame.requestId);
        break;
      case 'devices.query_trusted':
        handleQueryTrustedDevices(ws, frame);
        break;
      case 'session.connect_trusted':
        handleConnectTrusted(ws, frame);
        break;
      case 'session.connect_owned':
        handleConnectOwned(ws, frame);
        break;
      case 'session.connect_assist':
        handleConnectAssist(ws, frame);
        break;
      case 'session.close':
        handleSessionTermination(ws, frame, 'session.close');
        break;
      case 'rpc.request':
        handleRpcRequest(ws, frame);
        break;
      case 'session.rtc': {
        const session = sessions.get(frame.sessionId);
        const agent = session && agents.get(session.deviceId);
        if (!session || session.status !== 'active' || !agent?.rtc || !session.directTokenExpiresAt ||
            session.directTokenExpiresAt <= Date.now() || !session.grantedScopes.includes('view_screen') ||
            typeof frame.sdp !== 'string' || frame.sdp.length > 32768 ||
            typeof frame.negotiation !== 'string' || !/^[a-f0-9-]{36}$/.test(frame.negotiation)) return;
        if (frame.kind === 'offer' && session.controller === ws) {
          if (Date.now() - (session.lastOfferAt ?? 0) < RTC_OFFER_INTERVAL_MS) return;
          session.lastOfferAt = Date.now();
          session.negotiation = frame.negotiation;
          sendFrame(agent.ws, frame);
        } else if (frame.kind === 'answer' && agent.ws === ws && session.negotiation === frame.negotiation) {
          session.negotiation = undefined;
          sendFrame(session.controller, frame);
        }
        return;
      }
      case 'video.frame':
        handleVideoFrame(ws, frame);
        return;
      case 'rpc.response':
        handleRpcResponse(ws, frame);
        break;
      case 'audit.push':
        handleAuditPush(ws, frame.event);
        break;
      default:
        sendError(ws, 'UNKNOWN_MESSAGE', `Unsupported message type: ${String((frame as { type?: unknown }).type)}`);
    }
  }

  // ============================================================
  // Agents
  // ============================================================

  function handleAgentRegister(
    ws: WebSocket,
    frame: Extract<WireMessage, { type: 'agent.register' }>,
  ): void {
    if (agentsBySocket.has(ws)) {
      sendError(ws, 'ALREADY_REGISTERED', 'This connection is already registered as an agent');
      return;
    }
    if (!isNonEmptyString(frame.deviceId)) {
      sendError(ws, 'BAD_REQUEST', 'agent.register requires a non-empty deviceId');
      return;
    }
    if (frame.mode !== 'owned' && frame.mode !== 'assist') {
      sendError(ws, 'BAD_REQUEST', 'agent.register mode must be "owned" or "assist"');
      return;
    }

    const deviceId = frame.deviceId.trim();
    const mode: AgentMode = frame.mode;

    const owner = mode === 'owned' ? accounts.resolveOwner(frame.ownerToken) : null;
    if (mode === 'owned' && !owner) {
      const rejection: WireMessage = {
        type: 'error',
        code: 'UNAUTHORIZED',
        message: 'Invalid owner token',
      };
      const closeSocket = (): void => {
        try {
          ws.close(4001, 'invalid owner token');
        } catch {
          // Socket may already be closing.
        }
      };
      if (isOpen(ws)) {
        ws.send(JSON.stringify(rejection), closeSocket);
        const forceCloseTimer = setTimeout(() => {
          if (ws.readyState !== WebSocket.CLOSED) {
            ws.terminate();
          }
        }, 500);
        forceCloseTimer.unref?.();
      } else {
        closeSocket();
      }
      return;
    }

    const existing = agents.get(deviceId);
    const identityHash = typeof frame.trustIdentity === 'string' && /^[0-9a-f]{64}$/.test(frame.trustIdentity)
      ? hashSecret(frame.trustIdentity)
      : undefined;
    const bindings = trustedBindings.get(deviceId);
    const history = offlineDevices.get(deviceId);
    const expectedIdentity = bindings?.values().next().value?.identityHash ?? existing?.identityHash ?? history?.identityHash;
    const previousOwner = existing?.ownerId ??
      (history && history.mode !== 'assist' ? history.ownerId ?? LEGACY_OWNER_ID : undefined);
    const matchesIdentity = Boolean(expectedIdentity && identityHash && secureEqualString(identityHash, expectedIdentity));
    if ((expectedIdentity && !matchesIdentity) ||
        (previousOwner && previousOwner !== owner?.ownerId && !matchesIdentity)) {
      sendError(ws, 'UNAUTHORIZED', 'Device identity does not match the registered host');
      ws.close(4001, 'invalid device identity');
      return;
    }
    if (existing && existing.ws !== ws) {
      sendError(existing.ws, 'DEVICE_REPLACED', 'A newer connection registered this device');
      cleanupAgentConnection(existing.ws, 'device_replaced');
      try {
        existing.ws.close(4002, 'device replaced');
      } catch {
        // Socket may already be closing.
      }
    }

    const now = Date.now();
    const agent: AgentState = {
      ws,
      rtc: frame.rtc === true,
      routeMeasure: frame.routeMeasure === true,
      deviceId,
      name: isNonEmptyString(frame.name) ? frame.name.trim() : deviceId,
      hostname: isNonEmptyString(frame.hostname) ? frame.hostname.trim() : deviceId,
      platform: parsePlatform(frame.platform),
      arch: isNonEmptyString(frame.arch) ? frame.arch.trim() : 'unknown',
      osVersion: isNonEmptyString(frame.osVersion) ? frame.osVersion.trim() : 'unknown',
      mode,
      ownerId: owner?.ownerId,
      accountTokenHash: owner?.account && frame.ownerToken ? hashSecret(frame.ownerToken) : undefined,
      allowAssistCode: mode === 'assist' || frame.allowAssistCode === true,
      identityHash,
      ...(Array.isArray(frame.macAddresses)
        ? { macAddresses: frame.macAddresses.filter((value): value is string => typeof value === 'string' && isValidMac(value)) }
        : {}),
      endpoints: parseEndpoints(frame.endpoints),
      stream: parseStreamCapabilities(frame.stream),
      registeredAt: now,
      lastSeenAt: now,
    };
    const remoteAddress = remoteAddresses.get(ws);
    if (remoteAddress) {
      agent.remoteAddress = remoteAddress;
    }
    if (
      typeof frame.directControlPort === 'number' &&
      Number.isInteger(frame.directControlPort) &&
      frame.directControlPort > 0 &&
      frame.directControlPort <= 65535
    ) {
      agent.directControlPort = frame.directControlPort;
    }

    agents.set(deviceId, agent);
    agentsBySocket.set(ws, agent);
    offlineDevices.delete(deviceId);
    if (bindings && Array.isArray(frame.trustedIds)) {
      const retainedIds = new Set(frame.trustedIds);
      for (const [controllerId, entry] of bindings) {
        if (!retainedIds.has(entry.trustId)) bindings.delete(controllerId);
      }
      if (!bindings.size) trustedBindings.delete(deviceId);
    }

    const assistInvite = agent.allowAssistCode
      ? issueAssistInvite(agent, isAssistPin(frame.assistPin) ? frame.assistPin : undefined)
      : undefined;

    sendFrame(ws, {
      type: 'agent.registered',
      deviceId,
      ...(assistInvite ? { assistInvite } : {}),
      serverTime: Date.now(),
    });
    persistState();
  }

  function handleAgentHeartbeat(
    ws: WebSocket,
    frame: Extract<WireMessage, { type: 'agent.heartbeat' }>,
  ): void {
    const agent = agentsBySocket.get(ws);
    if (!agent) {
      sendError(ws, 'NOT_REGISTERED', 'agent.heartbeat requires agent.register first');
      return;
    }
    if (isNonEmptyString(frame.deviceId) && frame.deviceId.trim() !== agent.deviceId) {
      sendError(ws, 'BAD_REQUEST', 'Heartbeat deviceId does not match the registered device');
      return;
    }
    agent.lastSeenAt = Date.now();
    if (frame.endpoints !== undefined) {
      const next = parseEndpoints(frame.endpoints);
      const changed = JSON.stringify(agent.endpoints) !== JSON.stringify(next);
      agent.endpoints = next;
      if (changed) {
        for (const session of sessions.values()) {
          if (session.deviceId !== agent.deviceId || session.status !== 'active' ||
              !session.directTokenExpiresAt || session.directTokenExpiresAt <= Date.now() ||
              !controllers.get(session.controller)?.binaryVideo) continue;
          sendFrame(session.controller, {type: 'session.routes', sessionId: session.sessionId, endpoints: next});
        }
      }
    }
    if (frame.stream !== undefined) {
      agent.stream = parseStreamCapabilities(frame.stream);
    }
    persistState();
  }

  function handleAssistRefresh(ws: WebSocket, frame: Extract<WireMessage, { type: 'assist.refresh' }>): void {
    const agent = agentsBySocket.get(ws);
    if (!agent) {
      sendError(ws, 'NOT_REGISTERED', 'assist.refresh requires agent.register first');
      return;
    }
    if (!agent.allowAssistCode || (frame.pin !== undefined && !isAssistPin(frame.pin))) {
      sendError(ws, 'BAD_REQUEST', 'Assist codes are disabled or the PIN is invalid', frame.requestId);
      return;
    }
    const invite = issueAssistInvite(agent, frame.pin);
    sendFrame(ws, { type: 'assist.invite', invite, requestId: frame.requestId });
  }

  function isAssistPin(value: unknown): value is string {
    return typeof value === 'string' && /^\d{6}$/.test(value);
  }

  function issueAssistInvite(agent: AgentState, pin = generateAssistPin()): AssistInvite {
    if (agent.assistCode) {
      assistCodes.delete(agent.assistCode);
    }
    let code = generateAssistCode();
    for (let attempt = 0; assistCodes.has(code) && attempt < 20; attempt += 1) {
      code = generateAssistCode();
    }
    const expiresAt = Date.now() + assistTtlMs;
    assistCodes.set(code, {
      code,
      pin,
      deviceId: agent.deviceId,
      expiresAt,
      failedAttempts: 0,
    });
    agent.assistCode = code;
    return { assistCode: code, pin, expiresAt, deviceId: agent.deviceId };
  }

  // ============================================================
  // Controllers
  // ============================================================

  function handleControllerAuth(
    ws: WebSocket,
    frame: Extract<WireMessage, { type: 'controller.auth' | 'controller.hello' }>,
  ): void {
    const suppliedId = frame.controllerId;
    if ((suppliedId !== undefined || frame.type === 'controller.auth') &&
        (!isNonEmptyString(suppliedId) || suppliedId.length > 128)) {
      sendError(ws, 'BAD_REQUEST', 'controllerId must be a non-empty string of at most 128 characters');
      return;
    }
    const controllerId = suppliedId?.trim() ?? ('ctrl_' + crypto.randomUUID());
    const owner = accounts.resolveOwner(frame.ownerToken);
    cleanupControllerConnection(ws, 'controller_reauthenticated');
    const controller: ControllerState = {
      ws,
      controllerId,
      label: isNonEmptyString(frame.label) ? frame.label.trim() : controllerId,
      legacy: frame.type === 'controller.auth',
      binaryVideo: frame.binaryVideo === true,
      ownerId: owner?.ownerId,
      accountTokenHash: owner?.account && frame.ownerToken ? hashSecret(frame.ownerToken) : undefined,
      authedAt: Date.now(),
    };
    controllers.set(ws, controller);
    const auth = {
      controllerId: controller.controllerId,
      hasOwnerAccess: Boolean(owner),
      account: owner?.account,
      serverTime: Date.now(),
    };
    if (auth.account) sendFrame(ws, { type: 'controller.auth.ok', ...auth });
    sendFrame(ws, { type: 'controller.authed', ...auth });
  }

  function handleDevicesList(ws: WebSocket, requestId: unknown): void {
    const id = requireRequestId(ws, requestId);
    if (!id) {
      return;
    }
    const controller = controllers.get(ws);
    if (!controller?.ownerId) {
      sendError(ws, 'FORBIDDEN', 'Owner access is required to list devices', id);
      return;
    }
    sendFrame(ws, { type: 'devices.list.result', requestId: id, devices: getOwnedDevices(controller.ownerId) });
  }

  // ============================================================
  // Sessions
  // ============================================================

  function handleConnectOwned(
    ws: WebSocket,
    frame: Extract<WireMessage, { type: 'session.connect_owned' }>,
  ): void {
    const requestId = requireRequestId(ws, frame.requestId);
    if (!requestId) {
      return;
    }
    const controller = controllers.get(ws);
    if (!controller?.ownerId) {
      sendRejected(ws, requestId, 'FORBIDDEN', 'Owner access is required to connect to an owned device');
      return;
    }
    if (!isNonEmptyString(frame.deviceId)) {
      sendRejected(ws, requestId, 'BAD_REQUEST', 'deviceId is required');
      return;
    }

    const deviceId = frame.deviceId.trim();
    const agent = agents.get(deviceId);
    const history = offlineDevices.get(deviceId);
    if ((agent?.mode === 'owned' && agent.ownerId !== controller.ownerId) ||
        (history && history.mode !== 'assist' && (history.ownerId ?? LEGACY_OWNER_ID) !== controller.ownerId)) {
      sendRejected(ws, requestId, 'FORBIDDEN', 'Target device belongs to another owner');
      return;
    }
    if (!agent || !isOpen(agent.ws)) {
      sendRejected(ws, requestId, 'DEVICE_OFFLINE', 'Target device is not online');
      return;
    }
    if (agent.mode !== 'owned') {
      sendRejected(ws, requestId, 'DEVICE_NOT_OWNED', 'Target device is not registered in owned mode');
      return;
    }
    if (hasExclusiveAssistSession(agent)) {
      sendRejected(ws, requestId, 'DEVICE_BUSY', 'Target device already has an active controller');
      return;
    }

    const requestedScopes =
      frame.requestedScopes === undefined
        ? [...ALL_PERMISSION_SCOPES]
        : sanitizeScopes(frame.requestedScopes, []);
    const sessionId = `sess_${crypto.randomUUID()}`;
    const session: SessionState = {
      sessionId,
      requestId,
      kind: 'owned',
      status: 'active',
      deviceId: agent.deviceId,
      controller: ws,
      controllerId: controller.controllerId,
      controllerLabel: controller.label,
      requestedScopes,
      grantedScopes: requestedScopes,
      createdAt: Date.now(),
    };
    sessions.set(sessionId, session);
    establishSession(session, agent);
  }

  function establishSession(session: SessionState, agent: AgentState, trustGrant?: TrustGrantPayload): void {
    session.status = 'active';
    agent.activeSessionId = session.sessionId;
    const directGrant = issueDirectGrant(session, agent);
    sendFrame(agent.ws, directGrant);
    const directControlUrl = buildDirectControlUrl(agent);
    sendFrame(session.controller, {
      type: controllers.get(session.controller)?.legacy ? 'session.ready' : 'session.established',
      requestId: session.requestId,
      sessionId: session.sessionId,
      device: buildDeviceInfo(agent),
      grantedScopes: [...session.grantedScopes],
      ...(trustGrant ? { trustGrant } : {}),
      ...(trustGrant || session.kind === 'trusted' ? { trusted: true } : {}),
      ...(directControlUrl ? { directControlUrl } : {}),
      directEndpoints: agent.endpoints.map((endpoint) => ({ ...endpoint })),
      directToken: session.directToken,
      directExpiresAt: session.directTokenExpiresAt,
      ...(agent.rtc ? {rtc: true} : {}),
      ...(agent.routeMeasure ? {routeMeasure: true} : {}),
    });
  }

  function handleConnectAssist(
    ws: WebSocket,
    frame: Extract<WireMessage, { type: 'session.connect_assist' }>,
  ): void {
    const requestId = requireRequestId(ws, frame.requestId);
    if (!requestId) {
      return;
    }
    const controller = controllers.get(ws);
    if (!controller) {
      sendError(ws, 'UNAUTHORIZED', 'controller.auth is required before connecting', requestId);
      return;
    }
    if (!isNonEmptyString(frame.assistCode) || typeof frame.pin !== 'string') {
      sendRejected(ws, requestId, 'BAD_REQUEST', 'assistCode and pin are required');
      return;
    }

    const code = normalizeAssistCode(frame.assistCode);
    const record = assistCodes.get(code);
    if (!record) {
      sendRejected(ws, requestId, 'ASSIST_CODE_INVALID', 'Assist code is invalid, expired, or already used');
      return;
    }
    if (record.expiresAt <= Date.now()) {
      invalidateAssistRecord(record);
      sendRejected(ws, requestId, 'ASSIST_CODE_EXPIRED', 'Assist code has expired');
      return;
    }

    if (!secureEqualString(record.pin, frame.pin.trim())) {
      record.failedAttempts += 1;
      if (record.failedAttempts >= MAX_ASSIST_PIN_ATTEMPTS) {
        invalidateAssistRecord(record);
        const agent = agents.get(record.deviceId);
        if (agent) {
          sendError(
            agent.ws,
            'ASSIST_CODE_LOCKED',
            'Assist code revoked after too many invalid PIN attempts. Call assist.refresh to issue a new code.',
          );
        }
        sendRejected(
          ws,
          requestId,
          'ASSIST_CODE_LOCKED',
          'Assist code revoked after too many invalid PIN attempts. Ask the host to refresh the code.',
        );
      } else {
        sendRejected(
          ws,
          requestId,
          'PIN_INVALID',
          `Incorrect PIN (${record.failedAttempts}/${MAX_ASSIST_PIN_ATTEMPTS} attempts)`,
        );
      }
      return;
    }

    const agent = agents.get(record.deviceId);
    if (!agent || !isOpen(agent.ws)) {
      invalidateAssistRecord(record);
      sendRejected(ws, requestId, 'DEVICE_OFFLINE', 'Target device is not online');
      return;
    }
    if (hasActiveSession(agent)) {
      sendRejected(ws, requestId, 'DEVICE_BUSY', 'Target device already has an active controller');
      return;
    }

    record.failedAttempts = 0;
    const requestedScopes =
      frame.requestedScopes === undefined
        ? [...DEFAULT_ASSIST_SCOPES]
        : sanitizeScopes(frame.requestedScopes, []);
    const sessionId = `sess_${crypto.randomUUID()}`;
    const session: SessionState = {
      sessionId,
      requestId,
      kind: 'assist',
      status: 'pending',
      deviceId: agent.deviceId,
      controller: ws,
      controllerId: controller.controllerId,
      controllerLabel: controller.label,
      requestedScopes,
      grantedScopes: [],
      createdAt: Date.now(),
      assistCode: record.code,
    };
    sessions.set(sessionId, session);

    sendFrame(agent.ws, {
      type: 'assist.request',
      requestId,
      sessionId,
      controllerId: controller.controllerId,
      controllerLabel: controller.label,
      requestedScopes: [...requestedScopes],
    });

    const timer = setTimeout(() => {
      const current = sessions.get(sessionId);
      if (!current || current.status !== 'pending') {
        return;
      }
      sessions.delete(sessionId);
      clearSessionApprovalTimer(current);
      sendRejected(
        current.controller,
        current.requestId,
        'ASSIST_TIMEOUT',
        'Assist request was not approved within 60 seconds',
      );
    }, assistApprovalTimeoutMs);
    timer.unref?.();
    session.approvalTimer = timer;
  }

  function handleAssistDecision(
    ws: WebSocket,
    frame: Extract<WireMessage, { type: 'assist.decision' }>,
  ): void {
    const agent = agentsBySocket.get(ws);
    if (!agent) {
      sendError(ws, 'NOT_REGISTERED', 'assist.decision requires agent.register first');
      return;
    }
    if (!isNonEmptyString(frame.sessionId)) {
      sendError(ws, 'BAD_REQUEST', 'assist.decision requires a sessionId');
      return;
    }
    const session = sessions.get(frame.sessionId);
    if (!session) {
      sendError(ws, 'SESSION_NOT_FOUND', 'Session no longer exists');
      return;
    }
    if (session.kind !== 'assist' || session.deviceId !== agent.deviceId) {
      sendError(ws, 'FORBIDDEN', 'Session does not belong to this device');
      return;
    }
    if (session.status !== 'pending') {
      sendError(ws, 'SESSION_NOT_PENDING', 'Session is not awaiting approval');
      return;
    }
    if (isNonEmptyString(frame.requestId) && frame.requestId !== session.requestId) {
      sendError(ws, 'BAD_REQUEST', 'assist.decision requestId does not match the pending request');
      return;
    }

    clearSessionApprovalTimer(session);

    if (frame.approved !== true) {
      sessions.delete(session.sessionId);
      sendRejected(
        session.controller,
        session.requestId,
        'ASSIST_DENIED',
        isNonEmptyString(frame.reason) ? frame.reason : 'The host declined the assist request',
      );
      return;
    }

    if (hasActiveSession(agent, session.sessionId)) {
      sendRejected(
        session.controller,
        session.requestId,
        'DEVICE_BUSY',
        'Target device already has an active controller',
      );
      closeSession(session, 'device_busy', session.controller);
      return;
    }

    const granted =
      frame.grantedScopes === undefined
        ? [...session.requestedScopes]
        : sanitizeScopes(frame.grantedScopes, []).filter((scope) => session.requestedScopes.includes(scope));

    session.grantedScopes = granted;
    const trustGrant = frame.trustGrant ? saveTrustGrant(agent, session, frame.trustGrant) : undefined;
    establishSession(session, agent, trustGrant);
  }

  function saveTrustGrant(
    agent: AgentState,
    session: SessionState,
    grant: TrustGrantPayload,
  ): TrustGrantPayload | undefined {
    if (!agent.identityHash || !isRecord(grant) ||
        grant.deviceId !== agent.deviceId || !isNonEmptyString(grant.trustId) ||
        typeof grant.trustToken !== 'string' || !/^[0-9a-f]{64}$/.test(grant.trustToken) ||
        !Number.isFinite(grant.grantedAt)) {
      return undefined;
    }
    const scopes = sanitizeScopes(grant.scopes, []).filter((scope) => session.grantedScopes.includes(scope));
    const bindings = trustedBindings.get(agent.deviceId) ?? new Map<string, TrustedBinding>();
    bindings.set(session.controllerId, {
      trustId: grant.trustId,
      deviceId: agent.deviceId,
      controllerId: session.controllerId,
      tokenHash: hashSecret(grant.trustToken),
      scopes,
      grantedAt: grant.grantedAt,
      identityHash: agent.identityHash,
    });
    trustedBindings.set(agent.deviceId, bindings);
    void persistState();
    return {
      trustId: grant.trustId,
      trustToken: grant.trustToken,
      deviceId: agent.deviceId,
      deviceName: agent.name,
      hostname: agent.hostname,
      scopes,
      grantedAt: grant.grantedAt,
    };
  }

  function handleTrustGrantActive(
    ws: WebSocket,
    frame: Extract<WireMessage, { type: 'trust.grant_active' }>,
  ): void {
    const agent = agentsBySocket.get(ws);
    const session = sessions.get(frame.sessionId);
    if (!agent || session?.status !== 'active' || session.deviceId !== agent.deviceId) {
      sendError(ws, 'SESSION_NOT_FOUND', 'No active session belongs to this device');
      return;
    }
    const trustGrant = saveTrustGrant(agent, session, frame.trustGrant);
    if (!trustGrant) {
      sendError(ws, 'INVALID_TRUST_GRANT', 'Invalid trust grant');
      return;
    }
    sendFrame(session.controller, { type: 'trust.granted', sessionId: session.sessionId, trustGrant });
  }

  function handleTrustRevoked(ws: WebSocket, frame: Extract<WireMessage, { type: 'trust.revoked' }>): void {
    const agent = agentsBySocket.get(ws);
    if (!agent) return;
    const bindings = trustedBindings.get(agent.deviceId);
    if (!bindings || bindings.get(frame.controllerId)?.trustId !== frame.trustId) return;

    bindings.delete(frame.controllerId);
    if (bindings.size === 0) trustedBindings.delete(agent.deviceId);
    for (const session of sessions.values()) {
      if (session.deviceId === agent.deviceId && session.controllerId === frame.controllerId) {
        closeSession(session, 'trust_revoked');
      }
    }
    void persistState();
  }

  function handleConnectTrusted(
    ws: WebSocket,
    frame: Extract<WireMessage, { type: 'session.connect_trusted' }>,
  ): void {
    const requestId = requireRequestId(ws, frame.requestId);
    if (!requestId) return;
    const controller = controllers.get(ws);
    if (!controller) {
      sendRejected(ws, requestId, 'UNAUTHORIZED', '请先认证主控端');
      return;
    }
    if (!isNonEmptyString(frame.deviceId) || typeof frame.trustToken !== 'string' ||
        !/^[0-9a-f]{64}$/.test(frame.trustToken)) {
      sendRejected(ws, requestId, 'BAD_REQUEST', '需要设备 ID 和长期信任凭据');
      return;
    }
    const agent = agents.get(frame.deviceId.trim());
    if (!agent || !isOpen(agent.ws)) {
      sendRejected(ws, requestId, 'DEVICE_OFFLINE', '设备当前离线');
      return;
    }
    const binding = trustedBindings.get(agent.deviceId)?.get(controller.controllerId);
    if (!binding || agent.identityHash !== binding.identityHash ||
        !secureEqualString(binding.tokenHash, hashSecret(frame.trustToken))) {
      sendRejected(ws, requestId, 'TRUST_DENIED', '长期信任凭据无效或已撤销');
      return;
    }
    if (hasExclusiveAssistSession(agent)) {
      sendRejected(ws, requestId, 'DEVICE_BUSY', '设备正在接受其他控制');
      return;
    }

    const sessionId = 'sess_' + crypto.randomUUID();
    const session: SessionState = {
      sessionId,
      requestId,
      kind: 'trusted',
      status: 'pending',
      deviceId: agent.deviceId,
      controller: ws,
      controllerId: controller.controllerId,
      controllerLabel: controller.label,
      requestedScopes: sanitizeScopes(frame.requestedScopes, binding.scopes).filter((scope) =>
        binding.scopes.includes(scope)),
      grantedScopes: [],
      createdAt: Date.now(),
      trustedRequestId: sessionId,
      trustId: binding.trustId,
    };
    sessions.set(sessionId, session);
    pendingTrust.set(sessionId, session);
    session.approvalTimer = setTimeout(() => {
      closeSession(session, '等待被控端验证长期信任超时');
    }, TRUST_VERIFICATION_TIMEOUT_MS);
    session.approvalTimer.unref?.();

    if (!sendFrame(agent.ws, {
      type: 'trust.verify',
      requestId: sessionId,
      controllerId: controller.controllerId,
      controllerLabel: controller.label,
      trustToken: frame.trustToken,
      requestedScopes: session.requestedScopes,
    })) closeSession(session, '设备当前离线');
  }

  function handleTrustVerified(ws: WebSocket, frame: Extract<WireMessage, { type: 'trust.verified' }>): void {
    const agent = agentsBySocket.get(ws);
    const session = pendingTrust.get(frame.requestId);
    if (!agent || !session || session.deviceId !== agent.deviceId) return;
    const binding = trustedBindings.get(agent.deviceId)?.get(session.controllerId);
    if (frame.approved !== true || binding?.trustId !== session.trustId) {
      sendRejected(session.controller, session.requestId, 'TRUST_DENIED', frame.reason || '被控端拒绝了长期信任验证');
      closeSession(session, 'trust_denied', session.controller);
      return;
    }
    if (hasExclusiveAssistSession(agent, session.sessionId)) {
      sendRejected(session.controller, session.requestId, 'DEVICE_BUSY', '设备正在接受其他控制');
      closeSession(session, 'device_busy', session.controller);
      return;
    }
    clearSessionApprovalTimer(session);
    pendingTrust.delete(frame.requestId);
    session.grantedScopes = sanitizeScopes(frame.grantedScopes, []).filter((scope) => session.requestedScopes.includes(scope));
    establishSession(session, agent);
  }

  function handleQueryTrustedDevices(
    ws: WebSocket,
    frame: Extract<WireMessage, { type: 'devices.query_trusted' }>,
  ): void {
    const requestId = requireRequestId(ws, frame.requestId);
    if (!requestId) return;
    const controller = controllers.get(ws);
    if (!controller) {
      sendError(ws, 'UNAUTHORIZED', '请先认证主控端', requestId);
      return;
    }
    if (!Array.isArray(frame.credentials)) {
      sendError(ws, 'BAD_REQUEST', 'credentials must be an array', requestId);
      return;
    }

    const known = new Map(getDevices(true).map((device) => [device.deviceId, device]));
    const devices = new Map<string, DeviceInfo>();
    for (const credential of frame.credentials) {
      if (!isRecord(credential) || !isNonEmptyString(credential.deviceId)) continue;
      const device = known.get(credential.deviceId.trim());
      if (!device) continue;
      const binding = trustedBindings.get(device.deviceId)?.get(controller.controllerId);
      const hasTrust = binding && typeof credential.trustToken === 'string' &&
        /^[0-9a-f]{64}$/.test(credential.trustToken) &&
        secureEqualString(binding.tokenHash, hashSecret(credential.trustToken));
      if (hasTrust) {
        const { assistCode: _assistCode, activeController: _activeController, ...metadata } = device;
        devices.set(device.deviceId, { ...metadata, grantedScopes: [...binding.scopes] });
      }
    }
    sendFrame(ws, { type: 'devices.trusted_result', requestId, devices: [...devices.values()] });
  }

  function issueDirectGrant(session: SessionState, agent: AgentState): Extract<WireMessage, { type: 'session.direct_grant' }> {
    const expiresAt = Date.now() + directTokenTtlMs;
    const directToken = crypto.randomBytes(24).toString('hex');
    session.directToken = directToken;
    session.directTokenExpiresAt = expiresAt;
    return {
      type: 'session.direct_grant',
      ...(controllers.get(session.controller)?.binaryVideo ? {binaryVideo: true} : {}),
      sessionId: session.sessionId,
      controllerId: session.controllerId,
      controllerLabel: session.controllerLabel,
      grantedScopes: [...session.grantedScopes],
      directToken,
      expiresAt,
      trustedRequestId: session.trustedRequestId,
    };
  }

  function handleSessionTermination(
    ws: WebSocket,
    frame: Extract<WireMessage, { type: 'assist.revoke' | 'session.close' }>,
    source: 'assist.revoke' | 'session.close',
  ): void {
    if (!isNonEmptyString(frame.sessionId)) {
      sendError(ws, 'BAD_REQUEST', `${source} requires a sessionId`);
      return;
    }
    const session = sessions.get(frame.sessionId);
    if (!session) {
      sendFrame(ws, {
        type: 'session.closed',
        sessionId: frame.sessionId,
        reason: 'already_closed',
      });
      return;
    }
    const agent = agentsBySocket.get(ws);
    const isAgent = agent?.deviceId === session.deviceId;
    const isController = session.controller === ws;
    if (!isAgent && !isController) {
      sendError(ws, 'FORBIDDEN', 'Only the controller or target agent can close this session');
      return;
    }
    const reason = isNonEmptyString(frame.reason)
      ? frame.reason.trim()
      : source === 'assist.revoke'
        ? 'assist_revoked'
        : 'session_closed';
    closeSession(session, reason, ws);
  }

  function closeSession(session: SessionState, reason: string, initiator?: WebSocket): void {
    if (sessions.get(session.sessionId) !== session) {
      return;
    }
    sessions.delete(session.sessionId);
    if (session.trustedRequestId) pendingTrust.delete(session.trustedRequestId);
    delete session.directToken;
    delete session.directTokenExpiresAt;
    clearSessionApprovalTimer(session);

    const agent = agents.get(session.deviceId);
    if (agent?.activeSessionId === session.sessionId) {
      agent.activeSessionId = findActiveSession(agent)?.sessionId;
    }

    for (const [requestId, pending] of pendingRpc) {
      if (pending.sessionId === session.sessionId) {
        pendingRpc.delete(requestId);
      }
    }

    if (session.kind === 'assist' && session.assistCode) {
      const record = assistCodes.get(session.assistCode);
      if (record) {
        invalidateAssistRecord(record);
      }
    }

    if (session.controller !== initiator && session.status === 'pending' && session.kind === 'trusted') {
      sendRejected(session.controller, session.requestId, 'TRUST_UNAVAILABLE', reason);
    } else if (session.controller !== initiator) {
      sendFrame(session.controller, {
        type: 'session.closed',
        sessionId: session.sessionId,
        reason,
      });
    }
    if (agent && agent.ws !== initiator) {
      sendFrame(agent.ws, {
        type: 'session.closed',
        sessionId: session.sessionId,
        reason,
      });
    }
  }

  function clearSessionApprovalTimer(session: SessionState): void {
    if (session.approvalTimer) {
      clearTimeout(session.approvalTimer);
      delete session.approvalTimer;
    }
  }

  function findActiveSession(agent: AgentState, exceptSessionId?: string, kind?: SessionKind): SessionState | undefined {
    for (const session of sessions.values()) {
      if (
        session.deviceId === agent.deviceId &&
        session.status === 'active' &&
        session.sessionId !== exceptSessionId &&
        (kind === undefined || session.kind === kind)
      ) {
        return session;
      }
    }
    return undefined;
  }

  function hasActiveSession(agent: AgentState, exceptSessionId?: string): boolean {
    return findActiveSession(agent, exceptSessionId) !== undefined;
  }

  function hasExclusiveAssistSession(agent: AgentState, exceptSessionId?: string): boolean {
    return findActiveSession(agent, exceptSessionId, 'assist') !== undefined;
  }

  function invalidateAssistRecord(record: AssistRecord): void {
    assistCodes.delete(record.code);
    const agent = agents.get(record.deviceId);
    if (agent?.assistCode === record.code) {
      delete agent.assistCode;
    }
  }

  // ============================================================
  // RPC relay
  // ============================================================

  function handleRpcRequest(ws: WebSocket, frame: RpcRequestFrame): void {
    if (!isNonEmptyString(frame.requestId) || !isNonEmptyString(frame.sessionId)) {
      sendError(ws, 'BAD_REQUEST', 'rpc.request requires requestId and sessionId', frame.requestId);
      return;
    }
    if (typeof frame.actor !== 'string' || frame.actor.length === 0) {
      respondRpcError(ws, frame, 'BAD_REQUEST', 'rpc.request requires an actor');
      return;
    }
    if (!isRpcMethod(frame.method)) {
      respondRpcError(ws, frame, 'METHOD_NOT_ALLOWED', `Unsupported RPC method: ${String(frame.method)}`);
      recordRpcAudit({
        session: sessions.get(frame.sessionId),
        sessionId: frame.sessionId,
        actor: frame.actor,
        method: String(frame.method),
        summary: String(frame.method),
        riskLevel: 'blocked',
        status: 'denied',
        errorMessage: 'Unsupported RPC method',
      });
      return;
    }

    const session = sessions.get(frame.sessionId);
    if (!session || session.status !== 'active') {
      respondRpcError(ws, frame, 'FORBIDDEN', 'Session does not exist or is no longer active');
      recordRpcAudit({
        session,
        sessionId: frame.sessionId,
        actor: frame.actor,
        method: frame.method,
        summary: summarizeRequest(frame.method, frame.params),
        riskLevel: 'blocked',
        status: 'denied',
        errorMessage: 'Session not active',
      });
      return;
    }
    if (session.controller !== ws) {
      respondRpcError(ws, frame, 'FORBIDDEN', 'Only the session controller may issue RPC requests');
      recordRpcAudit({
        session,
        sessionId: frame.sessionId,
        actor: frame.actor,
        method: frame.method,
        summary: summarizeRequest(frame.method, frame.params),
        riskLevel: 'blocked',
        status: 'denied',
        errorMessage: 'Caller is not the session controller',
      });
      return;
    }

    const isAiActor = frame.actor.startsWith('ai:');
    if (!hasRequiredScope(session.grantedScopes, frame.method, isAiActor)) {
      const message = isAiActor
        ? `AI actor lacks permission for ${frame.method} (requires ai_automation plus the method scope)`
        : `Controller lacks the required permission scope for ${frame.method}`;
      respondRpcError(ws, frame, 'FORBIDDEN', message);
      recordRpcAudit({
        session,
        sessionId: frame.sessionId,
        actor: frame.actor,
        method: frame.method,
        summary: summarizeRequest(frame.method, frame.params),
        riskLevel: 'blocked',
        status: 'denied',
        errorMessage: message,
      });
      return;
    }

    const agent = agents.get(session.deviceId);
    if (!agent || !isOpen(agent.ws)) {
      respondRpcError(ws, frame, 'DEVICE_OFFLINE', 'Target device is no longer online');
      recordRpcAudit({
        session,
        sessionId: frame.sessionId,
        actor: frame.actor,
        method: frame.method,
        summary: summarizeRequest(frame.method, frame.params),
        riskLevel: riskForRequest(frame.method, frame.params),
        status: 'error',
        errorMessage: 'Target device offline',
      });
      return;
    }

    if (frame.method === 'power.wol' && (agent.mode !== 'owned' || agent.ownerId !== controllers.get(ws)?.ownerId)) {
      respondRpcError(ws, frame, 'FORBIDDEN', 'WOL relay requires an owned device in the same account');
      return;
    }

    if (pendingRpc.has(frame.requestId)) {
      respondRpcError(ws, frame, 'DUPLICATE_REQUEST_ID', 'requestId is already in flight');
      return;
    }

    pendingRpc.set(frame.requestId, {
      requestId: frame.requestId,
      sessionId: frame.sessionId,
      deviceId: session.deviceId,
      controller: session.controller,
      actor: frame.actor,
      method: frame.method,
      riskLevel: riskForRequest(frame.method, frame.params),
      summary: summarizeRequest(frame.method, frame.params),
      startedAt: Date.now(),
    });

    if (!sendFrame(agent.ws, frame)) {
      pendingRpc.delete(frame.requestId);
      respondRpcError(ws, frame, 'DEVICE_OFFLINE', 'Failed to deliver RPC request to the target device');
      recordRpcAudit({
        session,
        sessionId: frame.sessionId,
        actor: frame.actor,
        method: frame.method,
        summary: summarizeRequest(frame.method, frame.params),
        riskLevel: riskForRequest(frame.method, frame.params),
        status: 'error',
        errorMessage: 'Failed to deliver RPC request',
      });
    }
  }

  function handleVideoFrame(ws: WebSocket, frame: Extract<WireMessage, { type: 'video.frame' }>): void {
    const session = sessions.get(frame.sessionId);
    const agent = agentsBySocket.get(ws);
    if (!session || session.status !== 'active' || !agent || agent.deviceId !== session.deviceId ||
        !hasRequiredScope(session.grantedScopes, 'video.start') || typeof frame.dataBase64 !== 'string' ||
        frame.dataBase64.length > 4 * Math.ceil(NXV1_MAX_PAYLOAD_BYTES / 3)) return;
    if (session.controller.bufferedAmount > 4 * 1024 * 1024) {
      session.videoNeedsKeyframe = true;
      return;
    }
    if (session.videoNeedsKeyframe && !frame.keyFrame) return;
    if (sendFrame(session.controller, frame)) session.videoNeedsKeyframe = false;
  }

  function handleRpcResponse(ws: WebSocket, frame: RpcResponseFrame): void {
    const agent = agentsBySocket.get(ws);
    if (!agent) {
      sendError(ws, 'NOT_REGISTERED', 'rpc.response requires agent.register first');
      return;
    }
    if (!isNonEmptyString(frame.requestId)) {
      sendError(ws, 'BAD_REQUEST', 'rpc.response requires a requestId');
      return;
    }
    const pending = pendingRpc.get(frame.requestId);
    if (!pending) {
      return;
    }
    if (pending.deviceId !== agent.deviceId) {
      sendError(ws, 'FORBIDDEN', 'RPC response does not belong to this device');
      return;
    }
    pendingRpc.delete(frame.requestId);
    if (pending.timeout) clearTimeout(pending.timeout);

    if (pending.internal) {
      pending.resolve?.(frame);
      pushAudit({
        id: crypto.randomUUID(),
        timestamp: Date.now(),
        deviceId: pending.deviceId,
        sessionId: pending.sessionId,
        actor: pending.actor,
        method: pending.method,
        summary: pending.summary,
        riskLevel: pending.riskLevel,
        status: frame.ok ? 'ok' : 'error',
        durationMs: typeof frame.durationMs === 'number' ? frame.durationMs : Date.now() - pending.startedAt,
        ...(!frame.ok && frame.error?.message ? { errorMessage: frame.error.message } : {}),
      });
      return;
    }

    const session = sessions.get(pending.sessionId);
    if (session) {
      sendFrame(session.controller, frame);
    }

    // Audio polling is paced by the controller and carries no audit-worthy action.
    if (frame.ok && pending.method === 'audio.read') return;

    const status = frame.ok ? 'ok' : 'error';
    pushAudit({
      id: crypto.randomUUID(),
      timestamp: Date.now(),
      deviceId: pending.deviceId,
      sessionId: pending.sessionId,
      actor: pending.actor,
      method: pending.method,
      summary: pending.summary,
      riskLevel: pending.riskLevel,
      status,
      durationMs:
        typeof frame.durationMs === 'number' && Number.isFinite(frame.durationMs)
          ? frame.durationMs
          : Date.now() - pending.startedAt,
      ...(!frame.ok && frame.error?.message ? { errorMessage: frame.error.message } : {}),
    });
  }

  function respondRpcError(
    ws: WebSocket,
    frame: RpcRequestFrame,
    code: string,
    message: string,
  ): void {
    sendFrame(ws, {
      type: 'rpc.response',
      requestId: frame.requestId,
      sessionId: frame.sessionId,
      ok: false,
      error: { code, message },
      durationMs: 0,
    });
  }

  function recordRpcAudit(input: {
    session?: SessionState;
    sessionId: string;
    actor: string;
    method: string;
    summary: string;
    riskLevel: RiskLevel;
    status: AuditEvent['status'];
    errorMessage?: string;
  }): void {
    pushAudit({
      id: crypto.randomUUID(),
      timestamp: Date.now(),
      deviceId: input.session?.deviceId ?? 'unknown',
      sessionId: input.sessionId,
      actor: input.actor,
      method: input.method,
      summary: input.summary,
      riskLevel: input.riskLevel,
      status: input.status,
      durationMs: 0,
      ...(input.errorMessage ? { errorMessage: input.errorMessage } : {}),
    });
  }

  // ============================================================
  // Audit
  // ============================================================

  function handleAuditPush(ws: WebSocket, rawEvent: unknown): void {
    const agent = agentsBySocket.get(ws);
    const controller = controllers.get(ws);
    if (!agent && !controller?.ownerId) {
      sendError(ws, 'FORBIDDEN', 'Only registered agents or owner controllers can push audit events');
      return;
    }
    if (!isRecord(rawEvent)) {
      sendError(ws, 'BAD_REQUEST', 'audit.push requires an event object');
      return;
    }
    const fallbackDeviceId = agent?.deviceId ?? 'unknown';
    const agentSession = agent
      ? [...sessions.values()].find((session) => session.deviceId === agent.deviceId && session.status === 'active')
      : undefined;
    pushAudit(normalizeAuditEvent(rawEvent, fallbackDeviceId, agentSession?.sessionId ?? ''),
      agent ? agent.ownerId ?? LEGACY_OWNER_ID : controller?.ownerId);
  }

  function auditVisibleTo(event: PersistedAuditEvent, ownerId: string): boolean {
    return (event.ownerIds ?? [LEGACY_OWNER_ID]).includes(ownerId);
  }

  function pushAudit(event: AuditEvent, sourceOwner?: string): void {
    const session = sessions.get(event.sessionId);
    const hostOwner = sourceOwner ?? agents.get(event.deviceId)?.ownerId ?? LEGACY_OWNER_ID;
    const controllerOwner = session ? controllers.get(session.controller)?.ownerId : undefined;
    const persisted = { ...event, ownerIds: [...new Set([hostOwner, ...(controllerOwner ? [controllerOwner] : [])])] };
    auditEvents.unshift(persisted);
    if (auditEvents.length > maxAuditEvents) {
      auditEvents.length = maxAuditEvents;
    }
    persistState();
    const payload: WireMessage = { type: 'audit.push', event };
    for (const [ws, controller] of controllers) {
      if (controller.ownerId && auditVisibleTo(persisted, controller.ownerId) && isOpen(ws)) {
        sendFrame(ws, payload);
      }
    }
  }

  // ============================================================
  // Disconnect cleanup
  // ============================================================

  function handleSocketClosed(ws: WebSocket): void {
    const agent = agentsBySocket.get(ws);
    cleanupAgentConnection(ws, 'agent_disconnected');
    cleanupControllerConnection(ws, 'controller_disconnected');
    remoteAddresses.delete(ws);
    pendingRpc.forEach((pending, requestId) => {
      if (pending.controller === ws || pending.deviceId === agent?.deviceId) {
        if (pending.timeout) clearTimeout(pending.timeout);
        pendingRpc.delete(requestId);
        pending.resolve?.({
          type: 'rpc.response', requestId, sessionId: pending.sessionId, ok: false,
          error: { code: 'DEVICE_OFFLINE', message: 'RPC peer disconnected' },
          durationMs: Date.now() - pending.startedAt,
        });
      }
    });
  }

  function cleanupAgentConnection(ws: WebSocket, reason: string): void {
    const agent = agentsBySocket.get(ws);
    if (!agent) {
      return;
    }
    agentsBySocket.delete(ws);
    if (agents.get(agent.deviceId) === agent) {
      agents.delete(agent.deviceId);
    }
    if (agent.mode === 'owned' || trustedBindings.has(agent.deviceId)) {
      offlineDevices.set(agent.deviceId, toPersistedDevice(agent));
    } else {
      offlineDevices.delete(agent.deviceId);
    }
    if (agent.assistCode) {
      const record = assistCodes.get(agent.assistCode);
      if (record?.deviceId === agent.deviceId) {
        assistCodes.delete(agent.assistCode);
      }
    }
    const affectedSessions = [...sessions.values()].filter(
      (session) => session.deviceId === agent.deviceId,
    );
    for (const session of affectedSessions) {
      closeSession(session, reason, ws);
    }
    persistState();
  }

  function cleanupControllerConnection(ws: WebSocket, reason: string): void {
    const controller = controllers.get(ws);
    if (!controller) {
      return;
    }
    controllers.delete(ws);
    const affectedSessions = [...sessions.values()].filter(
      (session) => session.controller === ws,
    );
    for (const session of affectedSessions) {
      closeSession(session, reason, ws);
    }
  }

  // ============================================================
  // Helpers
  // ============================================================

  function requireRequestId(ws: WebSocket, value: unknown): string | undefined {
    if (!isNonEmptyString(value)) {
      sendError(ws, 'BAD_REQUEST', 'requestId is required');
      return undefined;
    }
    return value;
  }

  function sendError(ws: WebSocket, code: string, message: string, requestId?: string): void {
    sendFrame(ws, {
      type: 'error',
      code,
      message,
      ...(requestId ? { requestId } : {}),
    });
  }

  function sendRejected(ws: WebSocket, requestId: string, code: string, message: string): void {
    sendFrame(ws, { type: 'session.rejected', requestId, code, message });
  }

  function sendFrame(ws: WebSocket, frame: WireMessage): boolean {
    if (!isOpen(ws)) {
      return false;
    }
    try {
      ws.send(JSON.stringify(frame));
      return true;
    } catch (error) {
      logger(`[signaling] failed to send ${frame.type}: ${error instanceof Error ? error.message : String(error)}`);
      return false;
    }
  }

  function buildDeviceInfo(agent: AgentState): DeviceInfo {
    const activeSession = agent.activeSessionId ? sessions.get(agent.activeSessionId) : undefined;
    const isActive = activeSession?.status === 'active' ? activeSession : undefined;
    const info: DeviceInfo = {
      deviceId: agent.deviceId,
      name: agent.name,
      hostname: agent.hostname,
      platform: agent.platform,
      arch: agent.arch,
      osVersion: agent.osVersion,
      mode: agent.mode,
      ...(agent.ownerId ? { ownerId: agent.ownerId } : {}),
      online: isOpen(agent.ws),
      lastSeenAt: agent.lastSeenAt,
      endpoints: agent.endpoints.map((endpoint) => ({ ...endpoint })),
      ...(agent.macAddresses ? { macAddresses: [...agent.macAddresses] } : {}),
      stream: { ...agent.stream, codecs: [...agent.stream.codecs] },
      grantedScopes: isActive ? [...isActive.grantedScopes] : [],
    };
    if (agent.assistCode) {
      info.assistCode = agent.assistCode;
    }
    if (isActive) {
      info.activeController = {
        sessionId: isActive.sessionId,
        controllerId: isActive.controllerId,
        label: isActive.controllerLabel,
        connectedAt: isActive.createdAt,
        scopes: [...isActive.grantedScopes],
      };
    }
    return info;
  }

  function buildDirectControlUrl(agent: AgentState): string | undefined {
    const candidates = agent.endpoints
      .filter((endpoint) => endpoint.port > 0 && endpoint.host.length > 0)
      .slice()
      .sort((left, right) => {
        const leftKindRank = left.kind === 'ipv6' ? 0 : 1;
        const rightKindRank = right.kind === 'ipv6' ? 0 : 1;
        return leftKindRank - rightKindRank || left.priority - right.priority;
      });
    const endpoint = candidates[0];
    let host = endpoint?.host;
    let port = endpoint?.port ?? agent.directControlPort;
    if (!host && agent.remoteAddress) {
      host = agent.remoteAddress.startsWith('::ffff:') ? agent.remoteAddress.slice(7) : agent.remoteAddress;
    }
    if (!host || !port) {
      return undefined;
    }
    return `ws://${formatHostForUrl(host)}:${port}`;
  }

  function getOwnedDevices(ownerId: string): DeviceInfo[] {
    return getDevices().filter((device) => device.mode === 'owned' && (device.ownerId ?? LEGACY_OWNER_ID) === ownerId);
  }

  function getDevices(includeOfflineAssist = false): DeviceInfo[] {
    const liveDevices = [...agents.values()].filter((agent) => isOpen(agent.ws)).map(buildDeviceInfo);
    const liveIds = new Set(liveDevices.map((device) => device.deviceId));
    const historyDevices: DeviceInfo[] = [...offlineDevices.values()]
      .filter((device) => !liveIds.has(device.deviceId) && (includeOfflineAssist || device.mode !== 'assist'))
      .map(({ identityHash: _identityHash, ...device }) => ({
        ...device,
        mode: device.mode ?? 'owned',
        online: false,
        grantedScopes: [],
        ...(device.macAddresses ? { macAddresses: [...device.macAddresses] } : {}),
        endpoints: device.endpoints.map((endpoint) => ({ ...endpoint })),
        stream: { ...device.stream, codecs: [...device.stream.codecs] },
      }));
    return [...liveDevices, ...historyDevices]
      .sort(
        (left, right) =>
          Number(right.online) - Number(left.online) ||
          left.name.localeCompare(right.name, 'en') ||
          left.deviceId.localeCompare(right.deviceId, 'en'),
      );
  }

  function toPersistedDevice(agent: AgentState): PersistedDevice {
    return {
      deviceId: agent.deviceId,
      name: agent.name,
      hostname: agent.hostname,
      platform: agent.platform,
      arch: agent.arch,
      osVersion: agent.osVersion,
      mode: agent.mode,
      ...(agent.ownerId ? { ownerId: agent.ownerId } : {}),
      ...(agent.identityHash ? { identityHash: agent.identityHash } : {}),
      ...(agent.macAddresses ? { macAddresses: [...agent.macAddresses] } : {}),
      lastSeenAt: agent.lastSeenAt,
      endpoints: agent.endpoints.map((endpoint) => ({ ...endpoint })),
      stream: { ...agent.stream, codecs: [...agent.stream.codecs] },
    };
  }

  function persistState(): Promise<void> {
    if (!store) return Promise.resolve();
    const devices = new Map<string, PersistedDevice>(offlineDevices);
    for (const agent of agents.values()) {
      if (agent.mode === 'owned' || trustedBindings.has(agent.deviceId)) devices.set(agent.deviceId, toPersistedDevice(agent));
    }
    persistenceTask = store.save({
      devices: [...devices.values()],
      trustedBindings: [...trustedBindings.values()].flatMap((bindings) => [...bindings.values()]),
      auditEvents: auditEvents.slice(0, DEFAULT_MAX_PERSISTED_AUDIT_EVENTS),
    }).catch((error: unknown) => {
      logger(`[signaling] failed to persist state: ${error instanceof Error ? error.message : String(error)}`);
    });
    return persistenceTask;
  }

  function getAuditEvents(): AuditEvent[] {
    return auditEvents.map(({ ownerIds: _ownerIds, ...event }) => event);
  }

  function getStats(): SignalingStats {
    let activeSessions = 0;
    let pendingSessions = 0;
    for (const session of sessions.values()) {
      if (session.status === 'active') {
        activeSessions += 1;
      } else {
        pendingSessions += 1;
      }
    }
    const now = Date.now();
    let assistCodesActive = 0;
    for (const record of assistCodes.values()) {
      if (record.expiresAt > now) {
        assistCodesActive += 1;
      }
    }
    return {
      agentsOnline: [...agents.values()].filter((agent) => isOpen(agent.ws)).length,
      controllersOnline: controllers.size,
      ownerControllers: [...controllers.values()].filter((controller) => controller.ownerId).length,
      activeSessions,
      pendingSessions,
      assistCodesActive,
      auditEventCount: auditEvents.length,
      uptimeSec: Math.max(0, Math.floor((Date.now() - (startedAt ?? createdAt)) / 1000)),
      boundHost: binding?.host ?? configuredHost,
      boundPort: binding?.port ?? port,
      ipv6: binding?.ipv6 ?? false,
    };
  }

  // ============================================================
  // Lifecycle
  // ============================================================

  function start(): Promise<SignalingAddress> {
    if (binding) {
      return Promise.resolve(toSignalingAddress(binding));
    }
    if (!startPromise) {
      startPromise = doStart().finally(() => {
        startPromise = null;
      });
    }
    return startPromise;
  }

  async function doStart(): Promise<SignalingAddress> {
    if (store && !stateLoaded) {
      accounts.load();
      const persisted = await store.load();
      for (const entry of persisted.trustedBindings) {
        const bindings = trustedBindings.get(entry.deviceId) ?? new Map<string, TrustedBinding>();
        bindings.set(entry.controllerId, entry);
        trustedBindings.set(entry.deviceId, bindings);
      }
      for (const device of persisted.devices) offlineDevices.set(device.deviceId, device);
      auditEvents.push(...persisted.auditEvents.slice(0, maxAuditEvents));
      stateLoaded = true;
    }
    let actualHost = configuredHost;
    let address: AddressInfo;
    try {
      address = await listenOn(configuredHost, port);
    } catch (error) {
      if (configuredHost !== '::') {
        throw error;
      }
      const reason = error instanceof Error ? error.message : String(error);
      logger(`[signaling] failed to bind [::]:${port} (${reason}); falling back to 0.0.0.0`);
      actualHost = '0.0.0.0';
      address = await listenOn(actualHost, port);
    }

    startedAt = Date.now();
    binding = {
      host: actualHost,
      port: address.port,
      family: String(address.family),
      ipv6: isIpv6Family(String(address.family), actualHost),
    };
    const result = toSignalingAddress(binding);
    logger(`[signaling] listening on ${result.httpUrl} (ws: ${result.wsUrl})`);
    return result;
  }

  function listenOn(listenHost: string, listenPort: number): Promise<AddressInfo> {
    return new Promise<AddressInfo>((resolve, reject) => {
      const onError = (error: Error): void => {
        cleanup();
        reject(error);
      };
      const onListening = (): void => {
        cleanup();
        const address = server.address();
        if (address && typeof address === 'object') {
          resolve(address);
        } else {
          reject(new Error('Server did not return a TCP address'));
        }
      };
      const cleanup = (): void => {
        server.off('error', onError);
        server.off('listening', onListening);
      };
      server.once('error', onError);
      server.once('listening', onListening);
      try {
        server.listen({ port: listenPort, host: listenHost });
      } catch (error) {
        cleanup();
        reject(error);
      }
    });
  }

  function toSignalingAddress(info: BindingInfo): SignalingAddress {
    const urlHost = formatHostForUrl(info.host);
    return {
      ...info,
      httpUrl: `http://${urlHost}:${info.port}`,
      wsUrl: `ws://${urlHost}:${info.port}/ws`,
    };
  }

  function stop(): Promise<void> {
    if (!stopPromise) {
      stopPromise = doStop();
    }
    return stopPromise;
  }

  async function doStop(): Promise<void> {
    await persistState();
    for (const session of sessions.values()) {
      clearSessionApprovalTimer(session);
    }
    for (const client of wss.clients) {
      try {
        client.terminate();
      } catch {
        // Already closed.
      }
    }
    for (const [requestId, pending] of pendingRpc) {
      if (pending.timeout) clearTimeout(pending.timeout);
      pending.resolve?.({
        type: 'rpc.response', requestId, sessionId: pending.sessionId, ok: false,
        error: { code: 'SERVER_STOPPING', message: 'Signaling server is stopping' },
        durationMs: Date.now() - pending.startedAt,
      });
    }
    pendingRpc.clear();
    await new Promise<void>((resolve) => {
      let settled = false;
      let timer: ReturnType<typeof setTimeout> | undefined;
      const finish = (): void => {
        if (!settled) {
          settled = true;
          if (timer) clearTimeout(timer);
          resolve();
        }
      };
      wss.close(() => finish());
      timer = setTimeout(finish, 1000);
      timer.unref?.();
    });
    await new Promise<void>((resolve) => {
      if (!server.listening) {
        resolve();
        return;
      }
      let settled = false;
      let timer: ReturnType<typeof setTimeout> | undefined;
      const finish = (): void => {
        if (!settled) {
          settled = true;
          if (timer) clearTimeout(timer);
          resolve();
        }
      };
      server.close(finish);
      server.closeAllConnections();
      timer = setTimeout(finish, 1000);
      timer.unref?.();
    });
    await persistenceTask;

    sessions.clear();
    pendingRpc.clear();
    assistCodes.clear();
    agents.clear();
    agentsBySocket.clear();
    controllers.clear();
    remoteAddresses.clear();
    binding = null;
    startedAt = null;
  }

  return {
    server,
    wss,
    start,
    stop,
    getStats,
    getDevices,
    getAuditEvents,
  };
}
