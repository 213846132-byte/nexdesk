import type { PeerLink, PeerSignal } from '@nexdesk/protocol/peer';
import crypto from 'node:crypto';
import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';

import WebSocket from 'ws';

import {
  ALL_PERMISSION_SCOPES,
  watchLiveness,
  DEFAULT_ASSIST_SCOPES,
  assessCommandRisk,
  NXV1_HEADER_BYTES,
  readVideoHeader,
  type VideoStartParams,
  type VideoStartResult,
  type ActiveControllerSummary,
  type AgentMode,
  type AssistInvite,
  type AuditEvent,
  type DeviceInfo,
  type NativeStreamStartParams,
  type NetworkEndpoint,
  type PermissionScope,
  type StreamCapabilities,
  type TrustGrantPayload,
  type TrustedControllerSummary,
  type WireMessage,
} from '@nexdesk/protocol';

import { DirectServer, type DirectGrant } from './direct-server.js';
import { NativeStreamManager } from './native-stream.js';
import { collectMacAddresses, probeNetworkEndpoints } from './network.js';
import { RpcError, RpcExecutor } from './rpc.js';
import { ServeDesktopBridge } from './serve-bridge.js';
import { detectStreamingCapabilities, type PrivacyScreenControl } from './stream.js';
import { agentDataDir, loadAgentIdentity, TrustStore } from './trust-store.js';
import {
  type DesktopBridge,
  type VideoProcess,
  type StatusBarHandle,
} from './winbridge.js';

const LOCAL_SERVER_URL = 'ws://127.0.0.1:18790/ws';
const DEFAULT_LOCAL_API_PORT = 18_794;
const DEFAULT_DIRECT_PORT = 18_791;
const DEFAULT_HEARTBEAT_MS = 15_000;
const RECONNECT_BASE_MS = 1_000;
const RECONNECT_MAX_MS = 30_000;

export interface NexDeskAgentConfig {
  mode?: AgentMode;
  serverUrl?: string;
  ownerToken?: string;
  allowAssistCode?: boolean;
  deviceName?: string;
  directPort?: number;
  localApiPort?: number;
  autoApprove?: boolean;
  bridge?: DesktopBridge;
  privacyScreenControl?: PrivacyScreenControl;
  deviceId?: string;
  dataDir?: string;
  /** @deprecated Invitation expiry is controlled by the signaling service. */
  assistTtlMs?: number;
  heartbeatMs?: number;
  /** Override the native stream host manager (tests). */
  nativeStreamManager?: NativeStreamManager;
}

export interface AgentStatusSnapshot {
  mode: AgentMode;
  online: boolean;
  deviceId: string;
  name: string;
  hostname: string;
  serverUrl: string;
  lastError: string | null;
  lastCloseCode: number | null;
  directPort: number;
  localApiPort: number;
  assistState: 'offline' | 'disabled' | 'locked' | 'waiting' | 'busy' | 'ready';
  assistCode?: string;
  pin?: string;
  expiresAt?: number;
  activeController?: ActiveControllerSummary;
  trustedControllers: TrustedControllerSummary[];
  activeSessionPinned: boolean;
  endpoints: NetworkEndpoint[];
  stream: StreamCapabilities;
  audit: AuditEvent[];
  /** Alias used by the desktop UI. */
  recentAudit: AuditEvent[];
}

type AssistRequestFrame = Extract<WireMessage, { type: 'assist.request' }>;
type TrustVerifyFrame = Extract<WireMessage, { type: 'trust.verify' }>;
type RpcRequestFrame = Extract<WireMessage, { type: 'rpc.request' }>;

interface ActiveSessionState {
  sessionId: string;
  controllerId: string;
  label: string;
  connectedAt: number;
  scopes: PermissionScope[];
  isAssistSession?: boolean;
  ownedGrant?: boolean;
}

function emptyStreamCapabilities(): StreamCapabilities {
  return {
    apolloInstalled: false,
    apolloRunning: false,
    apolloPort: 47_989,
    virtualDisplayAvailable: false,
    codecs: [],
    maxFps: 60,
    supports444: false,
    supportsHdr: false,
  };
}

function toDevicePlatform(): DeviceInfo['platform'] {
  if (process.platform === 'win32') {
    return 'win32';
  }
  if (process.platform === 'android') {
    return 'android';
  }
  if (process.platform === 'darwin') {
    return 'darwin';
  }
  return 'linux';
}

function normalizeServerUrl(input: string): string {
  let value = input.trim();
  if (!value) {
    return LOCAL_SERVER_URL;
  }
  if (!/^wss?:\/\//i.test(value)) {
    value = /^https?:\/\//i.test(value)
      ? value.replace(/^http/i, 'ws')
      : `ws://${value}`;
  }
  try {
    const url = new URL(value);
    if (!url.pathname || url.pathname === '/') {
      url.pathname = '/ws';
    }
    return url.toString();
  } catch {
    return value;
  }
}

async function readLocalBody(request: http.IncomingMessage): Promise<Record<string, unknown> | undefined> {
  const chunks: Buffer[] = [];
  let size = 0;
  for await (const chunk of request) {
    const buffer = Buffer.from(chunk);
    size += buffer.length;
    if (size <= 4096) chunks.push(buffer);
  }
  if (size > 4096) return;
  if (size === 0) return {};
  try {
    const data: unknown = JSON.parse(Buffer.concat(chunks).toString('utf8'));
    if (data && typeof data === 'object' && !Array.isArray(data)) return data as Record<string, unknown>;
  } catch {
    // Invalid JSON is handled as a bad request.
  }
}

function hasLocalOrigin(request: http.IncomingMessage): boolean {
  const loopback = /^https?:\/\/(?:localhost|127\.0\.0\.1|\[::1\])(?::\d+)?$/i;
  return loopback.test('http://' + request.headers.host) &&
    (!request.headers.origin || loopback.test(request.headers.origin));
}

function isPermissionScope(value: unknown): value is PermissionScope {
  return typeof value === 'string' && (ALL_PERMISSION_SCOPES as readonly string[]).includes(value);
}

function isAiActor(actor: string): boolean {
  return /^(ai|mcp|llm|codex|claude|gpt|agent)/i.test(actor.trim());
}

function describeAudit(event: AuditEvent): string {
  const icon = event.status === 'ok' ? '✓' : event.status === 'denied' ? '⛔' : '✗';
  const risk = event.riskLevel === 'safe' ? '' : ` [${event.riskLevel}]`;
  return `${icon} ${event.method}${risk}`;
}

/**
 * NexDesk Windows managed agent.
 *
 * Responsibilities: signaling registration, heartbeat/network re-probing,
 * assist authorization dialog, panic revoke, RPC execution and the loopback
 * management API used by the desktop UI.
 */
export class NexDeskAgent {
  private mode: AgentMode;
  private serverUrl: string;
  private ownerToken?: string;
  private readonly allowAssistCode: boolean;
  private readonly configPath = path.join(process.env.NEXDESK_CONFIG_DIR?.trim() || path.join(os.homedir(), '.nexdesk'), 'config.json');
  private readonly deviceName: string;
  private readonly requestedDirectPort: number;
  private directServer?: DirectServer;
  private readonly peers = new Map<string, PeerLink>();
  private readonly grantExpiry = new Map<string, number>();
  private readonly binaryVideo = new Set<string>();
  private readonly videos = new Map<string, { streamId: string; ready: Promise<VideoStartResult>; process?: VideoProcess }>();
  private readonly videoClosed = new Map<string, Promise<void>>();
  private localApiPort: number;
  private readonly autoApprove: boolean;
  private readonly bridge: DesktopBridge;
  private readonly deviceId: string;
  private readonly trustIdentity: string;
  private readonly trustStore: TrustStore;
  private readonly heartbeatMs: number;
  private readonly nativeStreams: NativeStreamManager;
  private readonly executor: RpcExecutor;

  private endpoints: NetworkEndpoint[] = [];
  private stream: StreamCapabilities = emptyStreamCapabilities();

  private inviteLocked = false;
  private inviteTimer?: NodeJS.Timeout;
  private assistCode?: string;
  private assistPin?: string;
  private assistExpiresAt?: number;

  private readonly activeSessions = new Map<string, ActiveSessionState>();
  private statusBar?: StatusBarHandle;
  private pendingAssistRequest?: AssistRequestFrame;
  private readonly pendingTrustedSessions = new Map<string, ActiveSessionState>();
  private preferredAssistPin?: string;
  private readonly assistRefreshes = new Map<string, (invite?: AssistInvite) => void>();

  private ws?: WebSocket;
  private online = false;
  private reconnectDelayMs = RECONNECT_BASE_MS;
  private reconnectTimer?: NodeJS.Timeout;
  private heartbeatTimer?: NodeJS.Timeout;
  private localServer?: http.Server;
  private startup?: Promise<void>;
  private shutdown?: Promise<void>;
  private stopped = true;
  private heartbeatProbe?: Promise<void>;
  private lastError: string | null = null;
  private lastCloseCode: number | null = null;

  constructor(config: NexDeskAgentConfig = {}) {
    const stored = config.mode === undefined && config.serverUrl === undefined && config.ownerToken === undefined
      ? this.readLocalConfig()
      : {};
    this.mode = config.mode ?? (stored.mode === 'owned' ? 'owned' : 'assist');
    if (this.mode !== 'owned' && this.mode !== 'assist') {
      throw new Error(`无效的 Agent 模式: ${String(this.mode)}`);
    }

    this.ownerToken = config.ownerToken ?? (typeof stored.ownerToken === 'string' ? stored.ownerToken : undefined);
    const directory = agentDataDir(config.dataDir);
    const legacyIdentity = fs.existsSync(path.join(directory, 'identity.json')) && !fs.existsSync(path.join(directory, 'hosted-default'));
    const hostedServer = process.env.NEXDESK_HOSTED_SERVER?.trim();
    const defaultUrl = this.ownerToken || this.mode === 'owned' || legacyIdentity || config.autoApprove
      ? LOCAL_SERVER_URL : hostedServer || LOCAL_SERVER_URL;
    this.serverUrl = normalizeServerUrl(config.serverUrl?.trim() || (typeof stored.serverUrl === 'string' && stored.serverUrl.trim()) || defaultUrl);
    this.allowAssistCode = config.allowAssistCode !== false;
    this.deviceName = config.deviceName?.trim() || os.hostname();
    this.requestedDirectPort = config.directPort ?? DEFAULT_DIRECT_PORT;
    this.localApiPort = config.localApiPort ?? DEFAULT_LOCAL_API_PORT;
    this.autoApprove = config.autoApprove === true;
    this.bridge = config.bridge ?? new ServeDesktopBridge();
    const identity = loadAgentIdentity(directory);
    if (!legacyIdentity && hostedServer && this.serverUrl === normalizeServerUrl(hostedServer) && !fs.existsSync(path.join(directory, 'hosted-default'))) {
      fs.writeFileSync(path.join(directory, 'hosted-default'), '', {flag: 'a'});
    }
    this.deviceId = config.deviceId ?? identity.deviceId;
    this.trustIdentity = identity.trustIdentity;
    this.trustStore = new TrustStore(directory);
    this.heartbeatMs = config.heartbeatMs ?? DEFAULT_HEARTBEAT_MS;


    const agent = this;
    this.nativeStreams = config.nativeStreamManager ?? new NativeStreamManager({
      getEndpoints: () => this.endpoints,
    });
    this.executor = new RpcExecutor({
      deviceId: this.deviceId,
      get mode() { return agent.mode; },
      bridge: this.bridge,
      videoRpc: (sessionId, method, params) => this.handleVideoRpc(sessionId, method, params),
      nativeStreamRpc: (sessionId, method, params, grantedScopes, isAi) =>
        this.handleNativeStreamRpc(sessionId, method, params, grantedScopes, isAi),
      directPort: () => this.directPort,
      apolloPort: this.apolloPort(),
      privacyScreenControl: config.privacyScreenControl,
      getDevice: () => this.deviceInfo(),
      getEndpoints: () => this.endpoints,
      getStream: () => this.stream,
      onAudit: (event) => {
        this.statusBar?.updateActivity(describeAudit(event));
        this.send({ type: 'audit.push', event });
      },
    });
  }

  start(): Promise<void> {
    if (this.shutdown) {
      return this.shutdown.then(() => this.start());
    }
    this.stopped = false;
    return this.startup ??= this.startServices();
  }

  private async startServices(): Promise<void> {
    await Promise.all([this.startDirectServer(), this.refreshStream()]);
    if (this.stopped) {
      return;
    }
    this.refreshEndpoints();
    await this.startLocalApi();
    if (this.stopped) {
      return;
    }
    this.startHeartbeat();
    this.connect();
  }

  stop(): Promise<void> {
    return this.shutdown ??= this.stopServices().finally(() => {
      this.startup = undefined;
      this.shutdown = undefined;
    });
  }

  private async stopServices(): Promise<void> {
    this.stopped = true;

    if (this.heartbeatTimer) {
      clearInterval(this.heartbeatTimer);
      this.heartbeatTimer = undefined;
    }
    if (this.reconnectTimer) {
      clearTimeout(this.reconnectTimer);
      this.reconnectTimer = undefined;
    }

    this.clearInvite();
    this.pendingAssistRequest = undefined;
    this.pendingTrustedSessions.clear();
    for (const finish of this.assistRefreshes.values()) finish();
    this.directServer?.revokeAll();
    this.stopVideo();
    for (const id of this.activeSessions.keys()) this.executor.systemAudio.release(id);
    const releases = [...this.activeSessions.keys()].map(id => this.executor.releaseSessionInput(id));
    this.activeSessions.clear();
    this.binaryVideo.clear();
    this.grantExpiry.clear();
    for (const peer of this.peers.values()) peer.close();
    await Promise.allSettled([...releases, this.nativeStreams.stopAll()]);
    this.closeStatusBar();
    this.bridge.dispose?.();
    await this.executor.systemAudio.waitForClose();
    await Promise.allSettled(this.videoClosed.values());

    const socket = this.ws;
    this.ws = undefined;
    this.online = false;
    const signalingClosed = new Promise<void>((resolve) => {
      if (!socket || socket.readyState === WebSocket.CLOSED) {
        resolve();
        return;
      }
      socket.once('close', resolve);
      socket.terminate();
    });

    await this.startup?.catch(() => {});
    const directServer = this.directServer;
    this.directServer = undefined;
    const server = this.localServer;
    this.localServer = undefined;
    const localClosed = new Promise<void>((resolve) => {
      if (!server) {
        resolve();
        return;
      }
      server.close(() => resolve());
      server.closeAllConnections();
    });
    await Promise.all([signalingClosed, localClosed, directServer?.stop(), this.heartbeatProbe]);
    this.refreshEndpoints();
  }

  private async startDirectServer(): Promise<void> {
    if (this.requestedDirectPort === -1) {
      return;
    }
    try {
      this.directServer = await DirectServer.start(this.requestedDirectPort, (frame, grant) =>
        this.executeRpcRequest(frame, grant.grantedScopes, grant.controllerId, grant.controllerLabel),
      );
    } catch (error) {
      console.warn(`[agent] 无法监听直连端口 ${this.requestedDirectPort}，继续使用信令转发: ${error instanceof Error ? error.message : String(error)}`);
    }
  }

  private get directPort(): number {
    return this.directServer?.port ?? -1;
  }

  getStatus(): AgentStatusSnapshot {
    const audit = this.executor.getRecentAudit(50);
    const trustedControllers = this.trustStore.list();
    const activeController = this.activeControllerSummary();
    const assistState = !this.online ? 'offline' : !this.allowAssistCode ? 'disabled' :
      this.inviteLocked ? 'locked' : activeController ? 'busy' :
      this.assistCode && this.assistPin && (this.assistExpiresAt ?? 0) > Date.now() ? 'ready' : 'waiting';
    return {
      mode: this.mode,
      online: this.online,
      deviceId: this.deviceId,
      name: this.deviceName,
      hostname: os.hostname(),
      serverUrl: this.serverUrl,
      lastError: this.lastError,
      lastCloseCode: this.lastCloseCode,
      directPort: this.directPort,
      localApiPort: this.localApiPort,
      assistState,
      ...(assistState === 'ready' ? {assistCode: this.assistCode, pin: this.assistPin, expiresAt: this.assistExpiresAt} : {}),
      activeController,
      trustedControllers,
      activeSessionPinned: trustedControllers.some((record) => record.controllerId === activeController?.controllerId),
      endpoints: this.endpoints,
      stream: this.currentStream(),
      audit,
      recentAudit: audit,
    };
  }

  private apolloPort(): number {
    return this.stream.apolloPort > 0 ? this.stream.apolloPort : 47_989;
  }

  private currentStream(): StreamCapabilities {
    return { ...this.stream, privacyScreenActive: this.executor.privacyScreenActive };
  }

  private deviceInfo(): DeviceInfo {
    const activeController = this.activeControllerSummary();
    return {
      deviceId: this.deviceId,
      name: this.deviceName,
      hostname: os.hostname(),
      platform: toDevicePlatform(),
      arch: process.arch,
      osVersion: `${os.type()} ${os.release()}`,
      mode: this.mode,
      online: this.online,
      lastSeenAt: Date.now(),
      endpoints: this.endpoints,
      stream: this.currentStream(),
      macAddresses: collectMacAddresses(),
      ...(this.assistCode ? { assistCode: this.assistCode } : {}),
      grantedScopes: activeController?.scopes ?? (this.mode === 'owned' ? [...ALL_PERMISSION_SCOPES] : []),
      ...(activeController ? { activeController } : {}),
    };
  }

  private representativeSession(): ActiveSessionState | undefined {
    return this.activeSessions.values().next().value;
  }

  private activeControllerSummary(): ActiveControllerSummary | undefined {
    const active = this.representativeSession();
    if (!active) {
      return undefined;
    }
    return {
      sessionId: active.sessionId,
      controllerId: active.controllerId,
      label: active.label,
      connectedAt: active.connectedAt,
      scopes: active.scopes,
    };
  }

  private clearInvite(): void {
    clearTimeout(this.inviteTimer);
    this.inviteTimer = undefined;
    this.assistCode = undefined;
    this.assistPin = undefined;
    this.assistExpiresAt = undefined;
  }

  private scheduleInviteRefresh(delayMs: number): void {
    clearTimeout(this.inviteTimer);
    if (!this.allowAssistCode || this.inviteLocked || !this.online || this.stopped) return;
    const socket = this.ws;
    this.inviteTimer = setTimeout(async () => {
      if (!socket || socket !== this.ws || this.inviteLocked || !this.online || this.stopped) return;
      const expiresIn = (this.assistExpiresAt ?? 0) - Date.now();
      if (expiresIn > 0) return this.scheduleInviteRefresh(expiresIn);
      if (this.activeSessions.size || this.pendingAssistRequest || this.assistRefreshes.size) {
        return this.scheduleInviteRefresh(5000);
      }
      const ok = await this.refreshAssistInvite(this.preferredAssistPin);
      if (!ok && socket === this.ws) this.scheduleInviteRefresh(15000);
    }, Math.min(2147483647, Math.max(100, delayMs)));
    this.inviteTimer.unref();
  }

  private refreshEndpoints(): void {
    try {
      const probe = probeNetworkEndpoints(this.directPort, this.apolloPort());
      this.endpoints = this.directServer?.supportsIpv6 === false
        ? probe.endpoints.map((endpoint) => endpoint.host.includes(':') ? { ...endpoint, port: -1 } : endpoint)
        : probe.endpoints;
    } catch (error) {
      console.error(`[agent] 网络探测失败: ${error instanceof Error ? error.message : String(error)}`);
    }
  }

  private async refreshStream(): Promise<void> {
    try {
      this.stream = await detectStreamingCapabilities({ portTimeoutMs: 500 });
    } catch (error) {
      console.error(`[agent] 串流能力探测失败: ${error instanceof Error ? error.message : String(error)}`);
    }
  }

  private startLocalApi(): Promise<void> {
    const server = http.createServer((request, response) => {
      void this.handleLocalRequest(request, response).catch((error: unknown) => {
        if (!response.headersSent) {
          this.writeJson(response, 500, {
            error: 'internal_error',
            message: error instanceof Error ? error.message : String(error),
          });
        } else {
          response.end();
        }
      });
    });

    this.localServer = server;
    return new Promise((resolve) => {
      server.on('error', (error) => {
        console.error(`[agent] 本地管理接口错误: ${error.message}`);
        resolve();
      });
      server.listen(this.localApiPort, '127.0.0.1', () => {
        const bound = server.address();
        if (bound && typeof bound === 'object') {
          this.localApiPort = bound.port;
        }
        console.log(`[agent] 本地管理接口已监听 http://127.0.0.1:${this.localApiPort}`);
        resolve();
      });
    });
  }

  private async handleLocalRequest(
    request: http.IncomingMessage,
    response: http.ServerResponse,
  ): Promise<void> {
    const url = new URL(request.url ?? '/', 'http://127.0.0.1');

    if (!hasLocalOrigin(request)) {
      this.writeJson(response, 403, { error: 'local_access_required' });
      return;
    }

    if (request.method === 'OPTIONS') {
      this.writeCorsHeaders(response);
      response.writeHead(204);
      response.end();
      return;
    }

    if (url.pathname === '/api/agent/status' && request.method === 'GET') {
      this.writeJson(response, 200, this.getStatus());
      return;
    }

    if (url.pathname === '/api/agent/reconfigure' && request.method === 'POST') {
      const body = await readLocalBody(request);
      const error = body ? this.reconfigure(body) : '请求体必须是 JSON 对象';
      if (error) {
        this.writeJson(response, 400, { ok: false, error });
      } else {
        this.writeJson(response, 200, { ok: true, status: this.getStatus() });
      }
      return;
    }

    if (request.method === 'POST' &&
        (url.pathname === '/api/agent/assist/pin' || url.pathname === '/api/agent/assist/refresh')) {
      if (this.mode !== 'assist' && !this.allowAssistCode) {
        this.writeJson(response, 400, { error: 'assist_disabled' });
        return;
      }
      const body = await readLocalBody(request);
      const pin = url.pathname === '/api/agent/assist/pin' ? body?.pin : this.preferredAssistPin;
      if (!body || (pin !== undefined && (typeof pin !== 'string' || !/^\d{6}$/.test(pin)))) {
        this.writeJson(response, 400, { error: 'invalid_pin', message: 'PIN 必须为 6 位数字' });
        return;
      }
      if (!await this.refreshAssistInvite(pin)) {
        this.writeJson(response, 503, { error: 'assist_refresh_failed', message: '信令服未确认协助码更新' });
        return;
      }
      this.preferredAssistPin = pin;
      this.writeJson(response, 200, {
        ok: true,
        assistCode: this.assistCode,
        pin: this.assistPin,
        expiresAt: this.assistExpiresAt,
        status: this.getStatus(),
      });
      return;
    }

    if (url.pathname === '/api/agent/trusted' && request.method === 'GET') {
      this.writeJson(response, 200, { trustedControllers: this.trustStore.list() });
      return;
    }

    if (url.pathname === '/api/agent/trust/current' && request.method === 'POST') {
      const active = this.representativeSession();
      if (!active) {
        this.writeJson(response, 409, { error: 'no_active_session' });
        return;
      }
      const { record, trustGrant } = this.issueTrustGrant(active);
      if (!this.send({ type: 'trust.grant_active', sessionId: active.sessionId, trustGrant })) {
        this.trustStore.revoke(record.trustId);
        this.writeJson(response, 503, { error: 'signaling_unavailable' });
        return;
      }
      this.writeJson(response, 200, { ok: true, record });
      return;
    }

    if (url.pathname === '/api/agent/trust/revoke' && request.method === 'POST') {
      const { trustId, controllerId } = await readLocalBody(request) ?? {};
      if ((trustId !== undefined && (typeof trustId !== 'string' || !trustId.trim())) ||
          (controllerId !== undefined && (typeof controllerId !== 'string' || !controllerId.trim())) ||
          (trustId === undefined && controllerId === undefined)) {
        this.writeJson(response, 400, { error: 'trust_identifier_required' });
        return;
      }
      const record = this.trustStore.list().find((entry) =>
        (trustId === undefined || entry.trustId === trustId) &&
        (controllerId === undefined || entry.controllerId === controllerId));
      if (record) {
        this.trustStore.revoke(record.trustId);
        this.send({ type: 'trust.revoked', controllerId: record.controllerId, trustId: record.trustId });
        this.revokeSessions('长期信任已撤销', record.controllerId);
      }
      this.writeJson(response, 200, { ok: true, revoked: Boolean(record) });
      return;
    }

    if (url.pathname === '/api/agent/revoke' && request.method === 'POST') {
      const hadSession = this.activeSessions.size > 0;
      this.revokeSessions('被控端通过本地管理接口一键断开');
      this.writeJson(response, 200, { ok: true, revoked: hadSession });
      return;
    }

    this.writeJson(response, 404, { error: 'not_found', path: url.pathname });
  }

  private readLocalConfig(): Record<string, unknown> {
    try {
      const config: unknown = JSON.parse(fs.readFileSync(this.configPath, 'utf8'));
      if (config && typeof config === 'object' && !Array.isArray(config)) return config as Record<string, unknown>;
      throw new Error('本机配置文件必须为 JSON 对象');
    } catch (error) {
      if ((error as NodeJS.ErrnoException).code === 'ENOENT') return {};
      throw error;
    }
  }

  private reconfigure(body: Record<string, unknown>): string | undefined {
    const { mode, ownerToken, serverUrl } = body;
    if (mode !== undefined && mode !== 'owned' && mode !== 'assist') return '无效的 Agent 模式';
    if (ownerToken !== undefined && ownerToken !== null &&
        (typeof ownerToken !== 'string' || !ownerToken.trim())) return '无效的自有设备令牌';
    if (serverUrl !== undefined && (typeof serverUrl !== 'string' || !/^wss?:\/\//i.test(serverUrl.trim()))) {
      return '无效的信令地址';
    }

    const nextUrl = serverUrl === undefined ? this.serverUrl : normalizeServerUrl(serverUrl);
    try {
      const url = new URL(nextUrl);
      if (!['ws:', 'wss:'].includes(url.protocol) || url.username || url.password || url.hash) return '无效的信令地址';
    } catch {
      return '无效的信令地址';
    }
    const nextToken = typeof ownerToken === 'string' ? ownerToken.trim()
      : ownerToken === null || nextUrl !== this.serverUrl ? undefined : this.ownerToken;
    const nextMode = mode ?? (nextToken ? this.mode : 'assist');
    if (nextMode === 'owned' && !nextToken) return '自有设备模式需要令牌';

    const stored = this.readLocalConfig();
    const next: Record<string, unknown> = { ...stored, mode: nextMode, serverUrl: nextUrl, ownerToken: nextToken ?? null };
    if ((stored.ownerToken ?? null) !== (nextToken ?? null) ||
        (typeof stored.serverUrl === 'string' && normalizeServerUrl(stored.serverUrl) !== nextUrl)) {
      delete next.account;
    }
    fs.mkdirSync(path.dirname(this.configPath), { recursive: true, mode: 0o700 });
    const tempPath = this.configPath + '.' + crypto.randomUUID() + '.tmp';
    try {
      fs.writeFileSync(tempPath, JSON.stringify(next, null, 2), { encoding: 'utf8', mode: 0o600, flag: 'wx' });
      fs.renameSync(tempPath, this.configPath);
    } catch (error) {
      fs.rmSync(tempPath, { force: true });
      throw error;
    }

    if (this.mode === nextMode && this.serverUrl === nextUrl && this.ownerToken === nextToken && this.ws) return;
    this.mode = nextMode;
    this.serverUrl = nextUrl;
    this.ownerToken = nextToken;
    if (this.reconnectTimer) clearTimeout(this.reconnectTimer);
    this.reconnectTimer = undefined;
    this.reconnectDelayMs = RECONNECT_BASE_MS;
    const previous = this.ws;
    this.ws = undefined;
    previous?.terminate();
    this.cleanupConnection();
    this.clearInvite();
    this.connect();
  }

  private cleanupConnection(): void {
    this.online = false;
    this.clearInvite();
    this.pendingAssistRequest = undefined;
    this.pendingTrustedSessions.clear();
    for (const finish of this.assistRefreshes.values()) finish();
    this.directServer?.revokeAll();
    this.stopVideo();
    for (const id of this.activeSessions.keys()) {
      this.executor.systemAudio.release(id);
      void this.executor.releaseSessionInput(id).catch(() => {});
    }
    this.activeSessions.clear();
    this.binaryVideo.clear();
    this.grantExpiry.clear();
    for (const peer of this.peers.values()) peer.close();
    void this.nativeStreams.stopAll();
    this.closeStatusBar();
  }

  private async refreshAssistInvite(pin?: string): Promise<boolean> {
    if (!this.online || !this.allowAssistCode || this.assistRefreshes.size) return false;
    const requestId = crypto.randomUUID();
    return new Promise((resolve) => {
      const finish = (invite?: AssistInvite): void => {
        clearTimeout(timer);
        this.assistRefreshes.delete(requestId);
        resolve(Boolean(invite));
      };
      const timer = setTimeout(finish, 3000);
      this.assistRefreshes.set(requestId, finish);
      if (!this.send({ type: 'assist.refresh', deviceId: this.deviceId, requestId, pin })) finish();
    });
  }

  private writeCorsHeaders(response: http.ServerResponse): void {
    response.setHeader('Access-Control-Allow-Origin', '*');
    response.setHeader('Access-Control-Allow-Methods', 'GET,POST,OPTIONS');
    response.setHeader('Access-Control-Allow-Headers', 'Content-Type,Authorization');
    response.setHeader('Cache-Control', 'no-store');
  }

  private writeJson(response: http.ServerResponse, status: number, payload: unknown): void {
    const body = JSON.stringify(payload);
    this.writeCorsHeaders(response);
    response.writeHead(status, {
      'Content-Type': 'application/json; charset=utf-8',
      'Content-Length': Buffer.byteLength(body, 'utf8'),
    });
    response.end(body);
  }

  private startHeartbeat(): void {
    if (this.heartbeatTimer) {
      return;
    }
    this.heartbeatTimer = setInterval(() => {
      this.heartbeatProbe ??= this.heartbeat().finally(() => {
        this.heartbeatProbe = undefined;
      });
    }, this.heartbeatMs);
    this.heartbeatTimer.unref?.();
  }

  private async heartbeat(): Promise<void> {
    if (this.stopped) {
      return;
    }
    await this.refreshStream();
    if (!this.stopped) {
      this.refreshEndpoints();
      this.send({
        type: 'agent.heartbeat',
        deviceId: this.deviceId,
        endpoints: this.endpoints,
        stream: this.currentStream(),
      });
    }
  }

  private connect(): void {
    if (this.stopped || this.ws) {
      return;
    }

    const socket = new WebSocket(this.serverUrl, { handshakeTimeout: 12000 });
    this.ws = socket;

    socket.on('open', () => {
      if (this.ws !== socket) {
        return;
      }
      console.log(`[agent] 已连接信令服 ${this.serverUrl}`);
      watchLiveness(socket, {onTimeout: () => { socketError = '信令心跳连续超时，正在重连'; }});
      const registration = setTimeout(() => {
        if (this.ws === socket && !this.stopped && !this.online) {
          socketError = '信令注册超时，正在重连';
          socket.terminate();
        }
      }, 15000);
      registration.unref();
      socket.once('close', () => clearTimeout(registration));
      this.register();
    });

    socket.on('message', (data) => {
      if (this.ws !== socket || this.stopped) {
        return;
      }
      const text = Buffer.isBuffer(data)
        ? data.toString('utf8')
        : Array.isArray(data)
          ? Buffer.concat(data).toString('utf8')
          : Buffer.from(data).toString('utf8');
      void this.handleMessage(text).catch((error: unknown) => {
        console.error(`[agent] 处理信令消息失败: ${error instanceof Error ? error.message : String(error)}`);
      });
    });

    let socketError: string | null = null;
    socket.on('close', (code, reason) => {
      if (this.ws !== socket) {
        return;
      }
      this.ws = undefined;
      this.lastCloseCode = code;
      this.lastError = reason.toString().trim() || socketError || `信令连接关闭（${code}）`;
      this.cleanupConnection();
      if (code === 4002) {
        console.warn('[agent] 检测到设备 ID 冲突，已暂停自动重连。');
        return;
      }
      if (code === 4001 || code === 4003) {
        console.error('[agent] 信令认证已失效，等待本机更新配置。');
        return;
      }
      if (!this.stopped) {
        console.warn('[agent] 信令连接已断开，准备重连');
        this.scheduleReconnect();
      }
    });

    socket.on('error', (error) => {
      if (this.ws !== socket) {
        return;
      }
      socketError = error.message;
      if (this.lastError !== error.message) {
        console.error(`[agent] 信令连接错误: ${error.message}`);
      }
      this.lastError = error.message;
    });
  }

  private register(): void {
    const device = this.deviceInfo();
    this.send({
      type: 'agent.register',
      routeMeasure: true,
      rtc: this.requestedDirectPort !== -1 && process.env.NEXDESK_RTC !== '0',
      deviceId: this.deviceId,
      name: this.deviceName,
      hostname: os.hostname(),
      platform: device.platform,
      arch: process.arch,
      osVersion: device.osVersion,
      mode: this.mode,
      allowAssistCode: this.allowAssistCode,
      trustIdentity: this.trustIdentity,
      trustedIds: this.trustStore.list().map((record) => record.trustId),
      assistPin: this.preferredAssistPin,
      ...(this.ownerToken ? { ownerToken: this.ownerToken } : {}),
      endpoints: this.endpoints,
      stream: device.stream,
      macAddresses: device.macAddresses,
      ...(this.directPort > 0 ? { directControlPort: this.directPort } : {}),
    });
  }

  private scheduleReconnect(): void {
    if (this.stopped || this.reconnectTimer) {
      return;
    }
    const delay = this.reconnectDelayMs + Math.floor(Math.random() * 250);
    this.reconnectDelayMs = Math.min(this.reconnectDelayMs * 2, RECONNECT_MAX_MS);
    this.reconnectTimer = setTimeout(() => {
      this.reconnectTimer = undefined;
      this.connect();
    }, delay);
  }

  private send(frame: unknown): boolean {
    const socket = this.ws;
    if (!socket || socket.readyState !== WebSocket.OPEN) {
      return false;
    }
    try {
      socket.send(JSON.stringify(frame));
      return true;
    } catch {
      return false;
    }
  }

  private async handleMessage(raw: string): Promise<void> {
    let frame: WireMessage;
    try {
      frame = JSON.parse(raw) as WireMessage;
    } catch {
      return;
    }

    switch (frame.type) {
      case 'agent.registered': {
        this.online = true;
        this.reconnectDelayMs = RECONNECT_BASE_MS;
        this.lastError = null;
        this.lastCloseCode = null;
        this.clearInvite();
        this.inviteLocked = false;
        if (frame.assistInvite) this.applyAssistInvite(frame.assistInvite);
        else this.scheduleInviteRefresh(3000);
        console.log(`[agent] 注册成功，deviceId=${frame.deviceId}`);
        this.send({
          type: 'agent.heartbeat',
          deviceId: this.deviceId,
          endpoints: this.endpoints,
          stream: this.currentStream(),
        });
        break;
      }
      case 'assist.invite': {
        const accepted = this.applyAssistInvite(frame.invite);
        if (frame.requestId) this.assistRefreshes.get(frame.requestId)?.(accepted ? frame.invite : undefined);
        break;
      }
      case 'trust.verify': {
        this.handleTrustVerification(frame);
        break;
      }
      case 'assist.request': {
        await this.handleAssistRequest(frame);
        break;
      }
      case 'session.rtc': {
        if (frame.kind === 'offer') void this.answerPeer(frame).catch(() => {});
        break;
      }
      case 'session.direct_grant': {
        this.applyDirectGrant(frame);
        if (this.activeSessions.get(frame.sessionId)?.controllerId === frame.controllerId) {
          this.grantExpiry.set(frame.sessionId, frame.expiresAt);
        }
        if (frame.binaryVideo && this.activeSessions.has(frame.sessionId)) this.binaryVideo.add(frame.sessionId);
        break;
      }
      case 'rpc.request': {
        await this.handleRpcRequest(frame);
        break;
      }
      case 'assist.revoke':
      case 'session.close':
      case 'session.closed': {
        this.clearSession(frame.sessionId);
        break;
      }
      case 'error': {
        if (frame.code === 'ASSIST_CODE_LOCKED') {
          this.inviteLocked = true;
          this.clearInvite();
        }
        if (frame.requestId) this.assistRefreshes.get(frame.requestId)?.();
        console.error(`[agent] 信令服错误 ${frame.code}: ${frame.message}`);
        if (
          frame.code === 'UNAUTHORIZED' ||
          frame.code === 'FORBIDDEN' ||
          frame.code === 'NOT_REGISTERED'
        ) {
          this.online = false;
        }
        break;
      }
      default:
        break;
    }
  }

  private applyAssistInvite(invite: AssistInvite): boolean {
    if (!this.allowAssistCode || !this.online || invite?.deviceId !== this.deviceId ||
        !/^\d{3}-?\d{3}-?\d{3}$/.test(invite.assistCode) || !/^\d{6}$/.test(invite.pin) ||
        !Number.isFinite(invite.expiresAt) || invite.expiresAt <= Date.now()) return false;
    this.inviteLocked = false;
    this.assistCode = invite.assistCode;
    this.assistPin = invite.pin;
    this.assistExpiresAt = invite.expiresAt;
    this.scheduleInviteRefresh(invite.expiresAt - Date.now());
    console.log('');
    console.log('==============================================================');
    console.log('  ✅ 已连接信令中心，请将以下信息发给协助方：');
    console.log(`  临时协助码 : ${invite.assistCode}`);
    console.log(`  6 位 PIN   : ${invite.pin}`);
    console.log(`  有效期至   : ${new Date(invite.expiresAt).toLocaleString()}`);
    console.log('  提示：对方连接时你屏幕会弹出授权勾选窗口，点同意才会接通。');
    console.log('==============================================================');
    console.log('');
    return true;
  }

  private applyDirectGrant(frame: DirectGrant): void {
    const active = this.activeSessions.get(frame.sessionId);
    if (
      typeof frame.sessionId !== 'string' || !frame.sessionId ||
      typeof frame.controllerId !== 'string' || !frame.controllerId ||
      typeof frame.controllerLabel !== 'string' ||
      typeof frame.directToken !== 'string' || !frame.directToken ||
      !Number.isFinite(frame.expiresAt) || frame.expiresAt <= Date.now() ||
      !Array.isArray(frame.grantedScopes)
    ) {
      return;
    }
    const grantedScopes = frame.grantedScopes.filter(isPermissionScope);
    if (frame.trustedRequestId !== undefined) {
      const pending = this.pendingTrustedSessions.get(frame.trustedRequestId);
      if (!pending || frame.sessionId !== pending.sessionId || frame.controllerId !== pending.controllerId) return;
      this.pendingTrustedSessions.delete(frame.trustedRequestId);
      const scopes = grantedScopes.filter((scope) => pending.scopes.includes(scope));
      const session = { ...pending, scopes, connectedAt: Date.now() };
      this.activeSessions.set(frame.sessionId, session);
      this.startStatusBar(session);
      this.directServer?.grant({ ...frame, grantedScopes: scopes });
      return;
    }
    if (this.mode === 'assist' || active?.isAssistSession) {
      if (!active?.isAssistSession || active.controllerId !== frame.controllerId) {
        return;
      }
      this.directServer?.grant({
        ...frame,
        grantedScopes: grantedScopes.filter((scope) => active.scopes.includes(scope)),
      });
      return;
    }
    this.activeSessions.set(frame.sessionId, {
      ownedGrant: this.mode === 'owned',
      sessionId: frame.sessionId,
      controllerId: frame.controllerId,
      label: frame.controllerLabel,
      connectedAt: active?.connectedAt ?? Date.now(),
      scopes: grantedScopes,
    });
    this.directServer?.grant({ ...frame, grantedScopes });
  }

  private async handleAssistRequest(frame: AssistRequestFrame): Promise<void> {
    const requested = (frame.requestedScopes.length > 0
      ? frame.requestedScopes
      : [...DEFAULT_ASSIST_SCOPES]
    ).filter(isPermissionScope);

    if (this.activeSessions.size > 0 || this.pendingAssistRequest || this.pendingTrustedSessions.size > 0) {
      this.send({
        type: 'assist.decision',
        requestId: frame.requestId,
        sessionId: frame.sessionId,
        approved: false,
        grantedScopes: [],
        reason: '本机已有进行中的协助会话',
      });
      return;
    }

    this.pendingAssistRequest = frame;
    let approved = false;
    let grantedScopes: PermissionScope[] = [];
    let reason: string | undefined;
    let trustController = false;

    try {
      if (this.autoApprove) {
        approved = true;
        grantedScopes = requested;
      } else {
        const decision = await this.bridge.showAssistDialog({
          controllerLabel: frame.controllerLabel,
          requestedScopes: requested,
          ...(this.assistCode ? { assistCode: this.assistCode } : {}),
        });
        approved = decision.approved;
        grantedScopes = decision.approved
          ? decision.grantedScopes.filter((scope) => requested.includes(scope))
          : [];
        reason = decision.reason;
        trustController = decision.approved && decision.trustController === true;
      }
    } catch (error) {
      approved = false;
      reason = `授权弹窗失败：${error instanceof Error ? error.message : String(error)}`;
    }

    if (this.pendingAssistRequest !== frame) {
      return;
    }
    this.pendingAssistRequest = undefined;

    if (!approved) {
      this.send({
        type: 'assist.decision',
        requestId: frame.requestId,
        sessionId: frame.sessionId,
        approved: false,
        grantedScopes: [],
        ...(reason ? { reason } : {}),
      });
      return;
    }

    const session: ActiveSessionState = {
      sessionId: frame.sessionId,
      controllerId: frame.controllerId,
      label: frame.controllerLabel,
      connectedAt: Date.now(),
      scopes: grantedScopes,
      isAssistSession: true,
    };
    this.activeSessions.set(frame.sessionId, session);
    this.startStatusBar(session);
    let trustGrant: TrustGrantPayload | undefined;
    if (trustController) {
      try {
        trustGrant = this.issueTrustGrant(session).trustGrant;
      } catch (error) {
        console.error('[agent] 无法保存长期信任:', error);
      }
    }
    if (!this.send({
      type: 'assist.decision',
      requestId: frame.requestId,
      sessionId: frame.sessionId,
      approved: true,
      grantedScopes,
      ...(trustGrant ? { trustController: true, trustGrant } : {}),
    })) {
      if (trustGrant) this.trustStore.revoke(trustGrant.trustId);
      this.clearSession(frame.sessionId);
    }
  }

  private issueTrustGrant(active: ActiveSessionState): {
    record: TrustedControllerSummary;
    trustGrant: TrustGrantPayload;
  } {
    const { record, trustToken } = this.trustStore.issueGrant(active.controllerId, active.label, active.scopes);
    return {
      record,
      trustGrant: {
        trustId: record.trustId,
        trustToken,
        deviceId: this.deviceId,
        deviceName: this.deviceName,
        hostname: os.hostname(),
        scopes: record.scopes,
        grantedAt: record.grantedAt,
      },
    };
  }

  private handleTrustVerification(frame: TrustVerifyFrame): void {
    const busy = this.pendingAssistRequest || [...this.activeSessions.values()].some((session) => session.isAssistSession);
    const valid = !busy && typeof frame.requestId === 'string' && Boolean(frame.requestId) &&
      typeof frame.controllerId === 'string' && typeof frame.controllerLabel === 'string' &&
      typeof frame.trustToken === 'string' && /^[a-f0-9]{64}$/.test(frame.trustToken) &&
      Array.isArray(frame.requestedScopes);
    let record: TrustedControllerSummary | undefined;
    if (valid) {
      try {
        record = this.trustStore.verifyToken(frame.controllerId, frame.trustToken);
      } catch (error) {
        console.error('[agent] 无法读取或更新长期信任:', error);
      }
    }
    const grantedScopes = record
      ? record.scopes.filter((scope) => frame.requestedScopes.includes(scope))
      : [];
    if (record) {
      this.pendingTrustedSessions.set(frame.requestId, {
        sessionId: frame.requestId,
        controllerId: record.controllerId,
        label: record.controllerLabel,
        connectedAt: Date.now(),
        scopes: grantedScopes,
      });
    }
    if (!this.send({
      type: 'trust.verified',
      requestId: frame.requestId,
      approved: Boolean(record),
      grantedScopes,
      ...(!record ? { reason: busy ? '本机已有进行中的会话' : '长期信任凭据无效或已撤销' } : {}),
    }) && record) {
      this.pendingTrustedSessions.delete(frame.requestId);
    }
  }

  private startStatusBar(active: ActiveSessionState): void {
    if (this.statusBar) {
      return;
    }
    try {
      this.statusBar = this.bridge.startStatusBar(active.label, active.scopes, () => {
        this.revokeSessions('被控端用户点击立即断开');
      });
      this.statusBar.updateActivity(`已被 ${active.label} 控制`);
    } catch (error) {
      console.error(
        `[agent] 启动置顶状态条失败: ${error instanceof Error ? error.message : String(error)}`,
      );
    }
  }

  private closeStatusBar(): void {
    if (!this.statusBar) {
      return;
    }
    try {
      this.statusBar.close();
    } catch {
      // Status bar process may already be gone.
    }
    this.statusBar = undefined;
  }

  private clearSession(sessionId: string): void {
    if (this.pendingAssistRequest?.sessionId === sessionId) {
      this.pendingAssistRequest = undefined;
    }
    this.pendingTrustedSessions.delete(sessionId);
    const consumed = this.activeSessions.get(sessionId)?.isAssistSession;
    this.activeSessions.delete(sessionId);
    if (consumed) {
      this.clearInvite();
      this.scheduleInviteRefresh(100);
    }
    this.binaryVideo.delete(sessionId);
    this.grantExpiry.delete(sessionId);
    this.peers.get(sessionId)?.close();
    this.executor.systemAudio.release(sessionId);
    void this.executor.releaseSessionInput(sessionId).catch(() => {});
    this.stopVideo(sessionId);
    void this.nativeStreams.stop(sessionId).catch(() => {});
    this.directServer?.revoke(sessionId);
    if (this.activeSessions.size === 0) {
      this.closeStatusBar();
    }
  }

  private revokeSessions(reason: string, controllerId?: string): void {
    let revoked = false;
    for (const sessions of [this.activeSessions, this.pendingTrustedSessions]) {
      for (const session of sessions.values()) {
        if (controllerId === undefined || session.controllerId === controllerId) {
          this.clearSession(session.sessionId);
          this.send({ type: 'assist.revoke', sessionId: session.sessionId, reason });
          revoked = true;
        }
      }
    }
    if (revoked && !this.inviteLocked && this.allowAssistCode) {
      void this.refreshAssistInvite(this.preferredAssistPin);
    }
  }

  private async handleNativeStreamRpc(
    sessionId: string,
    method: 'nativeStream.start' | 'nativeStream.stop',
    raw: unknown,
    grantedScopes?: readonly PermissionScope[],
    isAi = false,
  ): Promise<unknown> {
    const session = this.activeSessions.get(sessionId);
    if (!session) throw new RpcError('no_active_session', '当前没有匹配的会话');
    if (raw !== undefined && (!raw || typeof raw !== 'object' || Array.isArray(raw))) {
      throw new RpcError('invalid_params', 'Native stream RPC params must be an object');
    }
    const params = (raw ?? {}) as NativeStreamStartParams & { streamId?: unknown };
    if (method === 'nativeStream.stop') {
      const streamId = typeof params.streamId === 'string' && params.streamId.length <= 128
        ? params.streamId
        : undefined;
      await this.nativeStreams.stop(sessionId, streamId);
      return { ok: true };
    }
    // The session scopes decide whether the native host may inject keyboard/mouse input. AI actors
    // additionally require ai_automation before the out-of-band UDP Ch1 input channel is allowed.
    const scopes = grantedScopes ?? session.scopes;
    if (!scopes.includes('view_screen')) {
      throw new RpcError('scope_denied', '当前会话未被授予 view_screen 所需的权限');
    }
    return this.nativeStreams.start(sessionId, params, scopes, isAi);
  }

  private stopVideo(sessionId?: string, streamId?: string): void {
    if (sessionId === undefined) {
      for (const id of this.videos.keys()) this.stopVideo(id);
      return;
    }
    const video = this.videos.get(sessionId);
    if (!video || (streamId !== undefined && video.streamId !== streamId)) return;
    this.videos.delete(sessionId);
    video.process?.stop();
  }

  private async handleVideoRpc(
    sessionId: string,
    method: 'video.start' | 'video.stop' | 'video.keyframe',
    raw: unknown,
  ): Promise<unknown> {
    if (!this.activeSessions.has(sessionId)) throw new RpcError('no_active_session', '当前没有匹配的会话');
    if (raw !== undefined && (!raw || typeof raw !== 'object' || Array.isArray(raw))) {
      throw new RpcError('invalid_params', 'Video RPC params must be an object');
    }
    const params = (raw ?? {}) as Partial<VideoStartParams>;
    const { streamId } = params;
    if (streamId !== undefined && (typeof streamId !== 'string' || !streamId.trim() || streamId.length > 128)) {
      throw new RpcError('invalid_params', 'Invalid video streamId');
    }
    if (method === 'video.stop') {
      this.stopVideo(sessionId, streamId);
      return { ok: true };
    }
    if (method === 'video.keyframe') {
      const video = this.videos.get(sessionId);
      return { ok: !!video && (streamId === undefined || video.streamId === streamId)
        && (video.process?.keyframe() ?? false) };
    }
    if (!streamId) throw new RpcError('invalid_params', 'video.start requires streamId');
    if (!this.bridge.startVideo) throw new RpcError('video_unavailable', 'H.264 video is unavailable');
    for (const [name, value, min, max] of [
      ['displayIndex', params.displayIndex, 0, 63], ['fps', params.fps, 1, 144],
      ['bitrateKbps', params.bitrateKbps, 100, 100_000], ['maxWidth', params.maxWidth, 0, 16_384],
    ] as const) {
      if (value !== undefined && (!Number.isInteger(value) || value < min || value > max || (name === 'maxWidth' && value === 1))) {
        throw new RpcError('invalid_params', 'Invalid video ' + name);
      }
    }
    const current = this.videos.get(sessionId);
    if (current?.streamId === streamId) return current.ready;
    this.stopVideo(sessionId);
    const previous = this.videoClosed.get(sessionId) ?? Promise.resolve();
    let seq = 0;
    let relayNeedsKeyframe = true;
    const prefix = this.binaryVideo.has(sessionId) && /^[a-zA-Z0-9_-]{1,128}$/.test(sessionId)
      ? Buffer.concat([Buffer.from([1, sessionId.length]), Buffer.from(sessionId)]) : undefined;
    const ready = previous.then(async () => {
      if (this.videos.get(sessionId) !== video) throw new RpcError('video_cancelled', 'Video request was superseded');
      const process = this.bridge.startVideo!({ ...params, streamId }, (packet) => {
        if (this.videos.get(sessionId) !== video) return;
        if (this.directServer?.sendBinary(sessionId, packet) || this.peers.get(sessionId)?.send(packet)) {
          relayNeedsKeyframe = true;
          return;
        }
        const frame = readVideoHeader(packet)!;
        if (!this.ws || this.ws.readyState !== WebSocket.OPEN || this.ws.bufferedAmount > 4 * 1024 * 1024) {
          relayNeedsKeyframe = true;
          return;
        }
        if (relayNeedsKeyframe && !frame.keyFrame) return;
        relayNeedsKeyframe = false;
        if (prefix) {
          this.ws.send(Buffer.concat([prefix, packet]), {binary: true});
          return;
        }
        const { keyFrame, width, height, timestampMs } = frame;
        this.send({ type: 'video.frame', sessionId, seq: seq++, keyFrame, width, height, timestampMs,
          dataBase64: packet.subarray(NXV1_HEADER_BYTES).toString('base64') });
      });
      video.process = process;
      void process.closed.then(() => {
        if (this.videos.get(sessionId) === video) this.videos.delete(sessionId);
      });
      try {
        const result = await process.ready;
        if (this.videos.get(sessionId) !== video) throw new RpcError('video_cancelled', 'Video request was superseded');
        return result;
      } catch (error) {
        process.stop();
        throw error;
      }
    });
    const video: { streamId: string; ready: Promise<VideoStartResult>; process?: VideoProcess } = { streamId, ready };
    this.videos.set(sessionId, video);
    const closed = ready.catch(() => undefined).then(() => video.process?.closed).catch(() => undefined);
    this.videoClosed.set(sessionId, closed);
    void closed.then(() => {
      if (this.videoClosed.get(sessionId) === closed) this.videoClosed.delete(sessionId);
    });
    try {
      return await ready;
    } catch (error) {
      if (this.videos.get(sessionId) === video) this.videos.delete(sessionId);
      throw error;
    }
  }

  private async answerPeer(signal: PeerSignal): Promise<void> {
    const id = signal.sessionId;
    const session = this.activeSessions.get(id);
    const expires = this.grantExpiry.get(id);
    if (this.requestedDirectPort === -1 || process.env.NEXDESK_RTC === '0' || !session?.scopes.includes('view_screen') ||
        !expires || Date.now() >= expires || typeof signal.sdp !== 'string' || signal.sdp.length > 32768) return;
    const {PeerLink, iceServer} = await import('@nexdesk/protocol/peer');
    if (this.activeSessions.get(id) !== session || expires <= Date.now()) return;
    this.peers.get(id)?.close();
    const active = () => this.activeSessions.get(id) === session && this.peers.get(id) === link && Date.now() < expires;
    const expiry = setTimeout(() => link.close(), Math.min(2147483647, expires - Date.now()));
    expiry.unref();
    const link: PeerLink = new PeerLink(id, signal.negotiation, iceServer(this.serverUrl), {
      signal: answer => { if (active()) this.send(answer); },
      ready: () => { if (active()) this.videos.get(id)?.process?.keyframe(); },
      closed: () => {
        clearTimeout(expiry);
        if (this.peers.get(id) === link) {
          this.peers.delete(id);
          this.videos.get(id)?.process?.keyframe();
        }
      },
      data: data => {
        if (!active() || typeof data !== 'string') return;
        const frame = JSON.parse(data) as RpcRequestFrame;
        if (frame.type !== 'rpc.request' || frame.sessionId !== id || typeof frame.method !== 'string' ||
            typeof frame.requestId !== 'string' || !frame.requestId || typeof frame.actor !== 'string' || !frame.actor.trim()) return;
        void this.executeRpcRequest(frame, session.scopes, session.controllerId, session.label)
          .then(response => { if (active() && !link.send(JSON.stringify(response))) link.close(); })
          .catch(() => link.close());
      },
    });
    this.peers.set(id, link);
    try { await link.accept(signal); } catch { link.close(); }
  }

  private async handleRpcRequest(frame: RpcRequestFrame): Promise<void> {
    const session = this.activeSessions.get(frame.sessionId);
    const internalWol = this.mode === 'owned' && frame.method === 'power.wol' &&
      frame.actor === 'owner:wol-api' && frame.sessionId.startsWith('wol_');
    if (internalWol) {
      this.send(await this.executeRpcRequest(frame, ALL_PERMISSION_SCOPES));
      return;
    }
    if (!session) {
      this.send({
        type: 'rpc.response',
        requestId: frame.requestId,
        sessionId: frame.sessionId,
        ok: false,
        error: {
          code: 'no_active_session',
          message: '当前没有匹配的会话，请重新连接',
        },
      });
      return;
    }
    this.send(await this.executeRpcRequest(frame, session.scopes));
  }

  private async executeRpcRequest(
    frame: RpcRequestFrame,
    grantedScopes: readonly PermissionScope[],
    controllerId?: string,
    controllerLabel?: string,
  ): Promise<object> {
    const startedAt = Date.now();
    try {
      if (this.mode === 'owned' && this.activeSessions.get(frame.sessionId)?.isAssistSession && frame.method === 'shell.exec') {
        const params = frame.params;
        if (params && typeof params === 'object' && 'command' in params && typeof params.command === 'string' &&
            assessCommandRisk(params.command).level === 'confirm' &&
            (controllerId !== undefined || !('allowConfirmBypass' in params) || params.allowConfirmBypass !== true)) {
          throw new RpcError('command_requires_confirmation', '该命令需要被控端用户明确确认', 'confirm');
        }
      }
      const result = await this.executor.executeRaw(frame.method, frame.params, {
        sessionId: frame.sessionId,
        actor: frame.actor,
        grantedScopes,
        isAi: [frame.actor, controllerId, controllerLabel].some((actor) => actor !== undefined && isAiActor(actor)),
        allowConfirmBypass: controllerId === undefined,
        ownedAudio: this.activeSessions.get(frame.sessionId)?.ownedGrant === true,
        audioControllerLabel: this.activeSessions.get(frame.sessionId)?.label,
      });
      return {
        type: 'rpc.response',
        requestId: frame.requestId,
        sessionId: frame.sessionId,
        ok: true,
        result,
        durationMs: Date.now() - startedAt,
      };
    } catch (error) {
      const rpcError =
        error instanceof RpcError
          ? error
          : new RpcError('internal_error', error instanceof Error ? error.message : String(error));
      return {
        type: 'rpc.response',
        requestId: frame.requestId,
        sessionId: frame.sessionId,
        ok: false,
        error: {
          code: rpcError.code,
          message: rpcError.message,
          ...(rpcError.riskLevel ? { riskLevel: rpcError.riskLevel } : {}),
        },
        durationMs: Date.now() - startedAt,
      };
    }
  }
}

export function createNexDeskAgent(config: NexDeskAgentConfig = {}): NexDeskAgent {
  return new NexDeskAgent(config);
}
