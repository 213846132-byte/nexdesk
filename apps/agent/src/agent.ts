import crypto from 'node:crypto';
import http from 'node:http';
import os from 'node:os';

import WebSocket from 'ws';

import {
  ALL_PERMISSION_SCOPES,
  DEFAULT_ASSIST_SCOPES,
  generateAssistCode,
  generateAssistPin,
  type ActiveControllerSummary,
  type AgentMode,
  type AssistInvite,
  type AuditEvent,
  type DeviceInfo,
  type NetworkEndpoint,
  type PermissionScope,
  type StreamCapabilities,
  type WireMessage,
} from '@nexdesk/protocol';

import { DirectServer, type DirectGrant } from './direct-server.js';
import { collectMacAddresses, probeNetworkEndpoints } from './network.js';
import { RpcError, RpcExecutor } from './rpc.js';
import { detectStreamingCapabilities, type PrivacyScreenControl } from './stream.js';
import {
  ProcessDesktopBridge,
  type DesktopBridge,
  type StatusBarHandle,
} from './winbridge.js';

const DEFAULT_SERVER_URL = 'ws://127.0.0.1:18790/ws';
const DEFAULT_LOCAL_API_PORT = 18_794;
const DEFAULT_DIRECT_PORT = 18_791;
const DEFAULT_ASSIST_TTL_MS = 30 * 60 * 1_000;
const DEFAULT_HEARTBEAT_MS = 15_000;
const RECONNECT_BASE_MS = 1_000;
const RECONNECT_MAX_MS = 30_000;

export interface NexDeskAgentConfig {
  mode?: AgentMode;
  serverUrl?: string;
  ownerToken?: string;
  deviceName?: string;
  directPort?: number;
  localApiPort?: number;
  autoApprove?: boolean;
  bridge?: DesktopBridge;
  privacyScreenControl?: PrivacyScreenControl;
  deviceId?: string;
  assistTtlMs?: number;
  heartbeatMs?: number;
}

export interface AgentStatusSnapshot {
  mode: AgentMode;
  online: boolean;
  deviceId: string;
  name: string;
  hostname: string;
  serverUrl: string;
  directPort: number;
  localApiPort: number;
  assistCode?: string;
  pin?: string;
  expiresAt?: number;
  activeController?: ActiveControllerSummary;
  endpoints: NetworkEndpoint[];
  stream: StreamCapabilities;
  audit: AuditEvent[];
  /** Alias used by the desktop UI. */
  recentAudit: AuditEvent[];
}

type AssistRequestFrame = Extract<WireMessage, { type: 'assist.request' }>;
type RpcRequestFrame = Extract<WireMessage, { type: 'rpc.request' }>;

interface ActiveSessionState {
  sessionId: string;
  controllerId: string;
  label: string;
  connectedAt: number;
  scopes: PermissionScope[];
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
    return DEFAULT_SERVER_URL;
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

function computeDeviceId(): string {
  const addresses = Object.values(os.networkInterfaces())
    .flat()
    .filter((info): info is os.NetworkInterfaceInfo => Boolean(info));
  const mac = addresses
    .map((info) => info.mac)
    .filter((value) => value && value !== '00:00:00:00:00:00')
    .sort()[0];
  const seed = `${os.hostname()}|${mac ?? 'no-mac'}`;
  return `dev-${crypto.createHash('sha256').update(seed).digest('hex').slice(0, 16)}`;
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
  private readonly mode: AgentMode;
  private readonly serverUrl: string;
  private readonly ownerToken?: string;
  private readonly deviceName: string;
  private readonly requestedDirectPort: number;
  private directServer?: DirectServer;
  private localApiPort: number;
  private readonly autoApprove: boolean;
  private readonly bridge: DesktopBridge;
  private readonly deviceId: string;
  private readonly assistTtlMs: number;
  private readonly heartbeatMs: number;
  private readonly executor: RpcExecutor;

  private endpoints: NetworkEndpoint[] = [];
  private stream: StreamCapabilities = emptyStreamCapabilities();

  private assistCode?: string;
  private assistPin?: string;
  private assistExpiresAt?: number;

  private activeSession?: ActiveSessionState;
  private statusBar?: StatusBarHandle;
  private pendingAssistRequest?: AssistRequestFrame;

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
  private lastConnectionError?: string;

  constructor(config: NexDeskAgentConfig = {}) {
    this.mode = config.mode ?? 'assist';
    if (this.mode !== 'owned' && this.mode !== 'assist') {
      throw new Error(`无效的 Agent 模式: ${String(this.mode)}`);
    }

    this.serverUrl = normalizeServerUrl(config.serverUrl ?? DEFAULT_SERVER_URL);
    this.ownerToken = config.ownerToken;
    this.deviceName = config.deviceName?.trim() || os.hostname();
    this.requestedDirectPort = config.directPort ?? DEFAULT_DIRECT_PORT;
    this.localApiPort = config.localApiPort ?? DEFAULT_LOCAL_API_PORT;
    this.autoApprove = config.autoApprove === true;
    this.bridge = config.bridge ?? new ProcessDesktopBridge();
    this.deviceId = config.deviceId ?? computeDeviceId();
    this.assistTtlMs = config.assistTtlMs ?? DEFAULT_ASSIST_TTL_MS;
    this.heartbeatMs = config.heartbeatMs ?? DEFAULT_HEARTBEAT_MS;

    if (this.mode === 'assist') {
      this.issueAssistInvite();
    }

    this.executor = new RpcExecutor({
      deviceId: this.deviceId,
      mode: this.mode,
      bridge: this.bridge,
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

    this.pendingAssistRequest = undefined;
    this.directServer?.revokeAll();
    this.clearActiveSession();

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
    return {
      mode: this.mode,
      online: this.online,
      deviceId: this.deviceId,
      name: this.deviceName,
      hostname: os.hostname(),
      serverUrl: this.serverUrl,
      directPort: this.directPort,
      localApiPort: this.localApiPort,
      assistCode: this.assistCode,
      pin: this.assistPin,
      expiresAt: this.assistExpiresAt,
      activeController: this.activeControllerSummary(),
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
    const active = this.activeSession;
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
      grantedScopes: active
        ? active.scopes
        : this.mode === 'owned'
          ? [...ALL_PERMISSION_SCOPES]
          : [],
      ...(active ? { activeController: this.activeControllerSummary() } : {}),
    };
  }

  private activeControllerSummary(): ActiveControllerSummary | undefined {
    const active = this.activeSession;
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

  private issueAssistInvite(): void {
    this.assistCode = generateAssistCode();
    this.assistPin = generateAssistPin();
    this.assistExpiresAt = Date.now() + this.assistTtlMs;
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

    if (url.pathname === '/api/agent/assist/refresh' && request.method === 'POST') {
      this.issueAssistInvite();
      this.send({ type: 'assist.refresh', deviceId: this.deviceId });
      this.writeJson(response, 200, {
        ok: true,
        assistCode: this.assistCode,
        pin: this.assistPin,
        expiresAt: this.assistExpiresAt,
        status: this.getStatus(),
      });
      return;
    }

    if (url.pathname === '/api/agent/revoke' && request.method === 'POST') {
      const hadSession = Boolean(this.activeSession);
      this.revokeActive('被控端通过本地管理接口一键断开', true);
      this.writeJson(response, 200, { ok: true, revoked: hadSession });
      return;
    }

    this.writeJson(response, 404, { error: 'not_found', path: url.pathname });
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

    const socket = new WebSocket(this.serverUrl);
    this.ws = socket;

    socket.on('open', () => {
      if (this.ws !== socket) {
        return;
      }
      this.online = true;
      this.reconnectDelayMs = RECONNECT_BASE_MS;
      this.lastConnectionError = undefined;
      console.log(`[agent] 已连接信令服 ${this.serverUrl}`);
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

    socket.on('close', () => {
      if (this.ws !== socket) {
        return;
      }
      this.ws = undefined;
      this.online = false;
      this.pendingAssistRequest = undefined;
      this.directServer?.revokeAll();
      this.clearActiveSession();
      if (!this.stopped) {
        console.warn('[agent] 信令连接已断开，准备重连');
        this.scheduleReconnect();
      }
    });

    socket.on('error', (error) => {
      if (this.ws !== socket) {
        return;
      }
      if (this.lastConnectionError !== error.message) {
        this.lastConnectionError = error.message;
        console.error(`[agent] 信令连接错误: ${error.message}`);
      }
    });
  }

  private register(): void {
    const device = this.deviceInfo();
    this.send({
      type: 'agent.register',
      deviceId: this.deviceId,
      name: this.deviceName,
      hostname: os.hostname(),
      platform: device.platform,
      arch: process.arch,
      osVersion: device.osVersion,
      mode: this.mode,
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
        if (this.mode === 'assist' && frame.assistInvite) {
          this.applyAssistInvite(frame.assistInvite);
        }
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
        if (this.mode === 'assist') {
          this.applyAssistInvite(frame.invite);
        }
        break;
      }
      case 'assist.request': {
        await this.handleAssistRequest(frame);
        break;
      }
      case 'session.direct_grant': {
        this.applyDirectGrant(frame);
        break;
      }
      case 'rpc.request': {
        await this.handleRpcRequest(frame);
        break;
      }
      case 'assist.revoke':
      case 'session.close':
      case 'session.closed': {
        if (this.pendingAssistRequest?.sessionId === frame.sessionId) {
          this.pendingAssistRequest = undefined;
        }
        if (this.activeSession?.sessionId === frame.sessionId) {
          this.clearActiveSession();
        } else {
          this.directServer?.revoke(frame.sessionId);
        }
        break;
      }
      case 'error': {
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

  private applyAssistInvite(invite: AssistInvite): void {
    this.assistCode = invite.assistCode;
    this.assistPin = invite.pin;
    this.assistExpiresAt = invite.expiresAt;
    console.log('');
    console.log('==============================================================');
    console.log('  ✅ 已连接信令中心，请将以下信息发给协助方：');
    console.log(`  临时协助码 : ${invite.assistCode}`);
    console.log(`  6 位 PIN   : ${invite.pin}`);
    console.log(`  有效期至   : ${new Date(invite.expiresAt).toLocaleString()}`);
    console.log('  提示：对方连接时你屏幕会弹出授权勾选窗口，点同意才会接通。');
    console.log('==============================================================');
    console.log('');
  }

  private applyDirectGrant(frame: DirectGrant): void {
    const active = this.activeSession;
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
    if (this.mode === 'assist') {
      if (active?.sessionId !== frame.sessionId || active.controllerId !== frame.controllerId) {
        return;
      }
      this.directServer?.grant({
        ...frame,
        grantedScopes: grantedScopes.filter((scope) => active.scopes.includes(scope)),
      });
      return;
    }
    if (active && active.sessionId !== frame.sessionId) {
      this.clearActiveSession();
    }
    this.activeSession = {
      sessionId: frame.sessionId,
      controllerId: frame.controllerId,
      label: frame.controllerLabel,
      connectedAt: active?.sessionId === frame.sessionId ? active.connectedAt : Date.now(),
      scopes: grantedScopes,
    };
    this.directServer?.grant({ ...frame, grantedScopes });
  }

  private async handleAssistRequest(frame: AssistRequestFrame): Promise<void> {
    const requested = (frame.requestedScopes.length > 0
      ? frame.requestedScopes
      : [...DEFAULT_ASSIST_SCOPES]
    ).filter(isPermissionScope);

    if (this.activeSession || this.pendingAssistRequest) {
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

    try {
      if (this.autoApprove || this.mode === 'owned') {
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

    this.activeSession = {
      sessionId: frame.sessionId,
      controllerId: frame.controllerId,
      label: frame.controllerLabel,
      connectedAt: Date.now(),
      scopes: grantedScopes,
    };

    if (this.mode === 'assist') {
      this.startStatusBar();
    }

    this.send({
      type: 'assist.decision',
      requestId: frame.requestId,
      sessionId: frame.sessionId,
      approved: true,
      grantedScopes,
    });
  }

  private startStatusBar(): void {
    const active = this.activeSession;
    if (!active || this.statusBar) {
      return;
    }
    try {
      this.statusBar = this.bridge.startStatusBar(active.label, active.scopes, () => {
        this.revokeActive('被控端用户点击立即断开', true);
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

  private clearActiveSession(): void {
    if (this.activeSession) {
      this.directServer?.revoke(this.activeSession.sessionId);
    }
    this.activeSession = undefined;
    this.closeStatusBar();
  }

  private revokeActive(reason: string, notifyServer: boolean): void {
    const active = this.activeSession;
    this.clearActiveSession();

    if (!active) {
      return;
    }

    if (notifyServer) {
      this.send({
        type: 'assist.revoke',
        sessionId: active.sessionId,
        reason,
      });
      if (this.mode === 'assist') {
        // Rotate the invite so the revoked code/PIN cannot be reused.
        this.issueAssistInvite();
        this.send({ type: 'assist.refresh', deviceId: this.deviceId });
      }
    }
  }

  private async handleRpcRequest(frame: RpcRequestFrame): Promise<void> {
    let grantedScopes: readonly PermissionScope[] = ALL_PERMISSION_SCOPES;

    if (this.mode === 'assist') {
      const active = this.activeSession;
      if (!active || active.sessionId !== frame.sessionId) {
        this.send({
          type: 'rpc.response',
          requestId: frame.requestId,
          sessionId: frame.sessionId,
          ok: false,
          error: {
            code: 'no_active_session',
            message: '当前没有匹配的协助会话，请重新发起授权',
          },
        });
        return;
      }
      grantedScopes = active.scopes;
    }

    this.send(await this.executeRpcRequest(frame, grantedScopes));
  }

  private async executeRpcRequest(
    frame: RpcRequestFrame,
    grantedScopes: readonly PermissionScope[],
    controllerId?: string,
    controllerLabel?: string,
  ): Promise<object> {
    const startedAt = Date.now();
    try {
      const result = await this.executor.executeRaw(frame.method, frame.params, {
        sessionId: frame.sessionId,
        actor: frame.actor,
        grantedScopes,
        isAi: [frame.actor, controllerId, controllerLabel].some((actor) => actor !== undefined && isAiActor(actor)),
        allowConfirmBypass: controllerId === undefined,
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
