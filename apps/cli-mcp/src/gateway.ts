import { spawn } from 'node:child_process';
import fs from 'node:fs';
import http from 'node:http';
import type { IncomingMessage, ServerResponse } from 'node:http';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import {
  REQUIRED_SCOPE_BY_METHOD,
  type AuditEvent,
  type PermissionScope,
  type RpcMethod,
  type RpcMethodMap,
  type StreamPrepareParams,
  type StreamPrepareResult,
} from '@nexdesk/protocol';
import {
  DEFAULT_GATEWAY_PORT,
  loadConfig,
  saveConfig,
  type NexDeskConfig,
} from './config.js';
import {
  NexDeskClient,
  NexDeskClientError,
  coercePermissionScopes,
  type ActiveSession,
} from './client.js';

const MAX_BODY_BYTES = 64 * 1024 * 1024;
const DEFAULT_AUDIT_LIMIT = 200;
const MAX_AUDIT_LIMIT = 200;

export interface LocalGatewayOptions {
  /** 覆盖配置文件 / 环境变量中的值（仅用于当前进程）。 */
  config?: Partial<NexDeskConfig>;
  /** 监听地址，出于安全考虑默认仅 127.0.0.1。 */
  host?: string;
  /** 监听端口，默认 18792；传 0 可让系统分配（测试用）。 */
  port?: number;
  /** 是否在启动时自动连接信令服，默认 true。 */
  autoConnect?: boolean;
  /** 断线重连间隔，默认 5000ms。 */
  reconnectDelayMs?: number;
  /** 内存中保留的最近审计条数，默认 200。 */
  maxAuditEvents?: number;
  /** 默认 actor 标记，默认 human:desktop。 */
  defaultActor?: string;
  /** 日志输出函数（默认写 stderr）。 */
  logger?: (message: string) => void;
}

export interface LocalGateway {
  readonly server: http.Server;
  readonly client: NexDeskClient;
  readonly config: NexDeskConfig;
  readonly port: number;
  readonly url: string;
  close(): Promise<void>;
}

interface SseClient {
  res: ServerResponse;
}

interface RpcCallBody {
  sessionId?: unknown;
  method?: unknown;
  params?: unknown;
  actor?: unknown;
  timeoutMs?: unknown;
}

class HttpError extends Error {
  readonly status: number;
  readonly code: string;

  constructor(status: number, message: string, code = 'BAD_REQUEST') {
    super(message);
    this.name = 'HttpError';
    this.status = status;
    this.code = code;
  }
}

function asRecord(value: unknown): Record<string, unknown> {
  if (value === null || typeof value !== 'object' || Array.isArray(value)) {
    return {};
  }
  return value as Record<string, unknown>;
}

function optionalString(value: unknown): string | undefined {
  if (typeof value !== 'string') {
    return undefined;
  }
  const trimmed = value.trim();
  return trimmed.length > 0 ? trimmed : undefined;
}

function requiredString(value: unknown, field: string): string {
  const cleaned = optionalString(value);
  if (!cleaned) {
    throw new HttpError(400, `缺少必填字段: ${field}`);
  }
  return cleaned;
}

function optionalBoolean(value: unknown, field: string): boolean | undefined {
  if (value === undefined || value === null) {
    return undefined;
  }
  if (typeof value !== 'boolean') {
    throw new HttpError(400, `字段 ${field} 必须是布尔值`);
  }
  return value;
}

function optionalNumber(
  value: unknown,
  field: string,
  bounds?: { min?: number; max?: number; integer?: boolean },
): number | undefined {
  if (value === undefined || value === null) {
    return undefined;
  }
  if (typeof value !== 'number' || !Number.isFinite(value)) {
    throw new HttpError(400, `字段 ${field} 必须是数字`);
  }
  if (bounds?.integer && !Number.isInteger(value)) {
    throw new HttpError(400, `字段 ${field} 必须是整数`);
  }
  if (bounds?.min !== undefined && value < bounds.min) {
    throw new HttpError(400, `字段 ${field} 不能小于 ${bounds.min}`);
  }
  if (bounds?.max !== undefined && value > bounds.max) {
    throw new HttpError(400, `字段 ${field} 不能大于 ${bounds.max}`);
  }
  return value;
}

function parseScopes(value: unknown): PermissionScope[] | undefined {
  if (value === undefined || value === null) {
    return undefined;
  }
  if (!Array.isArray(value) || value.some((item) => typeof item !== 'string')) {
    throw new HttpError(400, '字段 scopes 必须是字符串数组');
  }
  try {
    return coercePermissionScopes(value as string[]);
  } catch (error) {
    throw new HttpError(400, (error as Error).message);
  }
}

function parseServerUrl(value: unknown): string | undefined {
  const raw = optionalString(value);
  if (!raw) {
    return undefined;
  }
  let url: URL;
  try {
    url = new URL(raw);
  } catch {
    throw new HttpError(400, `serverUrl 不是合法 URL: ${raw}`);
  }
  if (url.protocol !== 'ws:' && url.protocol !== 'wss:') {
    throw new HttpError(400, 'serverUrl 必须使用 ws:// 或 wss:// 协议');
  }
  return raw;
}

function setCors(res: ServerResponse): void {
  res.setHeader('Access-Control-Allow-Origin', '*');
  res.setHeader('Access-Control-Allow-Methods', 'GET,POST,OPTIONS');
  res.setHeader('Access-Control-Allow-Headers', 'Content-Type,Authorization,X-Requested-With');
  res.setHeader('Access-Control-Max-Age', '86400');
}

function sendJson(res: ServerResponse, status: number, body: unknown): void {
  setCors(res);
  const payload = JSON.stringify(body);
  res.statusCode = status;
  res.setHeader('Content-Type', 'application/json; charset=utf-8');
  res.setHeader('Cache-Control', 'no-store');
  res.end(payload);
}

async function readJsonBody(req: IncomingMessage): Promise<Record<string, unknown>> {
  const chunks: Buffer[] = [];
  let total = 0;
  for await (const chunk of req) {
    const buffer = Buffer.isBuffer(chunk) ? chunk : Buffer.from(chunk);
    total += buffer.length;
    if (total > MAX_BODY_BYTES) {
      throw new HttpError(413, `请求体超过 ${MAX_BODY_BYTES} 字节限制`);
    }
    chunks.push(buffer);
  }
  if (total === 0) {
    return {};
  }
  try {
    return asRecord(JSON.parse(Buffer.concat(chunks).toString('utf8')));
  } catch {
    throw new HttpError(400, '请求体不是合法 JSON');
  }
}

function errorResponse(res: ServerResponse, error: unknown): void {
  if (res.headersSent) {
    res.end();
    return;
  }
  if (error instanceof HttpError) {
    sendJson(res, error.status, {
      error: error.message,
      code: error.code,
      details: { code: error.code, message: error.message },
    });
    return;
  }
  if (error instanceof NexDeskClientError) {
    const status =
      error.riskLevel === 'blocked'
        ? 403
        : error.riskLevel === 'confirm'
          ? 409
          : error.code === 'TIMEOUT'
            ? 504
            : error.code === 'NOT_CONNECTED'
              ? 503
              : 502;
    sendJson(res, status, {
      error: error.message,
      code: error.code,
      ...(error.riskLevel ? { riskLevel: error.riskLevel } : {}),
      details: {
        code: error.code,
        message: error.message,
        ...(error.riskLevel ? { riskLevel: error.riskLevel } : {}),
      },
    });
    return;
  }
  sendJson(res, 500, {
    error: error instanceof Error ? error.message : String(error),
    code: 'INTERNAL_ERROR',
  });
}

/** 搜索本机 Moonlight-QT 可执行文件。 */
export function findMoonlightExecutable(): { executable?: string; searched: string[] } {
  const searched: string[] = [];
  const seen = new Set<string>();
  const pushCandidate = (candidate: string | undefined): void => {
    if (!candidate) {
      return;
    }
    const normalized = path.resolve(candidate);
    if (!seen.has(normalized.toLowerCase())) {
      seen.add(normalized.toLowerCase());
      searched.push(normalized);
    }
  };

  pushCandidate(process.env.NEXDESK_MOONLIGHT_PATH);

  const programFiles = process.env.ProgramFiles ?? 'C:\\Program Files';
  const programFilesX86 = process.env['ProgramFiles(x86)'] ?? 'C:\\Program Files (x86)';
  const localAppData = process.env.LOCALAPPDATA ?? '';
  for (const root of [programFiles, programFilesX86]) {
    pushCandidate(path.join(root, 'Moonlight Game Streaming', 'Moonlight.exe'));
    pushCandidate(path.join(root, 'Moonlight Qt', 'Moonlight.exe'));
    pushCandidate(path.join(root, 'Moonlight', 'Moonlight.exe'));
  }
  if (localAppData) {
    pushCandidate(path.join(localAppData, 'Programs', 'Moonlight Game Streaming', 'Moonlight.exe'));
    pushCandidate(path.join(localAppData, 'Moonlight Game Streaming', 'Moonlight.exe'));
  }

  for (const candidate of searched) {
    if (candidate && fs.existsSync(candidate)) {
      return { executable: candidate, searched };
    }
  }

  const pathEntries = (process.env.PATH ?? '').split(path.delimiter);
  for (const entry of pathEntries) {
    if (!entry) {
      continue;
    }
    for (const name of ['moonlight.exe', 'moonlight-qt.exe', 'Moonlight.exe']) {
      const candidate = path.join(entry, name);
      pushCandidate(candidate);
      if (fs.existsSync(candidate)) {
        return { executable: candidate, searched };
      }
    }
  }

  return { searched };
}

interface MoonlightLaunchResult {
  launched: boolean;
  executable?: string;
  args: string[];
  pid?: number;
  error?: string;
  searchedPaths?: string[];
}

function quoteCommandPart(part: string): string {
  return /\s/.test(part) ? `"${part.replace(/"/g, '\\"')}"` : part;
}

/** 生成便于用户复制到终端的 Moonlight 启动命令。 */
function formatMoonlightCommand(executable: string | undefined, args: string[]): string {
  return [executable, ...args]
    .filter((part): part is string => typeof part === 'string' && part.length > 0)
    .map(quoteCommandPart)
    .join(' ');
}

async function launchMoonlight(prepared: StreamPrepareResult): Promise<MoonlightLaunchResult> {
  const args = Array.isArray(prepared.moonlightArgs)
    ? prepared.moonlightArgs.filter((item): item is string => typeof item === 'string' && item.length > 0)
    : [];

  const { executable, searched } = findMoonlightExecutable();
  if (!executable) {
    return {
      launched: false,
      args,
      error: '未在本机找到 Moonlight-QT，可设置 NEXDESK_MOONLIGHT_PATH 指向 Moonlight.exe',
      searchedPaths: searched,
    };
  }
  if (args.length === 0) {
    return {
      launched: false,
      executable,
      args,
      error: '远端未返回 moonlightArgs，无法自动拉起串流客户端',
    };
  }

  const child = spawn(executable, args, {
    detached: true,
    stdio: 'ignore',
    windowsHide: false,
  });
  try {
    await new Promise<void>((resolve, reject) => {
      const timer = setTimeout(() => {
        reject(new Error('等待 Moonlight 进程启动超时'));
      }, 5_000);
      timer.unref?.();
      child.once('spawn', () => {
        clearTimeout(timer);
        resolve();
      });
      child.once('error', (error) => {
        clearTimeout(timer);
        reject(error);
      });
    });
  } catch (error) {
    return {
      launched: false,
      executable,
      args,
      error: `拉起 Moonlight 失败: ${(error as Error).message}`,
    };
  }
  child.unref();

  return {
    launched: true,
    executable,
    args,
    ...(child.pid !== undefined ? { pid: child.pid } : {}),
  };
}

/**
 * 创建本机控制网关（供 Desktop UI 使用的 REST + SSE 服务）。
 * 默认只绑定 127.0.0.1:18792。
 */
export async function createLocalGateway(options: LocalGatewayOptions = {}): Promise<LocalGateway> {
  let config = loadConfig(options.config);
  const host = options.host?.trim() || '127.0.0.1';
  const requestedPort = options.port ?? DEFAULT_GATEWAY_PORT;
  const reconnectDelayMs = options.reconnectDelayMs ?? 5_000;
  const maxAuditEvents = options.maxAuditEvents ?? DEFAULT_AUDIT_LIMIT;
  const defaultActor = options.defaultActor ?? 'human:desktop';
  const logger = options.logger ?? ((message: string) => console.error(`[nexdesk-gateway] ${message}`));

  const audits: AuditEvent[] = [];
  const activeSessions = new Map<string, ActiveSession>();
  const sseClients = new Set<SseClient>();
  let closed = false;
  let eventSequence = 0;
  let reconnectTimer: NodeJS.Timeout | null = null;

  const broadcast = (payload: { type: string } & Record<string, unknown>): void => {
    eventSequence += 1;
    // 使用默认 message 事件（不写 event: 字段），桌面 UI 的 EventSource.onmessage 才能收到；
    // payload.type 区分 audit / session.opened / session.closed / status。
    const frame = `id: ${eventSequence}\ndata: ${JSON.stringify(payload)}\n\n`;
    for (const sse of sseClients) {
      if (sse.res.writableEnded || sse.res.destroyed) {
        sseClients.delete(sse);
        continue;
      }
      try {
        sse.res.write(frame);
      } catch {
        sseClients.delete(sse);
      }
    }
  };

  const buildSessionView = (session: ActiveSession) => ({
    sessionId: session.sessionId,
    mode: session.mode,
    device: session.device,
    grantedScopes: session.grantedScopes,
    connectedAt: session.connectedAt,
    ...(session.directControlUrl ? { directControlUrl: session.directControlUrl } : {}),
  });

  let client: NexDeskClient;

  const buildStatus = () => ({
    connectedToSignaling: client.connected,
    serverUrl: config.serverUrl,
    hasOwnerAccess: client.hasOwnerAccess,
    activeSessions: [...activeSessions.values()].map(buildSessionView),
  });

  const broadcastStatus = (): void => {
    broadcast({ type: 'status', ...buildStatus() });
  };

  const wireClient = (instance: NexDeskClient): void => {
    instance.on('audit', (event) => {
      // 与信令服一致：最新事件排在最前，供桌面 UI 直接渲染。
      audits.unshift(event);
      if (audits.length > maxAuditEvents) {
        audits.length = maxAuditEvents;
      }
      broadcast({ type: 'audit', event });
    });
    instance.on('sessionOpened', (session) => {
      activeSessions.set(session.sessionId, session);
      broadcast({ type: 'session.opened', session: buildSessionView(session) });
      broadcastStatus();
    });
    instance.on('sessionClosed', (info) => {
      activeSessions.delete(info.sessionId);
      broadcast({ type: 'session.closed', sessionId: info.sessionId, reason: info.reason });
      broadcastStatus();
    });
    instance.on('connected', () => {
      if (reconnectTimer) {
        clearTimeout(reconnectTimer);
        reconnectTimer = null;
      }
      broadcastStatus();
    });
    instance.on('disconnected', (info) => {
      broadcast({ type: 'gateway.disconnected', code: info.code, reason: info.reason });
      broadcastStatus();
      scheduleReconnect();
    });
    instance.on('error', (error) => {
      logger(`客户端错误: ${error.message}`);
    });
  };

  const makeClient = (): NexDeskClient => {
    const instance = new NexDeskClient({
      serverUrl: config.serverUrl,
      ownerToken: config.ownerToken,
      controllerLabel: config.controllerLabel,
      defaultActor,
    });
    wireClient(instance);
    return instance;
  };

  client = makeClient();

  const scheduleReconnect = (): void => {
    if (closed || reconnectTimer) {
      return;
    }
    reconnectTimer = setTimeout(() => {
      reconnectTimer = null;
      if (closed || client.connected) {
        return;
      }
      void client.connect().catch((error: unknown) => {
        logger(`重连信令服失败: ${(error as Error).message}`);
        scheduleReconnect();
      });
    }, reconnectDelayMs);
    reconnectTimer.unref?.();
  };

  const ensureConnected = async (): Promise<void> => {
    if (client.connected) {
      return;
    }
    try {
      await client.connect();
    } catch (error) {
      throw new HttpError(503, `尚未连接信令服: ${(error as Error).message}`, 'NOT_CONNECTED');
    }
  };

  const replaceClient = async (): Promise<string | undefined> => {
    if (reconnectTimer) {
      clearTimeout(reconnectTimer);
      reconnectTimer = null;
    }
    activeSessions.clear();
    const previous = client;
    await previous.close().catch(() => undefined);
    client = makeClient();
    try {
      await client.connect();
      return undefined;
    } catch (error) {
      scheduleReconnect();
      return (error as Error).message;
    }
  };

  const handleRequest = async (req: IncomingMessage, res: ServerResponse): Promise<void> => {
    if (req.method === 'OPTIONS') {
      setCors(res);
      res.statusCode = 204;
      res.end();
      return;
    }

    const url = new URL(req.url ?? '/', `http://${req.headers.host ?? `${host}:${requestedPort}`}`);
    const route = `${req.method ?? 'GET'} ${url.pathname}`;

    switch (route) {
      case 'GET /health': {
        sendJson(res, 200, { ok: true, service: 'nexdesk-local-gateway' });
        return;
      }

      case 'GET /api/status': {
        sendJson(res, 200, buildStatus());
        return;
      }

      case 'GET /api/audit': {
        const limitRaw = Number(url.searchParams.get('limit') ?? DEFAULT_AUDIT_LIMIT);
        const limit = Number.isFinite(limitRaw)
          ? Math.min(Math.max(Math.trunc(limitRaw), 1), MAX_AUDIT_LIMIT)
          : DEFAULT_AUDIT_LIMIT;
        sendJson(res, 200, { events: audits.slice(0, limit) });
        return;
      }

      case 'GET /api/devices': {
        await ensureConnected();
        const devices = await client.listDevices();
        sendJson(res, 200, { devices });
        return;
      }

      case 'POST /api/config': {
        const body = await readJsonBody(req);
        const nextServerUrl = parseServerUrl(body.serverUrl);
        const patch: Partial<NexDeskConfig> = {};
        if (nextServerUrl !== undefined) {
          patch.serverUrl = nextServerUrl;
        }
        if (typeof body.ownerToken === 'string') {
          patch.ownerToken = body.ownerToken.trim();
        }
        if (typeof body.controllerLabel === 'string') {
          patch.controllerLabel = body.controllerLabel.trim();
        }
        if (Object.keys(patch).length === 0) {
          throw new HttpError(400, '没有可更新的配置字段（serverUrl / ownerToken / controllerLabel）');
        }
        config = saveConfig(patch);
        const connectionError = await replaceClient();
        sendJson(res, 200, {
          ...buildStatus(),
          ...(connectionError ? { connectionError } : {}),
        });
        return;
      }

      case 'POST /api/connect/owned': {
        await ensureConnected();
        const body = await readJsonBody(req);
        const deviceId = requiredString(body.deviceId, 'deviceId');
        const scopes = parseScopes(body.scopes);
        const session = await client.connectOwned(deviceId, scopes);
        sendJson(res, 200, buildSessionView(session));
        return;
      }

      case 'POST /api/connect/assist': {
        await ensureConnected();
        const body = await readJsonBody(req);
        const assistCode = requiredString(body.assistCode, 'assistCode');
        const pin = requiredString(body.pin, 'pin');
        const scopes = parseScopes(body.scopes);
        const session = await client.connectAssist(assistCode, pin, scopes);
        sendJson(res, 200, buildSessionView(session));
        return;
      }

      case 'POST /api/disconnect': {
        const body = await readJsonBody(req);
        const sessionId = requiredString(body.sessionId, 'sessionId');
        const reason = optionalString(body.reason);
        await client.disconnect(sessionId, reason);
        sendJson(res, 200, { ok: true, sessionId });
        return;
      }

      case 'POST /api/rpc': {
        await ensureConnected();
        const body = (await readJsonBody(req)) as RpcCallBody;
        const sessionId = requiredString(body.sessionId, 'sessionId');
        const method = requiredString(body.method, 'method');
        if (!(method in REQUIRED_SCOPE_BY_METHOD)) {
          throw new HttpError(400, `不支持的 RPC 方法: ${method}`, 'UNKNOWN_METHOD');
        }
        const rpcMethod = method as RpcMethod;
        const timeoutMs = optionalNumber(body.timeoutMs, 'timeoutMs', {
          min: 1_000,
          max: 600_000,
          integer: true,
        });
        const actor = optionalString(body.actor) ?? defaultActor;
        const result = await client.rpc(
          sessionId,
          rpcMethod,
          (body.params ?? {}) as RpcMethodMap[typeof rpcMethod]['params'],
          actor,
          timeoutMs,
        );
        // 直接透传 RPC 结果，符合桌面 UI/CLI 对 shell.exec、screen.capture 等的消费方式。
        sendJson(res, 200, result);
        return;
      }

      case 'POST /api/stream/launch': {
        await ensureConnected();
        const body = await readJsonBody(req);
        const sessionId = requiredString(body.sessionId, 'sessionId');
        const params: StreamPrepareParams = {
          width: optionalNumber(body.width, 'width', { min: 320, max: 16_384, integer: true }),
          height: optionalNumber(body.height, 'height', { min: 200, max: 16_384, integer: true }),
          fps: optionalNumber(body.fps, 'fps', { min: 1, max: 480, integer: true }),
          bitrateKbps: optionalNumber(body.bitrateKbps, 'bitrateKbps', {
            min: 500,
            max: 500_000,
            integer: true,
          }),
          chroma444: optionalBoolean(body.chroma444, 'chroma444'),
          hdr: optionalBoolean(body.hdr, 'hdr'),
          useVirtualDisplay: optionalBoolean(body.useVirtualDisplay, 'useVirtualDisplay'),
          privacyScreen: optionalBoolean(body.privacyScreen, 'privacyScreen'),
        };
        const prepared = await client.rpc(
          sessionId,
          'stream.prepare',
          params,
          defaultActor,
          120_000,
        );
        const moonlight = await launchMoonlight(prepared);
        sendJson(res, 200, {
          sessionId,
          launched: moonlight.launched,
          command: formatMoonlightCommand(moonlight.executable, moonlight.args),
          prepare: prepared,
          moonlight,
        });
        return;
      }

      case 'GET /api/mcp-config': {
        const mcpScript = fileURLToPath(new URL('./mcp.js', import.meta.url));
        sendJson(res, 200, {
          mcpServers: {
            nexdesk: {
              type: 'stdio',
              command: process.execPath,
              args: [mcpScript],
              env: {
                NEXDESK_SERVER: config.serverUrl,
                NEXDESK_OWNER_TOKEN: config.ownerToken,
                NEXDESK_CONTROLLER_LABEL: config.controllerLabel,
              },
            },
          },
          cliHint: `${process.execPath} "${mcpScript}"`,
        });
        return;
      }

      case 'GET /api/events': {
        setCors(res);
        res.writeHead(200, {
          'Content-Type': 'text/event-stream; charset=utf-8',
          'Cache-Control': 'no-cache, no-transform',
          Connection: 'keep-alive',
          'X-Accel-Buffering': 'no',
        });
        res.write('retry: 3000\n\n');
        const sse: SseClient = { res };
        sseClients.add(sse);
        res.write(`data: ${JSON.stringify({ type: 'status', ...buildStatus() })}\n\n`);

        const cleanup = (): void => {
          sseClients.delete(sse);
        };
        req.on('close', cleanup);
        res.on('close', cleanup);
        res.on('error', cleanup);
        return;
      }

      default: {
        sendJson(res, 404, {
          error: { code: 'NOT_FOUND', message: `未知接口: ${route}` },
        });
        return;
      }
    }
  };

  const server = http.createServer((req, res) => {
    void handleRequest(req, res).catch((error: unknown) => {
      logger(`请求失败 ${req.method ?? 'GET'} ${req.url ?? ''}: ${(error as Error).message}`);
      errorResponse(res, error);
    });
  });

  const heartbeat = setInterval(() => {
    for (const sse of sseClients) {
      if (sse.res.writableEnded || sse.res.destroyed) {
        sseClients.delete(sse);
        continue;
      }
      try {
        sse.res.write(`: ping ${Date.now()}\n\n`);
      } catch {
        sseClients.delete(sse);
      }
    }
  }, 15_000);
  heartbeat.unref?.();

  const port = await new Promise<number>((resolve, reject) => {
    const onError = (error: Error): void => {
      server.off('listening', onListening);
      reject(error);
    };
    const onListening = (): void => {
      server.off('error', onError);
      const address = server.address();
      if (address && typeof address === 'object') {
        resolve(address.port);
      } else {
        resolve(requestedPort);
      }
    };
    server.once('error', onError);
    server.once('listening', onListening);
    server.listen(requestedPort, host);
  });

  const close = async (): Promise<void> => {
    if (closed) {
      return;
    }
    closed = true;
    if (reconnectTimer) {
      clearTimeout(reconnectTimer);
      reconnectTimer = null;
    }
    clearInterval(heartbeat);
    for (const sse of sseClients) {
      try {
        sse.res.end();
      } catch {
        // ignore
      }
    }
    sseClients.clear();
    await client.close().catch(() => undefined);
    await new Promise<void>((resolve) => {
      server.close(() => resolve());
      // 本地 UI 使用 keep-alive / SSE 长连接，关闭时强制收敛剩余连接，避免退出被拖住。
      server.closeIdleConnections();
      server.closeAllConnections();
    });
  };

  const gateway: LocalGateway = {
    server,
    get client() {
      return client;
    },
    get config() {
      return config;
    },
    port,
    url: `http://${host}:${port}`,
    close,
  };

  if (options.autoConnect !== false) {
    void client.connect().catch((error: unknown) => {
      logger(`启动时连接信令服失败: ${(error as Error).message}`);
      scheduleReconnect();
    });
  }

  return gateway;
}
