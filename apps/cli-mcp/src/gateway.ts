import { spawn, type ChildProcess } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import fs from 'node:fs';
import http from 'node:http';
import type { IncomingMessage, ServerResponse } from 'node:http';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import WebSocket, { WebSocketServer } from 'ws';
import {
  REQUIRED_SCOPE_BY_METHOD,
  type AccountInfo,
  type AuditEvent,
  type DeviceInfo,
  type NativeStreamStartParams,
  type NativeStreamStartResult,
  type PermissionScope,
  type RpcMethod,
  type RpcMethodMap,
  type StreamPrepareParams,
  type StreamPrepareResult,
} from '@nexdesk/protocol';
import {
  DEFAULT_GATEWAY_PORT,
  listSavedHosts,
  loadConfig,
  parseAccountInfo,
  removeSavedHost,
  upsertSavedHost,
  saveConfig,
  type NexDeskConfig,
} from './config.js';
import {
  NexDeskClient,
  NexDeskClientError,
  coercePermissionScopes,
  parseQuickConnectInput,
  type ActiveSession,
} from './client.js';
import { getMeshStatus, launchMeshUi } from './mesh.js';
import { acceptsInput, InputChannel } from './input-channel.js';
import {
  collectLocalIpv4Interfaces,
  resolveNativeViewerExecutable,
  selectNativeStreamTarget,
  type LocalIpv4Interface,
} from './native-stream.js';

const MAX_BODY_BYTES = 64 * 1024 * 1024;
const DEFAULT_AUDIT_LIMIT = 200;
const MAX_AUDIT_LIMIT = 200;
const NATIVE_STREAM_KEY_ENV = 'NEXDESK_NATIVE_STREAM_KEY';
const NATIVE_STREAM_VIEWER_STOP_GRACE_MS = 1_500;

export interface NativeStreamGatewayOptions {
  /** Override viewer executable lookup (tests). */
  resolveViewerExecutable?: () => string | undefined;
  /** Override the viewer child process spawner (tests). */
  spawnViewer?: (
    executable: string,
    args: string[],
    options: { env: NodeJS.ProcessEnv; windowsHide: boolean; stdio: 'ignore' },
  ) => ChildProcess;
  /** Override local IPv4 enumeration used for same-subnet target selection (tests). */
  localIpv4?: () => LocalIpv4Interface[];
}

export interface LocalGatewayOptions {
  /** 覆盖配置文件 / 环境变量中的值（仅用于当前进程）。 */
  config?: Partial<NexDeskConfig>;
  /** 监听地址，出于安全考虑默认仅 127.0.0.1。 */
  host?: string;
  /** 监听端口，默认 18792；传 0 可让系统分配（测试用）。 */
  port?: number;
  /** 是否在启动时自动连接信令服，默认 true。 */
  autoConnect?: boolean;
  /** 允许手机等非 loopback 客户端访问。 */
  mobileAccess?: boolean;
  /** 非 loopback 访问口令。 */
  accessPin?: string;
  /** 静态前端目录；默认尝试同仓库 apps/desktop-ui/dist。 */
  frontendDist?: string;
  /** 断线重连间隔，默认 5000ms。 */
  reconnectDelayMs?: number;
  /** 内存中保留的最近审计条数，默认 200。 */
  maxAuditEvents?: number;
  /** 默认 actor 标记，默认 human:desktop。 */
  defaultActor?: string;
  /** 日志输出函数（默认写 stderr）。 */
  logger?: (message: string) => void;
  /** 原生极速窗口的可测试依赖覆盖（生产环境使用默认值）。 */
  nativeStream?: NativeStreamGatewayOptions;
}

const buildSessionView = (session: ActiveSession) => ({
  sessionId: session.sessionId,
  mode: session.mode,
  device: session.device,
  grantedScopes: session.grantedScopes,
  ...(session.trusted ? { trusted: true } : {}),
  connectedAt: session.connectedAt,
  ...(session.directControlUrl ? { directControlUrl: session.directControlUrl } : {}),
  transport: session.transport,
  ...(session.measured ? {measured: session.measured} : {}),
  ...(session.directEndpoint ? { directEndpoint: session.directEndpoint } : {}),
  ...(session.directRttMs !== undefined ? { directRttMs: session.directRttMs } : {}),
});

export interface GatewayStatus {
  gatewayId: string;
  controllerId: string;
  connectedToSignaling: boolean;
  serverUrl: string;
  hasOwnerAccess: boolean;
  account?: AccountInfo | null;
  activeSessions: ReturnType<typeof buildSessionView>[];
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
  local: boolean;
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

interface ActiveNativeStream {
  sessionId: string;
  streamId: string;
  host: string;
  port: number;
  codec: string;
  encryption: string;
  audio: string;
  allowInput: boolean;
  startedAt: number;
  child: ChildProcess;
  stopping: boolean;
  gone: boolean;
  remoteStop?: Promise<void>;
}

function waitForChildExit(child: ChildProcess, timeoutMs: number): Promise<boolean> {
  if (child.exitCode !== null || child.signalCode !== null) {
    return Promise.resolve(true);
  }
  return new Promise((resolve) => {
    let settled = false;
    const onExit = (): void => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      child.off('exit', onExit);
      child.off('close', onExit);
      resolve(true);
    };
    const timer = setTimeout(() => {
      if (settled) return;
      settled = true;
      child.off('exit', onExit);
      child.off('close', onExit);
      resolve(false);
    }, timeoutMs);
    child.once('exit', onExit);
    child.once('close', onExit);
  });
}

async function killChildProcess(child: ChildProcess, graceMs = NATIVE_STREAM_VIEWER_STOP_GRACE_MS): Promise<void> {
  if (child.exitCode !== null || child.signalCode !== null) {
    return;
  }
  const exited = waitForChildExit(child, graceMs);
  try {
    child.kill();
  } catch {
    // The process may have exited between the check and kill().
  }
  if (await exited) {
    return;
  }
  if (child.pid && process.platform === 'win32') {
    try {
      spawn('taskkill.exe', ['/pid', String(child.pid), '/T', '/F'], {
        windowsHide: true,
        stdio: 'ignore',
      }).on('error', () => {
        // Best effort only.
      });
    } catch {
      // Fall through to child.kill().
    }
  }
  try {
    child.kill('SIGKILL');
  } catch {
    // Already exited.
  }
  await waitForChildExit(child, 1_000);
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
  if (url.username || url.password || url.hash) {
    throw new HttpError(400, 'serverUrl 不能包含账号、密码或片段');
  }
  if (url.pathname === '/') url.pathname = '/ws';
  return url.toString();
}

function setCors(res: ServerResponse): void {
  res.setHeader('Access-Control-Allow-Origin', '*');
  res.setHeader('Access-Control-Allow-Methods', 'GET,POST,DELETE,OPTIONS');
  res.setHeader('Access-Control-Allow-Headers', 'Content-Type,Authorization,X-Requested-With,X-NexDesk-Pin');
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

function isLocalBrowserRequest(req: IncomingMessage): boolean {
  const address = req.socket.remoteAddress?.replace(/^::ffff:/, '');
  const loopbackUrl = /^https?:\/\/(?:localhost|127\.0\.0\.1|\[::1\])(?::\d+)?$/i;
  return (address === '127.0.0.1' || address === '::1') &&
    loopbackUrl.test('http://' + req.headers.host) &&
    (!req.headers.origin || loopbackUrl.test(req.headers.origin));
}

function proxyLoopback(
  req: IncomingMessage,
  res: ServerResponse,
  port: number,
  target: string,
): Promise<boolean> {
  if (!Number.isInteger(port) || port < 1 || port > 65_535) return Promise.resolve(false);
  return new Promise((resolve, reject) => {
    let connected = false;
    const headers = {
      'content-type': req.headers['content-type'],
      'content-length': req.headers['content-length'],
      accept: req.headers.accept,
    };
    const upstream = http.request({
      hostname: '127.0.0.1',
      port,
      path: target,
      method: req.method,
      agent: false,
      headers: Object.fromEntries(Object.entries(headers).filter(([, value]) => value !== undefined)),
    }, (reply) => {
      setCors(res);
      res.statusCode = reply.statusCode ?? 502;
      res.setHeader('Cache-Control', 'no-store');
      for (const name of ['content-type', 'content-length', 'content-encoding']) {
        const value = reply.headers[name];
        if (value !== undefined) res.setHeader(name, value);
      }
      reply.on('error', (error) => res.destroy(error));
      reply.pipe(res);
      resolve(true);
    });
    const connectionTimeout = setTimeout(() => upstream.destroy(new Error('本机服务连接超时')), 1500);
    upstream.on('socket', (socket) => {
      socket.once('connect', () => {
        connected = true;
        clearTimeout(connectionTimeout);
      });
    });
    upstream.setTimeout(120_000, () => upstream.destroy(new Error('本机服务响应超时')));
    upstream.on('error', () => {
      clearTimeout(connectionTimeout);
      req.unpipe(upstream);
      req.resume();
      if (!connected) resolve(false);
      else if (res.headersSent) res.destroy();
      else reject(new HttpError(502, '本机服务未完成请求', 'LOCAL_SERVICE_FAILED'));
    });
    res.on('close', () => upstream.destroy());
    req.pipe(upstream);
  });
}

async function readJsonBody(req: IncomingMessage, limit = MAX_BODY_BYTES): Promise<Record<string, unknown>> {
  const chunks: Buffer[] = [];
  let total = 0;
  for await (const chunk of req) {
    const buffer = Buffer.isBuffer(chunk) ? chunk : Buffer.from(chunk);
    total += buffer.length;
    if (total > limit) {
      throw new HttpError(413, `请求体超过 ${limit} 字节限制`);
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
  const mobileAccess = options.mobileAccess === true;
  const host = options.host?.trim() || (mobileAccess ? '0.0.0.0' : '127.0.0.1');
  const accessPin = options.accessPin?.trim();
  const frontendDist = path.resolve(options.frontendDist ?? path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../../desktop-ui/dist'));
  const requestedPort = options.port ?? DEFAULT_GATEWAY_PORT;
  const reconnectDelayMs = options.reconnectDelayMs ?? 5_000;
  const maxAuditEvents = options.maxAuditEvents ?? DEFAULT_AUDIT_LIMIT;
  const defaultActor = options.defaultActor ?? 'human:desktop';
  const logger = options.logger ?? ((message: string) => console.error(`[nexdesk-gateway] ${message}`));

  const audits: AuditEvent[] = [];
  const activeSessions = new Map<string, ActiveSession>();
  const connectingByDevice = new Map<string, Promise<ActiveSession>>();
  const nativeStreams = new Map<string, ActiveNativeStream>();
  const resolveNativeViewer = options.nativeStream?.resolveViewerExecutable ?? (() => resolveNativeViewerExecutable());
  const spawnNativeViewer = options.nativeStream?.spawnViewer ??
    ((executable: string, args: string[], spawnOptions: { env: NodeJS.ProcessEnv; windowsHide: boolean; stdio: 'ignore' }) =>
      spawn(executable, args, spawnOptions));
  const collectLocalIpv4 = options.nativeStream?.localIpv4 ?? (() => collectLocalIpv4Interfaces());
  const sseClients = new Set<SseClient>();
  let closed = false;
  let eventSequence = 0;
  let reconnectTimer: NodeJS.Timeout | null = null;
  let configQueue: Promise<unknown> = Promise.resolve();

  const changeConfig = <T>(change: () => Promise<T>): Promise<T> => {
    const pending = configQueue.then(change);
    configQueue = pending.catch(() => undefined);
    return pending;
  };

  const broadcast = (payload: { type: string } & Record<string, unknown>): void => {
    eventSequence += 1;
    // 使用默认 message 事件（不写 event: 字段），桌面 UI 的 EventSource.onmessage 才能收到；
    // payload.type 区分 audit / session.opened / session.closed / status。
    const frame = `id: ${eventSequence}\ndata: ${JSON.stringify(payload)}\n\n`;
    for (const sse of sseClients) {
      if (payload.type === 'trust.granted' && !sse.local) continue;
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

  let client: NexDeskClient;

  const gatewayId = randomUUID();
  let measuring = false;
  const buildStatus = (): GatewayStatus => ({
    gatewayId,
    controllerId: config.controllerId,
    connectedToSignaling: client.connected,
    serverUrl: config.serverUrl,
    hasOwnerAccess: client.hasOwnerAccess,
    account: client.connected ? client.account : config.account ?? null,
    activeSessions: [...activeSessions.values()].map(buildSessionView),
  });

  const broadcastStatus = (): void => {
    broadcast({ type: 'status', ...buildStatus() });
  };

  // ── Native low-latency viewer orchestration ──────────────────────────────
  // The one-time session key is only ever forwarded through the viewer child's
  // environment (NEXDESK_NATIVE_STREAM_KEY); it is never stored in entries,
  // logged, broadcast or returned by any HTTP endpoint.
  //
  // Every operation touching a session's native viewer / remote host (launch, stop,
  // viewer exit, sessionClosed, replaceClient, close) runs through a per-session
  // serial queue. User-level operations and invalidation events bump the session
  // epoch; a launch that observes a newer epoch (or a closed session) aborts before
  // spawning any viewer and releases its remote host with the exact streamId.
  interface NativeStreamSessionState {
    tail: Promise<unknown>;
    epoch: number;
    closed: boolean;
  }
  interface NativeStreamOp {
    sessionId: string;
    epoch: number;
    state: NativeStreamSessionState;
  }
  const nativeSessions = new Map<string, NativeStreamSessionState>();
  const nativeSessionState = (sessionId: string): NativeStreamSessionState => {
    let state = nativeSessions.get(sessionId);
    if (!state) {
      state = { tail: Promise.resolve(), epoch: 0, closed: false };
      nativeSessions.set(sessionId, state);
    }
    return state;
  };
  const enqueueNativeOp = <T>(
    sessionId: string,
    operation: (op: NativeStreamOp) => Promise<T>,
    options: { supersede?: boolean } = {},
  ): Promise<T> => {
    const state = nativeSessionState(sessionId);
    const epoch = options.supersede === false ? state.epoch : ++state.epoch;
    const op: NativeStreamOp = { sessionId, epoch, state };
    const run = state.tail.catch(() => undefined).then(() => operation(op));
    state.tail = run.catch(() => undefined);
    return run;
  };
  const isNativeOpCurrent = (op: NativeStreamOp): boolean =>
    !closed && !op.state.closed && op.state.epoch === op.epoch;

  const stopRemoteNativeStream = async (sessionId: string, streamId?: string): Promise<void> => {
    try {
      const session = activeSessions.get(sessionId) ?? client.getSession(sessionId);
      if (!session) {
        return;
      }
      await client.rpc(
        sessionId,
        'nativeStream.stop',
        streamId ? { streamId } : {},
        defaultActor,
        8_000,
      );
    } catch (error) {
      logger(`停止远端原生串流失败（${sessionId}）: ${(error as Error).message}`);
    }
  };

  const stopRemoteNativeOnce = (entry: ActiveNativeStream): Promise<void> => {
    entry.remoteStop ??= stopRemoteNativeStream(entry.sessionId, entry.streamId);
    return entry.remoteStop;
  };

  const broadcastNativeStreamClosed = (entry: ActiveNativeStream): void => {
    broadcast({
      type: 'nativeStream.closed',
      sessionId: entry.sessionId,
      streamId: entry.streamId,
    });
  };

  /** Queue slot held: close this session's current local viewer and release its remote host. */
  const stopCurrentNativeEntry = async (sessionId: string): Promise<boolean> => {
    const entry = nativeStreams.get(sessionId);
    if (!entry) {
      return false;
    }
    nativeStreams.delete(sessionId);
    entry.gone = true;
    entry.stopping = true;
    try {
      await killChildProcess(entry.child);
    } catch {
      // Local viewer teardown is best effort; the remote host must still stop.
    }
    await stopRemoteNativeOnce(entry);
    broadcastNativeStreamClosed(entry);
    return true;
  };

  /**
   * Close this session's local viewer and release its remote host; safe to call repeatedly.
   * Ownerless cleanup (remote `nativeStream.stop` without a streamId) only ever runs inside the
   * per-session queue, so it can never race a concurrent launch and kill its brand-new host.
   */
  const stopNativeStream = (sessionId: string): Promise<boolean> =>
    enqueueNativeOp(sessionId, async (op) => {
      const stopped = await stopCurrentNativeEntry(op.sessionId);
      if (!stopped) {
        await stopRemoteNativeStream(op.sessionId);
      }
      return stopped;
    });

  /**
   * Immediately invalidate every queued/in-flight launch (closed session / account switch / gateway
   * shutdown), then wait for each per-session queue to tear down its viewer and remote host.
   */
  const closeAllNativeStreams = async (sessionIds: Iterable<string>): Promise<void> => {
    const ids = [...new Set<string>(sessionIds)];
    for (const sessionId of ids) {
      const state = nativeSessionState(sessionId);
      state.closed = true;
      state.epoch += 1;
    }
    await Promise.all(ids.map((sessionId) => stopNativeStream(sessionId).catch(() => undefined)));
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
    instance.on('trust.granted', (trustGrant) => {
      upsertSavedHost({
        deviceId: trustGrant.deviceId,
        name: trustGrant.deviceName,
        hostname: trustGrant.hostname,
        trustId: trustGrant.trustId,
        trustToken: trustGrant.trustToken,
        scopes: trustGrant.scopes,
        pinnedAt: trustGrant.grantedAt,
        serverUrl: instance.serverUrl,
      });
      const {trustToken: _private, ...publicGrant} = trustGrant;
      broadcast({ type: 'trust.granted', trustGrant: publicGrant });
      broadcastStatus();
    });
    instance.on('sessionOpened', (session) => {
      activeSessions.set(session.sessionId, session);
      broadcast({ type: 'session.opened', session: buildSessionView(session) });
      broadcastStatus();
    });
    instance.on('sessionClosed', (info) => {
      activeSessions.delete(info.sessionId);
      // Invalidate queued/in-flight launches synchronously, then serialize local viewer teardown.
      const state = nativeSessionState(info.sessionId);
      state.closed = true;
      state.epoch += 1;
      void enqueueNativeOp(info.sessionId, async () => {
        // The session is gone; the agent already stopped its host, so only the local viewer remains.
        const entry = nativeStreams.get(info.sessionId);
        if (!entry) return;
        nativeStreams.delete(info.sessionId);
        entry.gone = true;
        entry.stopping = true;
        try {
          await killChildProcess(entry.child);
        } catch {
          // Best-effort local teardown.
        }
        broadcastNativeStreamClosed(entry);
      }, { supersede: false }).catch(() => undefined);
      broadcast({ type: 'session.closed', sessionId: info.sessionId, reason: info.reason });
      broadcastStatus();
    });
    instance.on('transportChanged', (info) => {
      const session = activeSessions.get(info.sessionId);
      if (session) broadcast({ type: 'transport', sessionId: info.sessionId, transport: info.transport, ...(info.directEndpoint ? { directEndpoint: info.directEndpoint } : {}), ...(info.directRttMs !== undefined ? { directRttMs: info.directRttMs } : {}) });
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
      controllerId: config.controllerId,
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
    await closeAllNativeStreams([...nativeStreams.keys(), ...nativeSessions.keys()]);
    activeSessions.clear();
    connectingByDevice.clear();
    audits.length = 0;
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

  const requestAccount = async (
    action: 'status' | 'register' | 'login' | 'logout' | 'security' | 'devices/revoke' | 'recovery-code' | 'reset',
    body?: Record<string, unknown>,
    token?: string,
  ): Promise<{ status: number; data: Record<string, unknown> }> => {
    try {
      const url = new URL(config.serverUrl);
      if (url.username || url.password) throw new Error('Signaling URL contains credentials');
      url.protocol = url.protocol === 'wss:' ? 'https:' : 'http:';
      url.pathname = url.pathname.replace(/\/+$/, '').replace(/\/ws$/, '') + '/api/accounts/' + action;
      url.search = '';
      url.hash = '';
      const response = await fetch(url, {
        method: action === 'status' || action === 'security' ? 'GET' : 'POST',
        headers: {
          ...(body ? { 'content-type': 'application/json' } : {}),
          ...(token ? { authorization: 'Bearer ' + token } : {}),
        },
        ...(body ? { body: JSON.stringify(body) } : {}),
        redirect: 'error',
        signal: AbortSignal.timeout(10_000),
      });
      return { status: response.status, data: asRecord(await response.json()) };
    } catch {
      throw new HttpError(502, '无法访问账号中心', 'ACCOUNT_SERVICE_UNAVAILABLE');
    }
  };

  const reconfigureAgent = async (ownerToken: string | null, reportUnavailable = false): Promise<string | undefined> => {
    const port = Number(process.env.NEXDESK_AGENT_API_PORT || 18794);
    try {
      const response = await fetch('http://127.0.0.1:' + port + '/api/agent/reconfigure', {
        method: 'POST',
        headers: { 'content-type': 'application/json' },
        body: JSON.stringify({ mode: ownerToken ? 'owned' : 'assist', ownerToken, serverUrl: config.serverUrl }),
        redirect: 'error',
        signal: AbortSignal.timeout(3000),
      });
      await response.body?.cancel();
      if (!response.ok) return '本机 Agent 未能更新配置（HTTP ' + response.status + '）';
    } catch (error) {
      const code = ((error as Error).cause as NodeJS.ErrnoException | undefined)?.code;
      if (code === 'ECONNREFUSED' && reportUnavailable) return '本机 Agent 未运行，配置已保存';
      if (code !== 'ECONNREFUSED') return '本机 Agent 未能更新配置';
    }
  };

  const savedHosts = () => listSavedHosts(config.serverUrl);

  const connectDevice = async (
    deviceId: string,
    scopes: PermissionScope[] | undefined,
    reuse: boolean,
    connect: () => Promise<ActiveSession>,
  ) => {
    let reused = false;
    const previous = connectingByDevice.get(deviceId);
    const pending = Promise.resolve(previous).catch(() => undefined).then(async () => {
      if (reuse) {
        const existing = [...activeSessions.values()].find((session) => session.device.deviceId === deviceId &&
          scopes?.every((scope) => session.grantedScopes.includes(scope)) !== false);
        if (existing) {
          reused = true;
          return existing;
        }
      }
      await ensureConnected();
      return connect();
    });
    connectingByDevice.set(deviceId, pending);
    try {
      const session = await pending;
      return { ...buildSessionView(session), ...(reused ? { reused: true } : {}) };
    } finally {
      if (connectingByDevice.get(deviceId) === pending) connectingByDevice.delete(deviceId);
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
    const remoteAddress = req.socket.remoteAddress?.replace(/^::ffff:/, '') ?? '';
    const isLoopback = remoteAddress === '127.0.0.1' || remoteAddress === '::1' || remoteAddress === '';
    if (!isLoopback && accessPin) {
      const suppliedPin = req.headers['x-nexdesk-pin'] ?? url.searchParams.get('accessPin');
      if (suppliedPin !== accessPin) throw new HttpError(401, '手机访问 PIN 不正确', 'ACCESS_DENIED');
    }

    const expectedServer = req.headers['x-nexdesk-server'];
    if (expectedServer !== undefined && expectedServer !== config.serverUrl) {
      throw new HttpError(409, 'Gateway 已切换到其他信令服', 'GATEWAY_SERVER_CHANGED');
    }
    const local = isLocalBrowserRequest(req);
    const agentProxy = url.pathname.startsWith('/api/agent/');
    const meshProxy = url.pathname.startsWith('/api/mesh/');
    const remoteDiagnostics = route === 'POST /api/remote/diagnostics' ||
      route === 'POST /api/remote/diagnostics/fix';
    const savedHostPath = url.pathname.startsWith('/api/saved-hosts/');
    const nativeStreamPath = url.pathname.startsWith('/api/native-stream/');
    const privateRoute = route === 'POST /api/latency' || agentProxy || meshProxy || remoteDiagnostics || savedHostPath || nativeStreamPath || route === 'POST /api/config' ||
      url.pathname.startsWith('/api/account/') || url.pathname === '/api/saved-hosts' ||
      url.pathname === '/api/connect/trusted' || url.pathname === '/api/mcp-config';
    if (privateRoute && !local) throw new HttpError(403, '接口仅向本机访问开放', 'LOCAL_ACCESS_REQUIRED');

    if (agentProxy) {
      const port = Number(process.env.NEXDESK_AGENT_API_PORT || 18794);
      if (await proxyLoopback(req, res, port, url.pathname + url.search)) return;
      throw new HttpError(503, '本机 Agent 未运行', 'AGENT_UNAVAILABLE');
    }
    if (meshProxy) {
      const port = Number(process.env.NEXDESK_MESH_API_PORT || 18795);
      if (await proxyLoopback(req, res, port, url.pathname.slice('/api/mesh'.length) + url.search)) return;
      if (route !== 'GET /api/mesh/status' && route !== 'POST /api/mesh/launch') {
        throw new HttpError(503, '本机 Mesh 服务未运行', 'MESH_UNAVAILABLE');
      }
    }
    if (remoteDiagnostics) {
      const port = Number(process.env.NEXDESK_MESH_API_PORT || 18795);
      if (await proxyLoopback(req, res, port, url.pathname.slice('/api'.length) + url.search)) return;
      throw new HttpError(503, '本机远控诊断服务未运行', 'MESH_UNAVAILABLE');
    }

    if (req.method === 'DELETE' && savedHostPath) {
      const deviceId = decodeURIComponent(url.pathname.slice('/api/saved-hosts/'.length));
      const removed = savedHosts().some((entry) => entry.deviceId === deviceId) && removeSavedHost(deviceId, config.serverUrl);
      sendJson(res, 200, { ok: true, removed });
      return;
    }

    switch (route) {
      case 'GET /health': {
        sendJson(res, 200, { ok: true, service: 'nexdesk-local-gateway' });
        return;
      }

      case 'GET /api/status': {
        sendJson(res, 200, buildStatus());
        return;
      }

      case 'POST /api/latency': {
        const body = await readJsonBody(req, 2048);
        if (body.gatewayId !== gatewayId) throw new HttpError(409, '网关已更换，请刷新。');
        const id = body.sessionId === undefined ? undefined : requiredString(body.sessionId, 'sessionId');
        if (id && !activeSessions.has(id)) throw new HttpError(409, '所选会话已结束。');
        if (!client.connected) throw new HttpError(503, '信令连接尚未就绪。');
        if (measuring) throw new HttpError(409, '正在测量，请稍后重试。');
        const current = client;
        const abort = new AbortController();
        const cancel = () => abort.abort();
        res.once('close', cancel);
        measuring = true;
        try {
          const result = await current.measureSessionLatency(id, abort.signal);
          if (current !== client || (id && !activeSessions.has(id))) throw new HttpError(409, '会话已更换。');
          if (!abort.signal.aborted) sendJson(res, 200, result);
        } catch {
          if (!abort.signal.aborted) throw new HttpError(409, '测量中连接发生变化，请刷新后再试。');
        } finally {
          res.off('close', cancel);
          measuring = false;
        }
        return;
      }

      case 'GET /api/account/status': {
        const { status, data } = await requestAccount('status');
        sendJson(res, status, data);
        return;
      }

      case 'GET /api/account/security':
      case 'POST /api/account/devices/revoke':
      case 'POST /api/account/recovery-code':
      case 'POST /api/account/reset': {
        const originalConfig = config;
        const input = req.method === 'POST' ? await readJsonBody(req, 8192) : {};
        if (originalConfig !== config) throw new HttpError(409, '账号配置已变更，请刷新');
        const action = route === 'GET /api/account/security' ? 'security'
          : route.endsWith('/recovery-code') ? 'recovery-code' : route.endsWith('/reset') ? 'reset' : 'devices/revoke';
        const expectedAccount = url.searchParams.get('accountId');
        if (action !== 'reset' && !/^nxa_[0-9a-f]{64}$/.test(config.ownerToken)) {
          throw new HttpError(401, '请先登录账号');
        }
        if (expectedAccount && expectedAccount !== buildStatus().account?.userId) {
          throw new HttpError(409, '登录账号已切换，请刷新');
        }
        const body = action === 'security' ? undefined
          : action === 'recovery-code' ? { password: input.password }
          : action === 'devices/revoke' ? { deviceId: input.deviceId }
          : { username: input.username, newPassword: input.newPassword, recoveryCode: input.recoveryCode };
        const { status, data } = await requestAccount(action, body, action === 'reset' ? undefined : config.ownerToken);
        if (originalConfig !== config) throw new HttpError(409, '账号配置已变更，请刷新');
        if (status >= 400 || data.ok !== true) {
          sendJson(res, status >= 400 ? status : 502, { ok: false, error: optionalString(data.error) ?? '账号操作失败' });
          return;
        }
        if (action === 'security') {
          if (!Array.isArray(data.devices) || !Array.isArray(data.alerts)) throw new HttpError(502, '账号中心返回的数据无效');
          sendJson(res, status, {
            ok: true, recoveryEnabled: data.recoveryEnabled === true,
            devices: data.devices.map((value) => {
              const { id, label, createdAt, current } = asRecord(value);
              return { id, label, createdAt, current };
            }),
            alerts: data.alerts.map((value) => {
              const { kind, at, label } = asRecord(value);
              return { kind, at, label };
            }),
          });
        } else if (action === 'recovery-code') {
          if (typeof data.recoveryCode !== 'string' || !/^nxr_[0-9a-f]{48}$/.test(data.recoveryCode)) {
            throw new HttpError(502, '账号中心返回的数据无效');
          }
          sendJson(res, status, { ok: true, recoveryCode: data.recoveryCode });
        } else sendJson(res, status, { ok: true });
        return;
      }

      case 'POST /api/account/register':
      case 'POST /api/account/login': {
        const body = await readJsonBody(req, 8192);
        await changeConfig(async () => {
          const action = route.endsWith('/register') ? 'register' : 'login';
          const { status, data } = await requestAccount(action, {
            username: body.username,
            password: body.password,
            ...(action === 'register' ? { displayName: body.displayName } : {}),
            label: optionalString(body.label) ?? config.controllerLabel,
          });
          if (status >= 400) {
            sendJson(res, status, { ok: false, error: optionalString(data.error) ?? '账号操作失败' });
            return;
          }
          const account = parseAccountInfo(data.account);
          const ownerToken = optionalString(data.token);
          if (data.ok !== true || !account || !ownerToken || !/^nxa_[0-9a-f]{64}$/.test(ownerToken)) {
            throw new HttpError(502, '账号中心返回的数据无效', 'INVALID_ACCOUNT_RESPONSE');
          }
          saveConfig({ serverUrl: config.serverUrl, ownerToken, account });
          config = loadConfig({ serverUrl: config.serverUrl, ownerToken });
          const [connectionError, agentError] = await Promise.all([replaceClient(), reconfigureAgent(ownerToken)]);
          sendJson(res, status, { ok: true, ...buildStatus(), account, connectionError, agentError });
        });
        return;
      }

      case 'POST /api/account/logout': {
        await changeConfig(async () => {
          if (config.ownerToken.startsWith('nxa_')) {
            const { status, data } = await requestAccount('logout', undefined, config.ownerToken);
            if (data.ok !== true && status !== 401) {
              sendJson(res, status, { ok: false, error: optionalString(data.error) ?? '退出账号失败' });
              return;
            }
          }
          saveConfig({ serverUrl: config.serverUrl, ownerToken: null, account: null });
          config = loadConfig({ serverUrl: config.serverUrl, ownerToken: '' });
          const [connectionError, agentError] = await Promise.all([replaceClient(), reconfigureAgent(null)]);
          sendJson(res, 200, { ok: true, ...buildStatus(), connectionError, agentError });
        });
        return;
      }

      case 'GET /api/native-stream/status': {
        const viewerPath = resolveNativeViewer();
        sendJson(res, 200, {
          available: Boolean(viewerPath),
          ...(viewerPath ? { viewerPath } : {}),
          activeSessions: [...nativeStreams.values()].map((entry) => ({
            sessionId: entry.sessionId,
            streamId: entry.streamId,
            host: entry.host,
            port: entry.port,
            codec: entry.codec,
            encryption: entry.encryption,
            startedAt: entry.startedAt,
          })),
        });
        return;
      }

      case 'POST /api/native-stream/launch': {
        await ensureConnected();
        const body = await readJsonBody(req, 16_384);
        const sessionId = requiredString(body.sessionId, 'sessionId');
        const session = activeSessions.get(sessionId) ?? client.getSession(sessionId);
        if (!session) {
          throw new HttpError(404, '会话不存在或已结束', 'SESSION_NOT_FOUND');
        }
        if (!session.grantedScopes.includes('view_screen')) {
          throw new HttpError(403, '当前会话未被授予 view_screen 权限，无法查看远端屏幕', 'VIEW_SCOPE_REQUIRED');
        }
        const displayIndex = optionalNumber(body.displayIndex, 'displayIndex', { min: 0, max: 63, integer: true });
        const fps = optionalNumber(body.fps, 'fps', { min: 1, max: 144, integer: true });
        const bitrateKbps = optionalNumber(body.bitrateKbps, 'bitrateKbps', {
          min: 500,
          max: 100_000,
          integer: true,
        });
        if (body.codec !== undefined && body.codec !== 'h264' && body.codec !== 'hevc') {
          throw new HttpError(400, "字段 codec 必须是 'h264' 或 'hevc'");
        }
        if (body.audio !== undefined && body.audio !== 'off' && body.audio !== 'pcm16' && body.audio !== 'adpcm') {
          throw new HttpError(400, "字段 audio 必须是 'off'、'pcm16' 或 'adpcm'");
        }
        const fullscreen = optionalBoolean(body.fullscreen, 'fullscreen') === true;
        const targetFps = fps ?? 60;
        const targetBitrateKbps = bitrateKbps ?? 12_000;
        const viewerPath = resolveNativeViewer();
        if (!viewerPath) {
          throw new HttpError(
            503,
            '未在本机找到 NexDesk.Stream.Viewer.exe，请构建原生串流组件或设置 NEXDESK_STREAM_VIEWER_PATH',
            'NATIVE_VIEWER_UNAVAILABLE',
          );
        }

        const result = await enqueueNativeOp(sessionId, async (op) => {
          const superseded = (): HttpError => new HttpError(
            409,
            '原生串流启动已被更新的请求或会话关闭取代',
            'NATIVE_STREAM_SUPERSEDED',
          );
          if (!isNativeOpCurrent(op)) {
            throw superseded();
          }
          // Any new launch first cleanly terminates the previous viewer and remote host.
          await stopCurrentNativeEntry(sessionId);
          if (!isNativeOpCurrent(op)) {
            throw superseded();
          }

          const startParams: NativeStreamStartParams = {
            fps: targetFps,
            bitrateKbps: targetBitrateKbps,
            codec: body.codec === 'h264' ? 'h264' : 'hevc',
            audio: body.audio === 'off' || body.audio === 'pcm16' || body.audio === 'adpcm' ? body.audio : 'pcm16',
            encryption: 'gcm',
            ...(displayIndex !== undefined ? { displayIndex } : {}),
          };
          const ticket: NativeStreamStartResult = await client.rpc(
            sessionId,
            'nativeStream.start',
            startParams,
            defaultActor,
            20_000,
          );
          const ticketValid = Boolean(ticket) && ticket.ok === true &&
            typeof ticket.streamId === 'string' && ticket.streamId.length > 0 && ticket.streamId.length <= 128 &&
            Number.isInteger(ticket.udpPort) && ticket.udpPort >= 1 && ticket.udpPort <= 65_535 &&
            Number.isInteger(ticket.udpSessionId) && ticket.udpSessionId >= 1 && ticket.udpSessionId <= 0xffff_ffff &&
            typeof ticket.sessionKeyHex === 'string' && /^[0-9a-f]{64}$/i.test(ticket.sessionKeyHex) &&
            (ticket.codec === 'h264' || ticket.codec === 'hevc') &&
            (ticket.encryption === 'gcm' || ticket.encryption === 'hmac') &&
            (ticket.audio === 'off' || ticket.audio === 'pcm16' || ticket.audio === 'adpcm') &&
            typeof ticket.allowInput === 'boolean';
          if (!ticketValid) {
            await stopRemoteNativeStream(
              sessionId,
              ticket && typeof ticket.streamId === 'string' ? ticket.streamId : undefined,
            );
            throw new HttpError(502, '被控端返回的原生串流票据无效', 'NATIVE_STREAM_TICKET_INVALID');
          }

          // A newer operation (launch/stop/sessionClosed/replaceClient/close) arrived while the
          // ticket was being negotiated: abort before spawning a viewer and release the remote
          // host with the exact streamId from that ticket.
          if (!isNativeOpCurrent(op)) {
            await stopRemoteNativeStream(sessionId, ticket.streamId);
            throw superseded();
          }

          const target = selectNativeStreamTarget({
            directEndpoint: session.directEndpoint,
            endpoints: ticket.endpoints,
            localIpv4: collectLocalIpv4(),
          });
          if (!target) {
            await stopRemoteNativeStream(sessionId, ticket.streamId);
            throw new HttpError(
              409,
              '当前仅走中继，原生直连需要局域网 / IPv6 / EasyTier 等直连地址。请确认双端处于同一局域网，或已开启 EasyTier / Tailscale 后重试。',
              'NATIVE_DIRECT_UNAVAILABLE',
            );
          }

          const args = [
            '--host', target.host,
            '--port', String(ticket.udpPort),
            '--session-id', String(ticket.udpSessionId),
            '--session-key-env', NATIVE_STREAM_KEY_ENV,
            '--encryption', ticket.encryption,
            '--codec', ticket.codec,
            '--fps', String(targetFps),
            '--bitrate-kbps', String(targetBitrateKbps),
            '--audio', ticket.audio === 'off' ? 'off' : 'on',
            '--allow-input', ticket.allowInput ? 'true' : 'false',
            '--title', `NexDesk 原生直连 · ${session.device.name}`,
            ...(fullscreen ? ['--fullscreen'] : []),
          ];
          let child: ChildProcess;
          try {
            child = spawnNativeViewer(viewerPath, args, {
              env: { ...process.env, [NATIVE_STREAM_KEY_ENV]: ticket.sessionKeyHex },
              windowsHide: false,
              stdio: 'ignore',
            });
          } catch (error) {
            await stopRemoteNativeStream(sessionId, ticket.streamId);
            throw new HttpError(
              502,
              `启动原生串流窗口失败：${(error as Error).message}`,
              'NATIVE_VIEWER_LAUNCH_FAILED',
            );
          }

          const entry: ActiveNativeStream = {
            sessionId,
            streamId: ticket.streamId,
            host: target.host,
            port: ticket.udpPort,
            codec: ticket.codec,
            encryption: ticket.encryption,
            audio: ticket.audio,
            allowInput: ticket.allowInput,
            startedAt: Date.now(),
            child,
            stopping: false,
            gone: false,
          };
          nativeStreams.set(sessionId, entry);

          let viewerExitQueued = false;
          const handleViewerGone = (): void => {
            if (viewerExitQueued || entry.gone || entry.stopping) {
              return;
            }
            viewerExitQueued = true;
            // Closing the native window always releases the remote host resources; serialize
            // through the session queue so it never races a queued launch or stop.
            void enqueueNativeOp(sessionId, async () => {
              if (nativeStreams.get(sessionId) === entry) {
                nativeStreams.delete(sessionId);
              }
              if (entry.gone) {
                return;
              }
              entry.gone = true;
              if (entry.stopping) {
                return;
              }
              entry.stopping = true;
              await stopRemoteNativeOnce(entry);
              broadcastNativeStreamClosed(entry);
            }, { supersede: false }).catch(() => undefined);
          };
          child.once('exit', handleViewerGone);
          child.once('close', handleViewerGone);

          const spawnError = await new Promise<Error | undefined>((resolve) => {
            let settled = false;
            const timer = setTimeout(() => {
              if (settled) return;
              settled = true;
              resolve(new Error('等待原生串流窗口启动超时'));
            }, 5_000);
            timer.unref?.();
            child.once('spawn', () => {
              if (settled) return;
              settled = true;
              clearTimeout(timer);
              resolve(undefined);
            });
            child.once('error', (error: Error) => {
              if (settled) return;
              settled = true;
              clearTimeout(timer);
              resolve(error);
            });
          });
          if (spawnError) {
            if (nativeStreams.get(sessionId) === entry) {
              nativeStreams.delete(sessionId);
            }
            entry.gone = true;
            entry.stopping = true;
            try {
              child.kill();
            } catch {
              // The failed spawn never created a process.
            }
            await stopRemoteNativeOnce(entry);
            throw new HttpError(
              502,
              `启动原生串流窗口失败：${spawnError.message}`,
              'NATIVE_VIEWER_LAUNCH_FAILED',
            );
          }
          if (child.exitCode !== null || child.signalCode !== null) {
            handleViewerGone();
          }

          // Deliberately omit sessionKeyHex: the key only ever lives in the viewer process environment.
          return {
            ok: true,
            streamId: ticket.streamId,
            host: target.host,
            port: ticket.udpPort,
            codec: ticket.codec,
            encryption: ticket.encryption,
            audio: ticket.audio,
            allowInput: ticket.allowInput,
          };
        });
        sendJson(res, 200, result);
        return;
      }

      case 'POST /api/native-stream/stop': {
        const body = await readJsonBody(req, 4_096);
        const sessionId = requiredString(body.sessionId, 'sessionId');
        await stopNativeStream(sessionId);
        sendJson(res, 200, { ok: true });
        return;
      }

      case 'GET /api/mesh/status': {
        sendJson(res, 200, await getMeshStatus());
        return;
      }

      case 'POST /api/mesh/launch': {
        const result = await launchMeshUi();
        const status = result.ok ? 200 : result.executablePath ? 500 : 404;
        sendJson(res, status, result);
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

      case 'GET /api/mobile/connect-info': {
        const interfaces = os.networkInterfaces();
        const addresses = Object.values(interfaces).flatMap((items) => items ?? []).filter((item) => !item.internal);
        const ipv6Hosts = addresses.filter((item) => item.family === 'IPv6' && !item.address.toLowerCase().startsWith('fe80:') && !item.address.toLowerCase().startsWith('fc') && !item.address.toLowerCase().startsWith('fd')).map((item) => item.address);
        const lanHosts = addresses.filter((item) => item.family === 'IPv4').map((item) => item.address);
        const gatewayHosts = new Set<string>();
        for (const address of lanHosts) gatewayHosts.add(address);
        for (const address of ipv6Hosts) gatewayHosts.add(`[${address}]`);
        if (host !== '0.0.0.0' && host !== '::') gatewayHosts.add(host.includes(':') && !host.startsWith('[') ? `[${host}]` : host);
        const gatewayUrls = [...gatewayHosts].map((address) => `http://${address}:${port}`);
        let devices: Array<{deviceId: string; name: string; online: boolean; ipv6?: string; apolloPort?: number}> = [];
        if (client.connected) {
          try { devices = (await client.listDevices()).map((device) => ({ deviceId: device.deviceId, name: device.name, online: device.online, ...(device.endpoints.find((endpoint) => endpoint.kind === 'ipv6')?.host ? { ipv6: device.endpoints.find((endpoint) => endpoint.kind === 'ipv6')?.host } : {}), ...(device.stream.apolloPort ? { apolloPort: device.stream.apolloPort } : {}) })); } catch { /* status snapshot remains useful when discovery is offline */ }
        }
        sendJson(res, 200, {
          serverUrl: config.serverUrl,
          gatewayUrls,
          ipv6Hosts,
          lanHosts,
          artemisHint: '使用 Artemis/Moonlight 串流；先在 NexDesk 控制台为在线设备运行串流体检或引导。',
          devices,
          ...(local && url.searchParams.get('includeToken') === '1' && !config.ownerToken.startsWith('nxa_')
            ? { ownerToken: config.ownerToken } : {}),
        });
        return;
      }

      case 'POST /api/config': {
        const body = await readJsonBody(req);
        const nextServerUrl = parseServerUrl(body.serverUrl);
        const patch: Parameters<typeof saveConfig>[0] = {};
        if (nextServerUrl !== undefined) {
          patch.serverUrl = nextServerUrl;
        }
        if (typeof body.ownerToken === 'string' || body.ownerToken === null) {
          patch.ownerToken = optionalString(body.ownerToken) ?? null;
        }
        if (typeof body.controllerLabel === 'string') {
          patch.controllerLabel = body.controllerLabel.trim();
        }
        if (Object.keys(patch).length === 0) {
          throw new HttpError(400, '没有可更新的配置字段（serverUrl / ownerToken / controllerLabel）');
        }
        await changeConfig(async () => {
          const nextUrl = nextServerUrl ?? config.serverUrl;
          const serverChanged = nextUrl !== config.serverUrl;
          if (serverChanged && patch.ownerToken === undefined) {
            patch.ownerToken = null;
          }
          const nextOwnerToken = patch.ownerToken === undefined ? config.ownerToken : patch.ownerToken ?? '';
          const agentBindingChanged = serverChanged || nextOwnerToken !== config.ownerToken;
          saveConfig(patch);
          config = loadConfig({ serverUrl: nextUrl, ownerToken: nextOwnerToken });
          const [connectionError, agentError] = await Promise.all([
            replaceClient(),
            agentBindingChanged ? reconfigureAgent(nextOwnerToken || null, true) : undefined,
          ]);
          sendJson(res, 200, {
            ...buildStatus(),
            ...(connectionError ? { connectionError } : {}),
            ...(agentError ? { agentError } : {}),
          });
        });
        return;
      }

      case 'GET /api/saved-hosts': {
        const hosts = savedHosts();
        const devices = new Map<string, DeviceInfo>();
        if (hosts.length > 0) {
          try {
            await ensureConnected();
            const results = await client.queryTrustedDevices(hosts.map(({ deviceId, trustToken }) => ({ deviceId, trustToken })));
            for (const device of results) devices.set(device.deviceId, device);
          } catch {
            // Local records remain available while signaling is unreachable.
          }
        }
        sendJson(res, 200, { hosts: hosts.map((entry) => {
          const device = devices.get(entry.deviceId);
          const {trustToken: _private, ...publicHost} = entry;
          return { ...publicHost, online: device?.online ?? false, ...(device ? { device } : {}) };
        }) });
        return;
      }

      case 'POST /api/connect/trusted': {
        const body = await readJsonBody(req);
        const deviceId = requiredString(body.deviceId, 'deviceId');
        const host = savedHosts().find((entry) => entry.deviceId === deviceId);
        if (!host) throw new HttpError(404, '此设备没有保存的信任凭据', 'SAVED_HOST_NOT_FOUND');
        const scopes = Array.isArray(body.scopes) && body.scopes.length === 0 ? [] : parseScopes(body.scopes);
        const session = await connectDevice(deviceId, scopes, body.reuse === true,
          () => client.connectTrusted(deviceId, host.trustToken, scopes));
        sendJson(res, 200, session);
        return;
      }

      case 'POST /api/connect/quick': {
        const body = await readJsonBody(req);
        const assistCode = optionalString(body.assistCode);
        const pin = optionalString(body.pin);
        const input = parseQuickConnectInput(assistCode && pin ? assistCode + ' ' + pin : optionalString(body.text) ?? '');
        if (!input) throw new HttpError(400, '请输入 9 位识别码和 6 位验证码', 'INVALID_QUICK_CONNECT');
        const scopes = parseScopes(body.scopes);
        await ensureConnected();
        const session = await client.connectAssist(input.assistCode, input.pin, scopes);
        sendJson(res, 200, buildSessionView(session));
        return;
      }

      case 'POST /api/connect/owned': {
        const body = await readJsonBody(req);
        const deviceId = requiredString(body.deviceId, 'deviceId');
        const scopes = parseScopes(body.scopes);
        const session = await connectDevice(deviceId, scopes, local && body.reuse === true,
          () => client.connectOwned(deviceId, scopes));
        sendJson(res, 200, session);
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
          max: 610_000,
          integer: true,
        });
        const actor = optionalString(body.actor) ?? defaultActor;
        if (rpcMethod.startsWith('input.') && actor === 'human:desktop-ui') {
          const channel = inputChannels.get(sessionId);
          if (channel?.draining) await channel.draining;
          if (inputChannels.has(sessionId)) throw new HttpError(409, '该会话已有输入连接', 'INPUT_BUSY');
        }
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

      case 'POST /api/stream/status':
      case 'POST /api/stream/bootstrap':
      case 'POST /api/stream/privacy':
      case 'POST /api/wol': {
        await ensureConnected();
        const body = await readJsonBody(req);
        const sessionId = requiredString(body.sessionId, 'sessionId');
        if (route === 'POST /api/stream/status') {
          const result = await client.rpc(sessionId, 'stream.status', {}, defaultActor);
          sendJson(res, 200, result);
          return;
        }
        if (route === 'POST /api/stream/bootstrap') {
          const result = await client.rpc(sessionId, 'stream.bootstrap', {
            dryRun: optionalBoolean(body.dryRun, 'dryRun'),
            configureFirewall: optionalBoolean(body.configureFirewall, 'configureFirewall'),
          }, defaultActor, 120_000);
          sendJson(res, 200, result);
          return;
        }
        if (route === 'POST /api/stream/privacy') {
          const enabled = body.enabled;
          if (typeof enabled !== 'boolean') throw new HttpError(400, '字段 enabled 必须是布尔值');
          const result = await client.rpc(sessionId, 'stream.privacy', { enabled }, defaultActor);
          sendJson(res, 200, result);
          return;
        }
        const mac = requiredString(body.mac, 'mac');
        const result = await client.rpc(sessionId, 'power.wol', {
          mac,
          ...(body.broadcast !== undefined ? { broadcast: requiredString(body.broadcast, 'broadcast') } : {}),
          ...(body.port !== undefined ? { port: optionalNumber(body.port, 'port', { min: 1, max: 65_535, integer: true }) } : {}),
        }, defaultActor);
        sendJson(res, 200, result);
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
                ...(!config.ownerToken.startsWith('nxa_') ? { NEXDESK_OWNER_TOKEN: config.ownerToken } : {}),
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
        const sse: SseClient = { res, local };
        sseClients.add(sse);
        res.write(`data: ${JSON.stringify({ type: 'status', ...buildStatus() })}\n\n`);

        const cleanup = (): void => {
          sseClients.delete(sse);
        };
        res.on('close', cleanup);
        res.on('error', cleanup);
        return;
      }

      default: {
        if (req.method === 'GET' && !url.pathname.startsWith('/api/')) {
          if (!fs.existsSync(frontendDist)) {
            sendJson(res, 404, { error: { code: 'FRONTEND_NOT_BUILT', message: 'desktop-ui/dist 不存在，请先构建前端。' } });
            return;
          }
          const relative = decodeURIComponent(url.pathname).replace(/^\/+/, '');
          const candidate = path.resolve(frontendDist, relative || 'index.html');
          if (candidate !== frontendDist && !candidate.startsWith(`${frontendDist}${path.sep}`)) throw new HttpError(403, '非法静态路径', 'FORBIDDEN');
          let filePath = candidate;
          if (!fs.existsSync(filePath) || !fs.statSync(filePath).isFile()) filePath = path.join(frontendDist, 'index.html');
          if (!fs.existsSync(filePath) || !fs.statSync(filePath).isFile()) {
            sendJson(res, 404, { error: { code: 'FRONTEND_NOT_BUILT', message: 'desktop-ui/dist 不存在，请先构建前端。' } });
            return;
          }
          const extension = path.extname(filePath).toLowerCase();
          const contentTypes: Record<string, string> = { '.html': 'text/html; charset=utf-8', '.js': 'text/javascript; charset=utf-8', '.css': 'text/css; charset=utf-8', '.svg': 'image/svg+xml', '.png': 'image/png', '.jpg': 'image/jpeg', '.jpeg': 'image/jpeg', '.ico': 'image/x-icon', '.json': 'application/json; charset=utf-8', '.woff': 'font/woff', '.woff2': 'font/woff2' };
          res.statusCode = 200;
          res.setHeader('Content-Type', contentTypes[extension] ?? 'application/octet-stream');
          res.setHeader('Cache-Control', extension === '.html' ? 'no-cache' : 'public, max-age=3600');
          fs.createReadStream(filePath).pipe(res);
          return;
        }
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

  const videoServer = new WebSocketServer({ noServer: true, maxPayload: 1024 });
  const inputServer = new WebSocketServer({ noServer: true, maxPayload: 64 * 1024 });
  const inputChannels = new Map<string, InputChannel>();
  const videoSockets = new Map<string, WebSocket>();

  server.on('upgrade', (req, socket, head) => {
    try {
      const url = new URL(req.url ?? '/', 'http://' + req.headers.host);
      const route = /^\/api\/sessions\/([^/]+)\/(video|input|audio)$/.exec(url.pathname);
      if (!route) { socket.end('HTTP/1.1 404 Not Found\r\nConnection: close\r\n\r\n'); return; }
      const origin = req.headers.origin ? new URL(req.headers.origin) : undefined;
      const sameOrigin = !origin || ((origin.protocol === 'http:' || origin.protocol === 'https:') && origin.host === url.host);
      if (!sameOrigin || (!mobileAccess && !isLocalBrowserRequest(req))) {
        socket.end('HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n');
        return;
      }
      if (mobileAccess && accessPin && url.searchParams.get('pin') !== accessPin) {
        socket.end('HTTP/1.1 401 Unauthorized\r\nConnection: close\r\n\r\n');
        return;
      }
      const sessionId = decodeURIComponent(route[1]!);
      if (route[2] === 'audio') {
        const connection = client;
        const session = connection.getSession(sessionId);
        if (!session?.grantedScopes.includes('view_screen') || !connection.connected) {
          socket.end('HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n');
          return;
        }
        // Subscribe only to an existing session-bound lease. Never grant capture on upgrade.
        videoServer.handleUpgrade(req, socket, head, ws => {
          let timer = setTimeout(() => ws.close(1008), 2000);
          const off = connection.on('sessionClosed', info => {
            if (info.sessionId === sessionId) ws.close();
          });
          ws.once('close', () => { clearTimeout(timer); off(); });
          ws.on('error', () => ws.terminate());
          ws.once('message', bytes => {
            clearTimeout(timer);
            const streamId = bytes.toString();
            if (!/^[a-f0-9-]{36}$/i.test(streamId)) return ws.close(1008);
            const pump = async () => {
              if (ws.readyState !== WebSocket.OPEN) return;
              if (connection.getSession(sessionId) !== session || ws.bufferedAmount > 32768) return ws.close();
              try {
                const start = Date.now();
                const result = await connection.rpc(sessionId, 'audio.read', { streamId }, 'human:desktop-ui', 2200);
                if (ws.readyState !== WebSocket.OPEN) return;
                ws.send(JSON.stringify(result));
                if (result.state === 'ended') return ws.close();
                timer = setTimeout(pump, Math.max(0, (result.state === 'pending' ? 100 : 20) - (Date.now() - start)));
              } catch { ws.close(); }
            };
            void pump();
          });
        });
        return;
      }
      if (route[2] === 'input') {
        const session = client.getSession(sessionId);
        if (!acceptsInput(client, session) || inputChannels.has(sessionId)) {
          socket.end('HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n');
          return;
        }
        inputServer.handleUpgrade(req, socket, head, ws => {
          inputChannels.set(sessionId, new InputChannel(ws, client, session, () => inputChannels.delete(sessionId)));
        });
        return;
      }
      const streamId = randomUUID();
      const display = url.searchParams.get('displayIndex');
      const params = {
        streamId, ...(display === null ? {} : { displayIndex: Number(display) }),
        fps: Number(url.searchParams.get('fps') ?? 60),
        bitrateKbps: Number(url.searchParams.get('bitrateKbps') ?? 6000),
        maxWidth: Number(url.searchParams.get('maxWidth') ?? 0),
      };
      videoServer.handleUpgrade(req, socket, head, (ws) => {
        const connection = client;
        ws.on('error', () => ws.terminate());
        videoSockets.get(sessionId)?.close(1000);
        videoSockets.set(sessionId, ws);
        let ready = false;
        let needsKeyframe = true;
        let lastKeyframeRequest = 0;
        const keyframe = (): void => {
          if (!ready || Date.now() - lastKeyframeRequest < 250) return;
          lastKeyframeRequest = Date.now();
          void connection.rpc(sessionId, 'video.keyframe', { streamId }, defaultActor).catch(() => {});
        };
        const offVideo = connection.on('videoFrame', (id, packet) => {
          if (id !== sessionId || !ready || ws.readyState !== WebSocket.OPEN ||
              videoSockets.get(sessionId) !== ws) return;
          const key = (packet[4]! & 1) !== 0;
          if (ws.bufferedAmount >= 2 * 1024 * 1024) { needsKeyframe = true; return; }
          if (needsKeyframe && !key) { keyframe(); return; }
          ws.send(packet);
          needsKeyframe = false;
        });
        const offSession = connection.on('sessionClosed', (info) => {
          if (info.sessionId === sessionId) ws.close(1000, 'Session closed');
        });
        const startup = connection.rpc(sessionId, 'video.start', params, defaultActor);
        ws.on('message', (data, binary) => {
          if (binary) return;
          try { if (JSON.parse(data.toString())?.type === 'keyframe') keyframe(); }
          catch { /* Ignore malformed control messages. */ }
        });
        ws.once('close', () => {
          offVideo();
          offSession();
          if (videoSockets.get(sessionId) === ws) videoSockets.delete(sessionId);
          // Start can finish after an early WebSocket close. The stream ID guards replacements.
          void startup.then(() => connection.rpc(sessionId, 'video.stop', { streamId }, defaultActor)).catch(() => {});
        });
        void startup.then((result) => {
          if (!result.ok) throw new Error('H.264 video is unavailable');
          if (ws.readyState !== WebSocket.OPEN || videoSockets.get(sessionId) !== ws) return;
          const { codec, encoder, width, height, fps } = result;
          ws.send(JSON.stringify({ type: 'video.ready', codec, encoder, width, height, fps }));
          ready = true;
          keyframe();
        }).catch((error: unknown) => {
          if (ws.readyState !== WebSocket.OPEN) return;
          const reason = error instanceof Error ? error.message : String(error);
          ws.send(JSON.stringify({ type: 'video.unavailable', reason }));
          ws.close(1000);
        });
      });
    } catch {
      socket.end('HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n');
    }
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
    for (const ws of videoServer.clients) ws.terminate();
    for (const ws of inputServer.clients) ws.terminate();
    inputServer.close();
    videoServer.close();
    // Invalidate and close every managed native viewer / release its remote host before dropping the client.
    await closeAllNativeStreams([...nativeStreams.keys(), ...nativeSessions.keys()]);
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
