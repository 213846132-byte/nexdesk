import crypto from 'node:crypto';
import fs from 'node:fs';
import type { IncomingMessage } from 'node:http';
import path from 'node:path';
import WebSocket from 'ws';
import {
  ALL_PERMISSION_SCOPES,
  NXV1_HEADER_BYTES,
  NXV1_MAX_PAYLOAD_BYTES,
  readVideoHeader,
  normalizeAssistCode,
  type AgentMode,
  type AccountInfo,
  type AuditEvent,
  type DeviceInfo,
  type FsChunkDownloadResult,
  type FsChunkUploadParams,
  type PermissionScope,
  type RpcMethod,
  type RpcMethodMap,
  type RpcRequestFrame,
  type TrustGrantPayload,
  type WireMessage,
} from '@nexdesk/protocol';
import { loadConfig } from './config.js';

export function parseQuickConnectInput(raw: string): { assistCode: string; pin: string } | null {
  const text = raw.normalize('NFKC').replace(/[‐‑‒–—−]/g, '-');
  const codes = [...text.matchAll(/(?<![\d-])(?:\d{9}|\d{3}[ -]\d{3}[ -]\d{3})(?![\d-])/g)];
  if (codes.length !== 1) return null;

  const code = codes[0]!;
  const remaining = text.slice(0, code.index) + ' ' + text.slice(code.index + code[0].length);
  const pins = [...remaining.matchAll(/(?<!\d)\d{6}(?!\d)/g)];
  return pins.length === 1 ? { assistCode: normalizeAssistCode(code[0]), pin: pins[0]![0] } : null;
}

/** 文件分片大小：256 KiB（与协议建议一致）。 */
export const FILE_CHUNK_SIZE = 256 * 1024;

export interface NexDeskClientOptions {
  /** 信令服 WebSocket 地址，例如 ws://127.0.0.1:18790/ws */
  serverUrl: string;
  /** 自有设备（owned）模式共享令牌。 */
  ownerToken?: string;
  /** 本机主控标签，默认主机名。 */
  controllerLabel?: string;
  /** 覆盖本机配置保存的 controllerId。 */
  controllerId?: string;
  /** 建立 WebSocket + 认证超时，默认 10s。 */
  connectTimeoutMs?: number;
  /** 普通 RPC 超时，默认 30s。 */
  requestTimeoutMs?: number;
  /** 文件分片传输单次 RPC 超时，默认 120s。 */
  transferTimeoutMs?: number;
  /** 临时协助会话等待被控端人工授权的超时，默认 90s。 */
  assistTimeoutMs?: number;
  /** 默认 actor 标记（AI 场景请显式传 ai:mcp）。 */
  defaultActor?: string;
}

export interface ActiveSession {
  sessionId: string;
  mode: AgentMode;
  device: DeviceInfo;
  grantedScopes: PermissionScope[];
  directControlUrl?: string;
  transport: 'relay' | 'direct-ipv6' | 'direct-lan' | 'direct-mesh';
  directEndpoint?: string;
  directRttMs?: number;
  connectedAt: number;
  trustGrant?: TrustGrantPayload;
  trusted?: boolean;
}

export interface SessionClosedEvent {
  sessionId: string;
  reason: string;
}

export interface NexDeskClientEvents {
  connected: { hasOwnerAccess: boolean };
  disconnected: { code: number; reason: string };
  audit: AuditEvent;
  videoFrame: [sessionId: string, packet: Buffer];
  sessionOpened: ActiveSession;
  'trust.granted': TrustGrantPayload;
  sessionClosed: SessionClosedEvent;
  transportChanged: { sessionId: string; transport: ActiveSession['transport']; directEndpoint?: string; directRttMs?: number };
  error: Error;
}

export type NexDeskClientEventName = keyof NexDeskClientEvents;

export interface FilePushResult {
  localPath: string;
  remotePath: string;
  bytes: number;
  sha256: string;
  chunks: number;
}

export interface FilePullResult {
  remotePath: string;
  localPath: string;
  bytes: number;
  sha256: string;
  checksumVerified: boolean;
}

export class NexDeskClientError extends Error {
  readonly code: string;
  readonly riskLevel?: 'confirm' | 'blocked';
  readonly durationMs?: number;

  constructor(
    code: string,
    message: string,
    options: { riskLevel?: 'confirm' | 'blocked'; durationMs?: number; cause?: unknown } = {},
  ) {
    super(message, options.cause !== undefined ? { cause: options.cause } : undefined);
    this.name = 'NexDeskClientError';
    this.code = code;
    this.riskLevel = options.riskLevel;
    this.durationMs = options.durationMs;
  }
}

interface PendingRequest {
  resolve: (message: WireMessage) => void;
  reject: (error: Error) => void;
  timer: NodeJS.Timeout;
  frame?: WireMessage;
}

interface DirectAuthWaiter {
  sessionId: string;
  resolve: (message: Extract<WireMessage, { type: 'direct.authed' }>) => void;
  reject: (error: Error) => void;
  timer: NodeJS.Timeout;
}

interface AuthWaiter {
  fallBack?: () => void;
  resolve: (message: Extract<WireMessage, { type: 'controller.authed' | 'controller.auth.ok' }>) => void;
  reject: (error: Error) => void;
  timer: NodeJS.Timeout;
}

type EventArgs<K extends NexDeskClientEventName> = K extends 'videoFrame' ? NexDeskClientEvents[K] : [NexDeskClientEvents[K]];
type Listener<K extends NexDeskClientEventName> = (...args: EventArgs<K>) => void;

/**
 * 校验并去重权限位。空数组视为“未显式请求”，交由服务端默认策略。
 */
export function coercePermissionScopes(
  values?: readonly string[] | null,
): PermissionScope[] | undefined {
  if (!values || values.length === 0) {
    return undefined;
  }
  const allowed = new Set<string>(ALL_PERMISSION_SCOPES);
  const result: PermissionScope[] = [];
  for (const value of values) {
    if (!allowed.has(value)) {
      throw new NexDeskClientError('INVALID_SCOPE', `未知权限位: ${value}`);
    }
    const scope = value as PermissionScope;
    if (!result.includes(scope)) {
      result.push(scope);
    }
  }
  return result;
}

/**
 * NexDesk 主控端 WebSocket 客户端。
 * 负责信令认证、设备发现、会话建立、RPC 多路复用、分片文件传输与推送事件分发。
 */
export class NexDeskClient {
  readonly serverUrl: string;
  readonly controllerId: string;
  readonly controllerLabel: string;

  private readonly ownerToken: string | undefined;
  private readonly connectTimeoutMs: number;
  private readonly requestTimeoutMs: number;
  private readonly transferTimeoutMs: number;
  private readonly assistTimeoutMs: number;
  private readonly defaultActor: string;
  private readonly listeners = new Map<NexDeskClientEventName, Set<unknown>>();
  private readonly pending = new Map<string, PendingRequest>();
  private readonly sessions = new Map<string, ActiveSession>();
  private readonly directSockets = new Map<string, WebSocket>();
  private readonly directAuthWaiters = new Map<string, DirectAuthWaiter>();
  private readonly directTimers = new Map<string, NodeJS.Timeout>();
  private socket: WebSocket | null = null;
  private authWaiter: AuthWaiter | null = null;
  private connecting: Promise<void> | null = null;
  private heartbeat: NodeJS.Timeout | null = null;
  private hasOwner = false;
  private currentAccount: AccountInfo | null = null;

  constructor(options: NexDeskClientOptions) {
    this.serverUrl = options.serverUrl;
    this.ownerToken = options.ownerToken;
    this.controllerLabel = options.controllerLabel?.trim() || 'NexDesk Controller';
    this.controllerId = options.controllerId?.trim() || loadConfig().controllerId;
    this.connectTimeoutMs = options.connectTimeoutMs ?? 10_000;
    this.requestTimeoutMs = options.requestTimeoutMs ?? 30_000;
    this.transferTimeoutMs = options.transferTimeoutMs ?? 120_000;
    this.assistTimeoutMs = options.assistTimeoutMs ?? 90_000;
    this.defaultActor = options.defaultActor ?? 'human:nexdesk';
  }

  get connected(): boolean {
    return this.socket?.readyState === WebSocket.OPEN && this.authWaiter === null && this.isAuthed;
  }

  private isAuthed = false;

  get hasOwnerAccess(): boolean {
    return this.hasOwner;
  }

  get account(): AccountInfo | null {
    return this.currentAccount;
  }

  get activeSessions(): ActiveSession[] {
    return [...this.sessions.values()];
  }

  getSession(sessionId: string): ActiveSession | undefined {
    return this.sessions.get(sessionId);
  }

  on<K extends NexDeskClientEventName>(event: K, listener: Listener<K>): () => void {
    let bucket = this.listeners.get(event);
    if (!bucket) {
      bucket = new Set();
      this.listeners.set(event, bucket);
    }
    bucket.add(listener);
    return () => {
      bucket?.delete(listener);
    };
  }

  private emit<K extends NexDeskClientEventName>(event: K, ...args: EventArgs<K>): void {
    const bucket = this.listeners.get(event);
    if (!bucket) {
      return;
    }
    for (const listener of bucket) {
      try {
        (listener as Listener<K>)(...args);
      } catch (error) {
        if (event !== 'error') {
          this.emit('error', error instanceof Error ? error : new Error(String(error)));
        }
      }
    }
  }

  /** 连接信令服并完成 controller.hello。重复调用会复用进行中的连接。 */
  async connect(): Promise<void> {
    if (this.connected) {
      return;
    }
    if (this.connecting) {
      return this.connecting;
    }
    const promise = this.openSocket().finally(() => {
      if (this.connecting === promise) {
        this.connecting = null;
      }
    });
    this.connecting = promise;
    return promise;
  }

  private async openSocket(): Promise<void> {
    this.disposeSocket('reconnecting');

    const socket = new WebSocket(this.serverUrl, { handshakeTimeout: this.connectTimeoutMs });
    this.socket = socket;
    this.isAuthed = false;
    this.hasOwner = false;
    this.currentAccount = null;

    socket.on('message', (data: WebSocket.RawData) => {
      this.handleIncoming(data);
    });
    socket.on('error', (error: Error) => {
      this.emit('error', error);
    });
    socket.on('close', (code: number, reason: Buffer) => {
      this.handleSocketClose(socket, code, reason.toString());
    });
    socket.on('ping', () => {
      // ws 会自动回 pong，无需处理。
    });

    await new Promise<void>((resolve, reject) => {
      let settled = false;
      const finish = (error?: Error) => {
        if (settled) {
          return;
        }
        settled = true;
        clearTimeout(timer);
        socket.off('open', onOpen);
        socket.off('error', onError);
        socket.off('unexpected-response', onUnexpectedResponse);
        if (error) {
          reject(error);
        } else {
          resolve();
        }
      };
      const onOpen = () => finish();
      const onError = (error: Error) => {
        finish(
          new NexDeskClientError('CONNECTION_FAILED', `无法连接信令服 ${this.serverUrl}: ${error.message}`, {
            cause: error,
          }),
        );
      };
      const onUnexpectedResponse = (
        _request: unknown,
        response: IncomingMessage,
      ) => {
        response.resume();
        finish(
          new NexDeskClientError(
            'CONNECTION_FAILED',
            `信令服握手失败（HTTP ${response.statusCode ?? 'unknown'} ${response.statusMessage ?? ''}）`,
          ),
        );
      };
      const timer = setTimeout(() => {
        finish(
          new NexDeskClientError(
            'CONNECT_TIMEOUT',
            `连接信令服超时（${this.connectTimeoutMs}ms）: ${this.serverUrl}`,
          ),
        );
        try {
          socket.terminate();
        } catch {
          // ignore
        }
      }, this.connectTimeoutMs);
      timer.unref?.();

      socket.once('open', onOpen);
      socket.once('error', onError);
      socket.once('unexpected-response', onUnexpectedResponse);
    });

    const authMessage = await this.authenticate(socket);
    this.isAuthed = true;
    this.hasOwner = authMessage.hasOwnerAccess;
    this.currentAccount = authMessage.account ?? null;
    this.startHeartbeat(socket);
    this.emit('connected', { hasOwnerAccess: this.hasOwner });
  }

  private authenticate(socket: WebSocket): Promise<Extract<WireMessage, { type: 'controller.authed' | 'controller.auth.ok' }>> {
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        this.authWaiter = null;
        reject(
          new NexDeskClientError(
            'AUTH_TIMEOUT',
            `等待信令服 controller.hello 响应超时（${this.connectTimeoutMs}ms）`,
          ),
        );
      }, this.connectTimeoutMs);
      timer.unref?.();

      const sendAuth = (type: 'controller.hello' | 'controller.auth'): void => {
        const frame = {
          type,
          controllerId: this.controllerId,
          label: this.controllerLabel,
          ...(this.ownerToken ? { ownerToken: this.ownerToken } : {}),
        };
        socket.send(JSON.stringify(frame), (error) => {
          if (error) {
            this.authWaiter?.reject(new NexDeskClientError('SEND_FAILED', error.message, { cause: error }));
          }
        });
      };

      this.authWaiter = {
        fallBack: () => sendAuth('controller.auth'),
        resolve: (message) => {
          clearTimeout(timer);
          this.authWaiter = null;
          resolve(message);
        },
        reject: (error) => {
          clearTimeout(timer);
          this.authWaiter = null;
          reject(error);
        },
        timer,
      };
      sendAuth('controller.hello');
    });
  }

  private startHeartbeat(socket: WebSocket): void {
    this.stopHeartbeat();
    const interval = setInterval(() => {
      if (socket.readyState !== WebSocket.OPEN) {
        return;
      }
      try {
        socket.ping();
      } catch {
        // 连接已不可用时由 close 事件收尾。
      }
    }, 25_000);
    interval.unref?.();
    this.heartbeat = interval;
  }

  private stopHeartbeat(): void {
    if (this.heartbeat) {
      clearInterval(this.heartbeat);
      this.heartbeat = null;
    }
  }

  private handleIncoming(raw: WebSocket.RawData): void {
    let message: WireMessage;
    try {
      message = JSON.parse(raw.toString()) as WireMessage;
    } catch {
      this.emit('error', new NexDeskClientError('BAD_MESSAGE', '收到无法解析的信令消息'));
      return;
    }

    switch (message.type) {
      case 'controller.auth.ok':
      case 'controller.authed': {
        const waiter = this.authWaiter;
        if (!waiter) {
          return;
        }
        if (message.controllerId !== this.controllerId) {
          waiter.reject(
            new NexDeskClientError(
              'AUTH_MISMATCH',
              `controller.authed 返回的 controllerId 不匹配（期望 ${this.controllerId}，实际 ${message.controllerId}）`,
            ),
          );
          return;
        }
        waiter.resolve(message);
        return;
      }
      case 'video.frame': {
        const { sessionId, keyFrame, width, height, timestampMs, dataBase64 } = message;
        if (!this.sessions.has(sessionId) || typeof dataBase64 !== 'string' ||
            dataBase64.length > 4 * Math.ceil(NXV1_MAX_PAYLOAD_BYTES / 3) ||
            !Number.isInteger(width) || width < 1 || width > 65535 ||
            !Number.isInteger(height) || height < 1 || height > 65535 ||
            !Number.isInteger(timestampMs) || timestampMs < 0 || timestampMs > 0xffffffff) return;
        const payload = Buffer.from(dataBase64, 'base64');
        if (!payload.length || payload.length > NXV1_MAX_PAYLOAD_BYTES) return;
        const header = Buffer.alloc(NXV1_HEADER_BYTES);
        header.write('NXV1');
        header[4] = keyFrame === true ? 1 : 0;
        header.writeUInt16LE(width, 5);
        header.writeUInt16LE(height, 7);
        header.writeUInt32LE(timestampMs, 9);
        header.writeUInt32LE(payload.length, 13);
        this.emit('videoFrame', sessionId, Buffer.concat([header, payload]));
        return;
      }
      case 'audit.push': {
        this.emit('audit', message.event);
        return;
      }
      case 'direct.authed': {
        const waiter = this.directAuthWaiters.get(message.sessionId);
        if (waiter) {
          if (message.ok) waiter.resolve(message);
          else waiter.reject(new NexDeskClientError('DIRECT_AUTH_FAILED', message.message ?? '直连认证失败'));
        }
        return;
      }
      case 'session.closed': {
        const existing = this.sessions.get(message.sessionId);
        this.sessions.delete(message.sessionId);
        this.closeDirect(message.sessionId);
        if (existing) {
          this.emit('sessionClosed', {
            sessionId: message.sessionId,
            reason: message.reason || '服务端关闭会话',
          });
        }
        return;
      }
      case 'trust.granted': {
        const session = this.sessions.get(message.sessionId);
        if (session && message.trustGrant.deviceId === session.device.deviceId) {
          session.trustGrant = message.trustGrant;
          session.trusted = true;
          this.emit('trust.granted', message.trustGrant);
        }
        return;
      }
      case 'devices.list.result':
      case 'devices.trusted_result':
      case 'session.established':
      case 'session.ready':
      case 'session.rejected':
      case 'rpc.response': {
        this.settlePending(message);
        return;
      }
      case 'error': {
        if (!message.requestId && this.authWaiter) {
          const retry = this.authWaiter.fallBack;
          if (retry && message.code === 'UNKNOWN_MESSAGE' && message.message.includes('controller.hello')) {
            delete this.authWaiter.fallBack;
            retry();
            return;
          }
          this.authWaiter.reject(new NexDeskClientError(message.code, message.message));
          return;
        }
        if (message.requestId) {
          this.settlePending(message);
          return;
        }
        this.emit('error', new NexDeskClientError(message.code, message.message));
        return;
      }
      default:
        // 其余服务端帧（设备/协助事件）当前主控端无需处理。
        return;
    }
  }

  private settlePending(message: WireMessage): void {
    const requestId = 'requestId' in message ? message.requestId : undefined;
    if (!requestId) {
      return;
    }
    const pending = this.pending.get(requestId);
    if (!pending) {
      return;
    }
    clearTimeout(pending.timer);
    this.pending.delete(requestId);

    if (message.type === 'session.rejected') {
      pending.reject(
        new NexDeskClientError(message.code, message.message, {
          riskLevel: message.code === 'BLOCKED' ? 'blocked' : undefined,
        }),
      );
      return;
    }
    if (message.type === 'error') {
      pending.reject(new NexDeskClientError(message.code, message.message));
      return;
    }
    if (message.type === 'rpc.response' && !message.ok) {
      pending.reject(
        new NexDeskClientError(message.error?.code ?? 'RPC_FAILED', message.error?.message ?? '远端 RPC 执行失败', {
          riskLevel: message.error?.riskLevel,
          durationMs: message.durationMs,
        }),
      );
      return;
    }
    pending.resolve(message);
  }

  private dispatch(
    frame: WireMessage,
    requestId: string,
    timeoutMs: number,
    onReply?: (message: WireMessage) => void,
  ): Promise<WireMessage> {
    const response = new Promise<WireMessage>((resolve, reject) => {
      const timer = setTimeout(() => {
        this.pending.delete(requestId);
        reject(
          new NexDeskClientError('TIMEOUT', `请求超时（${timeoutMs}ms）: ${requestId}`, {
            durationMs: timeoutMs,
          }),
        );
      }, timeoutMs);
      timer.unref?.();
      this.pending.set(requestId, {
        resolve: (message) => {
          try {
            onReply?.(message);
            resolve(message);
          } catch (error) {
            reject(error);
          }
        },
        reject,
        timer,
        frame,
      });
    });

    try {
      if (frame.type === 'rpc.request') this.sendRpcFrame(frame);
      else this.sendFrame(frame);
    } catch (error) {
      const pending = this.pending.get(requestId);
      if (pending) {
        clearTimeout(pending.timer);
        this.pending.delete(requestId);
        pending.reject(error instanceof Error ? error : new Error(String(error)));
      }
    }
    return response;
  }

  private sendRpcFrame(frame: Extract<WireMessage, { type: 'rpc.request' }>): void {
    const direct = this.directSockets.get(frame.sessionId);
    if (direct?.readyState === WebSocket.OPEN) {
      direct.send(JSON.stringify(frame), (error) => {
        if (error) this.fallbackPendingRpc(frame.sessionId);
      });
      return;
    }
    this.sendFrame(frame);
  }

  private fallbackPendingRpc(sessionId: string): void {
    const session = this.sessions.get(sessionId);
    if (session?.transport !== 'relay') this.setTransport(sessionId, 'relay');
    for (const pending of this.pending.values()) {
      if (pending.frame?.type === 'rpc.request' && pending.frame.sessionId === sessionId) {
        try { this.sendFrame(pending.frame); } catch { /* signaling close will reject pending RPCs */ }
      }
    }
  }

  private setTransport(
    sessionId: string,
    transport: ActiveSession['transport'],
    directEndpoint?: string,
    directRttMs?: number,
  ): void {
    const session = this.sessions.get(sessionId);
    if (!session) return;
    session.transport = transport;
    if (directEndpoint) session.directEndpoint = directEndpoint;
    else delete session.directEndpoint;
    if (directRttMs !== undefined) session.directRttMs = directRttMs;
    else delete session.directRttMs;
    this.emit('transportChanged', {
      sessionId,
      transport,
      ...(session.directEndpoint ? { directEndpoint: session.directEndpoint } : {}),
      ...(session.directRttMs !== undefined ? { directRttMs: session.directRttMs } : {}),
    });
  }

  private async tryDirect(session: ActiveSession, token: string, endpoints: Array<{kind: string; host: string; port: number}>): Promise<void> {
    const rank: Record<string, number> = { ipv6: 0, ipv4_lan: 1, easytier: 2, tailscale: 3 };
    const candidates = endpoints
      .filter((endpoint) => endpoint.host && endpoint.port > 0 && endpoint.kind in rank)
      .sort((a, b) => rank[a.kind]! - rank[b.kind]! || a.port - b.port);
    for (const endpoint of candidates) {
      if (!this.sessions.has(session.sessionId)) return;
      const host = endpoint.host.includes(':') && !endpoint.host.startsWith('[') ? `[${endpoint.host}]` : endpoint.host;
      const address = `ws://${host}:${endpoint.port}/direct`;
      const socket = new WebSocket(address, { handshakeTimeout: 1_500 });
      this.directSockets.set(session.sessionId, socket);
      const startedAt = Date.now();
      const candidateDeadline = startedAt + 1_500;
      try {
        await new Promise<void>((resolve, reject) => {
          const timer = setTimeout(() => reject(new Error('timeout')), Math.max(1, candidateDeadline - Date.now()));
          this.directTimers.set(session.sessionId, timer);
          const cleanup = (): void => { clearTimeout(timer); this.directTimers.delete(session.sessionId); socket.off('open', onOpen); socket.off('error', onError); socket.off('close', onClose); socket.off('unexpected-response', onUnexpectedResponse); };
          const onOpen = (): void => { cleanup(); resolve(); };
          const onError = (error: Error): void => { cleanup(); reject(error); };
          const onClose = (): void => { cleanup(); reject(new Error('closed')); };
          const onUnexpectedResponse = (_request: unknown, response: IncomingMessage): void => { response.resume(); cleanup(); reject(new Error(`HTTP ${response.statusCode ?? 0}`)); };
          socket.once('open', onOpen); socket.once('error', onError); socket.once('close', onClose); socket.once('unexpected-response', onUnexpectedResponse);
        });
        const authenticated = new Promise<void>((resolve, reject) => {
          const timer = setTimeout(() => reject(new Error('auth timeout')), Math.max(1, candidateDeadline - Date.now()));
          this.directTimers.set(session.sessionId, timer);
          const waiter: DirectAuthWaiter = {
            sessionId: session.sessionId,
            resolve: () => { clearTimeout(timer); this.directTimers.delete(session.sessionId); this.directAuthWaiters.delete(session.sessionId); resolve(); },
            reject: (error) => { clearTimeout(timer); this.directTimers.delete(session.sessionId); this.directAuthWaiters.delete(session.sessionId); reject(error); },
            timer,
          };
          this.directAuthWaiters.set(session.sessionId, waiter);
          socket.on('message', (raw: WebSocket.RawData, binary: boolean) => {
            if (binary) {
              if (!Buffer.isBuffer(raw) || this.directSockets.get(session.sessionId) !== socket ||
                  this.directAuthWaiters.has(session.sessionId) || !this.sessions.has(session.sessionId)) return;
              const header = readVideoHeader(raw);
              if (header && raw.length === NXV1_HEADER_BYTES + header.payloadLen) {
                this.emit('videoFrame', session.sessionId, raw);
              }
              return;
            }
            try {
              const message = JSON.parse(raw.toString()) as WireMessage;
              if (message.type === 'direct.authed' && message.sessionId === session.sessionId) this.handleIncoming(raw);
              else if (message.type === 'rpc.response') this.settlePending(message);
            } catch { /* malformed direct frame is ignored */ }
          });
          socket.send(JSON.stringify({ type: 'direct.auth', sessionId: session.sessionId, directToken: token, controllerId: this.controllerId }));
        });
        await authenticated;
        if (!this.sessions.has(session.sessionId)) { socket.close(); return; }
        const transport = endpoint.kind === 'ipv6' ? 'direct-ipv6' : endpoint.kind === 'ipv4_lan' ? 'direct-lan' : 'direct-mesh';
        this.setTransport(session.sessionId, transport, address, Date.now() - startedAt);
        socket.on('close', () => {
          if (this.directSockets.get(session.sessionId) !== socket) return;
          this.directSockets.delete(session.sessionId);
          this.fallbackPendingRpc(session.sessionId);
        });
        socket.on('error', () => {
          if (this.directSockets.get(session.sessionId) === socket) {
            this.directSockets.delete(session.sessionId);
            this.fallbackPendingRpc(session.sessionId);
          }
        });
        return;
      } catch {
        const waiter = this.directAuthWaiters.get(session.sessionId);
        if (waiter) { clearTimeout(waiter.timer); this.directAuthWaiters.delete(session.sessionId); }
        const timer = this.directTimers.get(session.sessionId);
        if (timer) clearTimeout(timer);
        this.directTimers.delete(session.sessionId);
        if (this.directSockets.get(session.sessionId) === socket) this.directSockets.delete(session.sessionId);
        try { socket.terminate(); } catch { /* ignored */ }
      }
    }
  }

  private closeDirect(sessionId: string): void {
    const socket = this.directSockets.get(sessionId);
    this.directSockets.delete(sessionId);
    const waiter = this.directAuthWaiters.get(sessionId);
    if (waiter) { clearTimeout(waiter.timer); this.directAuthWaiters.delete(sessionId); waiter.reject(new Error('session closed')); }
    const timer = this.directTimers.get(sessionId);
    if (timer) clearTimeout(timer);
    this.directTimers.delete(sessionId);
    if (socket) { try { socket.terminate(); } catch { /* already closed */ } }
  }

  private sendFrame(frame: WireMessage): void {
    const socket = this.socket;
    if (!socket || socket.readyState !== WebSocket.OPEN) {
      throw new NexDeskClientError(
        'NOT_CONNECTED',
        '尚未连接信令服，请先调用 connect() 或检查 NEXDESK_SERVER 配置',
      );
    }
    socket.send(JSON.stringify(frame));
  }

  private handleSocketClose(socket: WebSocket, code: number, reason: string): void {
    if (this.socket !== socket) {
      return;
    }
    this.socket = null;
    this.isAuthed = false;
    this.hasOwner = false;
    this.currentAccount = null;
    this.stopHeartbeat();

    const closeError = new NexDeskClientError(
      'CONNECTION_CLOSED',
      `与信令服的连接已关闭（code=${code}${reason ? `, reason=${reason}` : ''}）`,
    );
    if (this.authWaiter) {
      this.authWaiter.reject(closeError);
    }
    for (const [requestId, pending] of this.pending) {
      clearTimeout(pending.timer);
      this.pending.delete(requestId);
      pending.reject(closeError);
    }

    const closedSessions = [...this.sessions.values()];
    this.sessions.clear();
    for (const session of closedSessions) {
      this.closeDirect(session.sessionId);
      this.emit('sessionClosed', {
        sessionId: session.sessionId,
        reason: '信令连接已断开，会话终止',
      });
    }
    this.emit('disconnected', { code, reason });
  }

  /** 主动清理旧 socket（重连时调用），不触发 disconnected 事件。 */
  private disposeSocket(reason: string): void {
    const socket = this.socket;
    if (!socket) {
      return;
    }
    this.socket = null;
    this.isAuthed = false;
    this.hasOwner = false;
    this.currentAccount = null;
    this.stopHeartbeat();
    if (this.authWaiter) {
      this.authWaiter.reject(new NexDeskClientError('CONNECTION_CLOSED', `连接被替换: ${reason}`));
    }
    for (const [requestId, pending] of this.pending) {
      clearTimeout(pending.timer);
      this.pending.delete(requestId);
      pending.reject(new NexDeskClientError('CONNECTION_CLOSED', `连接被替换: ${reason}`));
    }
    socket.removeAllListeners();
    socket.on('error', () => {
      // 已废弃的 socket，忽略后续错误。
    });
    try {
      socket.close(1000, reason);
    } catch {
      try {
        socket.terminate();
      } catch {
        // ignore
      }
    }
  }

  /** 主动关闭连接（会取消所有未完成请求）。 */
  async close(): Promise<void> {
    for (const sessionId of new Set([...this.directSockets.keys(), ...this.directAuthWaiters.keys(), ...this.directTimers.keys()])) this.closeDirect(sessionId);
    this.stopHeartbeat();
    for (const [requestId, pending] of this.pending) {
      clearTimeout(pending.timer);
      this.pending.delete(requestId);
      pending.reject(new NexDeskClientError('CONNECTION_CLOSED', '客户端已关闭'));
    }
    if (this.authWaiter) this.authWaiter.reject(new NexDeskClientError('CONNECTION_CLOSED', '客户端已关闭'));
    const socket = this.socket;
    if (!socket) {
      this.sessions.clear();
      return;
    }
    await new Promise<void>((resolve) => {
      let finished = false;
      const finish = () => {
        if (finished) {
          return;
        }
        finished = true;
        clearTimeout(timer);
        resolve();
      };
      const timer = setTimeout(() => {
        try {
          socket.terminate();
        } catch {
          // ignore
        }
        finish();
      }, 1_000);
      timer.unref?.();
      socket.once('close', finish);
      try {
        socket.close(1000, 'client shutdown');
      } catch {
        finish();
      }
    });
    this.sessions.clear();
  }

  async listDevices(): Promise<DeviceInfo[]> {
    const requestId = crypto.randomUUID();
    const frame = { type: 'devices.list' as const, requestId };
    const message = await this.dispatch(frame, requestId, this.requestTimeoutMs);
    if (message.type !== 'devices.list.result') {
      throw new NexDeskClientError(
        'UNEXPECTED_RESPONSE',
        `devices.list 收到意外响应: ${message.type}`,
      );
    }
    return message.devices;
  }

  async connectOwned(deviceId: string, scopes?: readonly PermissionScope[]): Promise<ActiveSession> {
    const requestId = crypto.randomUUID();
    const requestedScopes = coercePermissionScopes(scopes);
    const frame = {
      type: 'session.connect_owned' as const,
      requestId,
      deviceId,
      ...(requestedScopes ? { requestedScopes } : {}),
    };
    return this.requestSession(frame, this.requestTimeoutMs, 'owned');
  }

  async connectAssist(
    assistCode: string,
    pin: string,
    scopes?: readonly PermissionScope[],
  ): Promise<ActiveSession> {
    const requestId = crypto.randomUUID();
    const requestedScopes = coercePermissionScopes(scopes);
    const frame = {
      type: 'session.connect_assist' as const,
      requestId,
      assistCode: normalizeAssistCode(assistCode),
      pin: pin.trim(),
      ...(requestedScopes ? { requestedScopes } : {}),
    };
    return this.requestSession(frame, this.assistTimeoutMs, 'assist');
  }

  async queryTrustedDevices(credentials: Array<{ deviceId: string; trustToken: string }>): Promise<DeviceInfo[]> {
    const requestId = crypto.randomUUID();
    const message = await this.dispatch({ type: 'devices.query_trusted', requestId, credentials }, requestId, this.requestTimeoutMs);
    if (message.type !== 'devices.trusted_result') {
      throw new NexDeskClientError('UNEXPECTED_RESPONSE', '信令服未返回长期信任设备列表');
    }
    return message.devices;
  }

  async connectTrusted(deviceId: string, trustToken: string, scopes?: readonly PermissionScope[]): Promise<ActiveSession> {
    const requestId = crypto.randomUUID();
    const requestedScopes = scopes?.length === 0 ? [] : coercePermissionScopes(scopes);
    return this.requestSession({
      type: 'session.connect_trusted',
      requestId,
      deviceId,
      trustToken,
      requestedScopes,
    }, this.requestTimeoutMs);
  }

  private async requestSession(
    frame: Extract<WireMessage, { type: 'session.connect_owned' | 'session.connect_assist' | 'session.connect_trusted' }>,
    timeoutMs: number,
    mode?: AgentMode,
  ): Promise<ActiveSession> {
    let session: ActiveSession | undefined;
    await this.dispatch(frame, frame.requestId, timeoutMs, (message) => {
      // Register before processing any following frames in the same WebSocket batch.
      session = this.recordSession(message, mode);
    });
    if (!session) throw new NexDeskClientError('UNEXPECTED_RESPONSE', '信令服未建立会话');
    return session;
  }

  private recordSession(message: WireMessage, mode?: AgentMode): ActiveSession {
    if (message.type !== 'session.ready' && message.type !== 'session.established') {
      throw new NexDeskClientError(
        'UNEXPECTED_RESPONSE',
        `建立会话收到意外响应: ${message.type}`,
      );
    }
    const session: ActiveSession = {
      sessionId: message.sessionId,
      mode: mode ?? message.device.mode,
      device: message.device,
      grantedScopes: message.grantedScopes,
      ...(message.directControlUrl ? { directControlUrl: message.directControlUrl } : {}),
      transport: 'relay',
      connectedAt: Date.now(),
      ...(message.trusted ? { trusted: true } : {}),
      ...(message.trustGrant ? { trustGrant: message.trustGrant } : {}),
    };
    this.sessions.set(session.sessionId, session);
    if (session.trustGrant) this.emit('trust.granted', session.trustGrant);
    this.emit('sessionOpened', session);
    if (message.directToken) {
      const endpoints = [...(message.directEndpoints ?? [])];
      if (endpoints.length === 0 && message.directControlUrl) {
        try {
          const directUrl = new URL(message.directControlUrl);
          const host = directUrl.hostname.replace(/^\[|\]$/g, '');
          const port = Number(directUrl.port || (directUrl.protocol === 'wss:' ? 443 : 80));
          if (host && Number.isInteger(port) && port > 0) {
            endpoints.push({ kind: host.includes(':') ? 'ipv6' : 'ipv4_lan', host, port, priority: 0 });
          }
        } catch { /* malformed optional direct URL is ignored */ }
      }
      void this.tryDirect(session, message.directToken, endpoints);
    }
    return session;
  }

  /** 主动断开指定会话。 */
  async disconnect(sessionId: string, reason = '主控端主动断开'): Promise<void> {
    this.closeDirect(sessionId);
    const frame = { type: 'session.close' as const, sessionId, reason };
    try {
      this.sendFrame(frame);
    } catch (error) {
      // 连接已断开时直接清理本地映射即可。
      if (!(error instanceof NexDeskClientError && error.code === 'NOT_CONNECTED')) {
        throw error;
      }
    }
    if (this.sessions.delete(sessionId)) {
      this.setTransport(sessionId, 'relay');
      this.emit('sessionClosed', { sessionId, reason });
    }
  }

  /** 通用 RPC 透传。AI 场景必须显式传入 actor='ai:mcp'。 */
  async rpc<M extends RpcMethod>(
    sessionId: string,
    method: M,
    params: RpcMethodMap[M]['params'],
    actor?: string,
    timeoutMs?: number,
  ): Promise<RpcMethodMap[M]['result']> {
    const requestId = crypto.randomUUID();
    const frame: RpcRequestFrame<M> = {
      type: 'rpc.request',
      requestId,
      sessionId,
      actor: actor?.trim() || this.defaultActor,
      method,
      params,
    };
    const message = await this.dispatch(
      frame as unknown as WireMessage,
      requestId,
      timeoutMs ?? this.requestTimeoutMs,
    );
    if (message.type !== 'rpc.response') {
      throw new NexDeskClientError(
        'UNEXPECTED_RESPONSE',
        `${method} 收到意外响应: ${message.type}`,
      );
    }
    return message.result as RpcMethodMap[M]['result'];
  }

  pushFile(sessionId: string, localPath: string, remotePath: string, actor?: string): Promise<FilePushResult> {
    return pushFile(localPath, remotePath, (params) =>
      this.rpc(sessionId, 'fs.upload_chunk', params, actor, this.transferTimeoutMs));
  }

  pullFile(sessionId: string, remotePath: string, localPath: string, actor?: string): Promise<FilePullResult> {
    return pullFile(remotePath, localPath, (params) =>
      this.rpc(sessionId, 'fs.download_chunk', params, actor, this.transferTimeoutMs));
  }
}

export async function pushFile(
  localPath: string,
  remotePath: string,
  uploadChunk: (params: FsChunkUploadParams) => Promise<RpcMethodMap['fs.upload_chunk']['result']>,
): Promise<FilePushResult> {
  const resolvedLocal = path.resolve(localPath);
  const data = await fs.promises.readFile(resolvedLocal);
  const sha256 = crypto.createHash('sha256').update(data).digest('hex');
  const totalSize = data.length;
  const chunkCount = Math.max(1, Math.ceil(totalSize / FILE_CHUNK_SIZE));

  for (let index = 0; index < chunkCount; index += 1) {
    const start = index * FILE_CHUNK_SIZE;
    const end = Math.min(totalSize, start + FILE_CHUNK_SIZE);
    const params: FsChunkUploadParams = {
      path: remotePath,
      offset: start,
      dataBase64: data.subarray(start, end).toString('base64'),
      totalSize,
      final: index === chunkCount - 1,
      expectedSha256: sha256,
    };
    const result = await uploadChunk(params);
    if (result.completed && result.sha256 && result.sha256.toLowerCase() !== sha256) {
      throw new NexDeskClientError(
        'CHECKSUM_MISMATCH',
        `远端返回的 SHA-256 与本地不一致: ${result.sha256} != ${sha256}`,
      );
    }
  }

  return {
    localPath: resolvedLocal,
    remotePath,
    bytes: totalSize,
    sha256,
    chunks: chunkCount,
  };
}

export async function pullFile(
  remotePath: string,
  localPath: string,
  downloadChunk: (params: RpcMethodMap['fs.download_chunk']['params']) => Promise<FsChunkDownloadResult>,
): Promise<FilePullResult> {
  const resolvedLocal = path.resolve(localPath);
  await fs.promises.mkdir(path.dirname(resolvedLocal), { recursive: true });

  const handle = await fs.promises.open(resolvedLocal, 'w');
  const digest = crypto.createHash('sha256');
  let offset = 0;
  let expectedTotal = -1;
  let chunkCount = 0;
  let hashCount = 0;
  let verifiedHashCount = 0;
  let lastChunkHash: string | undefined;
  let finalHash: string | undefined;

  try {
    for (;;) {
      const result: FsChunkDownloadResult = await downloadChunk({ path: remotePath, offset, chunkSize: FILE_CHUNK_SIZE });
      const chunk = Buffer.from(result.dataBase64, 'base64');
      const chunkHash = crypto.createHash('sha256').update(chunk).digest('hex');
      chunkCount += 1;
      lastChunkHash = chunkHash;

      if (result.sha256) {
        const providedHash = result.sha256.trim().toLowerCase();
        hashCount += 1;
        if (providedHash === chunkHash) {
          verifiedHashCount += 1;
        } else if (result.eof) {
          // 兼容两种实现：eof 分片的 sha256 可能是整文件摘要，也可能是末片摘要。
          finalHash = providedHash;
        } else {
          throw new NexDeskClientError(
            'CHECKSUM_MISMATCH',
            `下载分片 SHA-256 校验失败（offset=${offset}）: 期望 ${providedHash}，实际 ${chunkHash}`,
          );
        }
        if (result.eof && providedHash === chunkHash) {
          finalHash = providedHash;
        }
      }

      if (chunk.length > 0) {
        await handle.write(chunk);
        digest.update(chunk);
        offset += chunk.length;
      }
      expectedTotal = result.totalSize;
      if (result.eof) {
        break;
      }
      if (chunk.length === 0) {
        throw new NexDeskClientError(
          'TRANSFER_STALLED',
          `远端在 EOF 前返回了空分片（offset=${offset}, total=${result.totalSize}）`,
        );
      }
      if (expectedTotal >= 0 && offset > expectedTotal) {
        throw new NexDeskClientError(
          'SIZE_MISMATCH',
          `下载数据超过远端声明的大小（offset=${offset}, total=${expectedTotal}）`,
        );
      }
    }
  } finally {
    await handle.close();
  }

  if (expectedTotal >= 0 && offset !== expectedTotal) {
    await fs.promises.rm(resolvedLocal, { force: true });
    throw new NexDeskClientError(
      'SIZE_MISMATCH',
      `下载大小与远端声明不一致: ${offset} != ${expectedTotal}`,
    );
  }

  const sha256 = digest.digest('hex');

  let checksumVerified = false;
  if (finalHash) {
    if (finalHash === sha256) {
      // 远端返回整文件摘要。
      checksumVerified = true;
    } else if (finalHash === lastChunkHash) {
      // 远端返回逐分片摘要：只有所有分片都校验通过才算完整校验。
      checksumVerified = hashCount > 0 && hashCount === chunkCount && verifiedHashCount === hashCount;
    } else {
      await fs.promises.rm(resolvedLocal, { force: true });
      throw new NexDeskClientError(
        'CHECKSUM_MISMATCH',
        `下载文件 SHA-256 校验失败: 期望 ${finalHash}，实际 ${sha256}`,
      );
    }
  } else if (hashCount > 0) {
    checksumVerified = hashCount === chunkCount && verifiedHashCount === hashCount;
  }

  return {
    remotePath,
    localPath: resolvedLocal,
    bytes: offset,
    sha256,
    checksumVerified,
  };
}
