import type {
  AuditEvent,
  DeviceInfo,
  PermissionScope,
  RpcMethod,
  RpcMethodMap,
  StreamBootstrapResult,
  StreamStatusReport,
} from '@nexdesk/protocol';

function resolveDefaultGatewayUrl(): string {
  if (typeof window !== 'undefined') {
    const port = window.location.port;
    // Vite dev server runs on 18793; otherwise assume hosted directly by nexdesk gateway
    if (port && port !== '18793') {
      return window.location.origin;
    }
  }
  return 'http://127.0.0.1:18792';
}

export const DEFAULT_GATEWAY_URL = resolveDefaultGatewayUrl();

export type TransportKind = 'relay' | 'direct-tcp' | 'direct-ipv6' | 'direct-lan' | 'direct-mesh' | 'direct-rtc';

export interface ActiveSessionView {
  mode?: 'owned' | 'assist';
  reused?: boolean;
  sessionId: string;
  device: DeviceInfo;
  grantedScopes: PermissionScope[];
  directControlUrl?: string;
  connectedAt: number;
  transport?: TransportKind;
  directEndpoint?: string;
  directRttMs?: number;
  measured?: {rttMs: number; missed: number; mbps: number};
  trusted?: boolean;
}

export interface NativeStreamActiveView {
  sessionId: string;
  streamId: string;
  host: string;
  port: number;
  codec: string;
  encryption: string;
  startedAt: number;
}

export interface NativeStreamStatus {
  available: boolean;
  viewerPath?: string;
  activeSessions: NativeStreamActiveView[];
}

export interface NativeStreamLaunchOptions {
  displayIndex?: number;
  fps?: number;
  bitrateKbps?: number;
  codec?: 'h264' | 'hevc';
  audio?: 'off' | 'pcm16' | 'adpcm';
  fullscreen?: boolean;
}

export interface NativeStreamLaunchResult {
  ok: boolean;
  streamId: string;
  host: string;
  port: number;
  codec: 'h264' | 'hevc';
  encryption: 'gcm' | 'hmac';
  audio: 'off' | 'pcm16' | 'adpcm';
  allowInput: boolean;
}

export interface AccountInfo {
  userId: string;
  username: string;
  displayName: string;
}

export interface AccountServerStatus {
  ok: boolean;
  hasAccounts: boolean;
  registrationOpen: boolean;
}

export interface AccountSecurityView {
  recoveryEnabled: boolean;
  devices: { id: string; label: string; createdAt: number | null; current: boolean }[];
  alerts: { kind: 'login' | 'failed-logins' | 'password-reset'; at: number; label?: string }[];
}

interface BindingStatus { connectionError?: string; agentError?: string }

export interface GatewayStatus extends BindingStatus {
  gatewayId?: string;
  connectedToSignaling: boolean;
  serverUrl: string;
  hasOwnerAccess: boolean;
  account?: AccountInfo | null;
  controllerId?: string;
  controllerLabel?: string;
  activeSessions: ActiveSessionView[];
}

export interface SavedHostView {
  deviceId: string;
  name: string;
  hostname: string;
  trustId: string;
  scopes: PermissionScope[];
  pinnedAt: number;
  serverUrl?: string;
  online: boolean;
  device?: DeviceInfo;
}

export interface TrustedControllerSummary {
  trustId: string;
  controllerId: string;
  controllerLabel: string;
  scopes: PermissionScope[];
  grantedAt: number;
  lastUsedAt?: number;
}

export interface MobileConnectInfo {
  serverUrl: string;
  gatewayUrls?: string[];
  ipv6Hosts?: string[];
  lanHosts?: string[];
  artemisHint?: string;
  devices?: Array<{
    deviceId: string;
    name: string;
    online: boolean;
    ipv6?: string;
    apolloPort?: number;
  }>;
  [key: string]: unknown;
}

export interface MeshPeerInfo {
  id: string;
  ipv4: string;
  hostname: string;
  cost: string;
  isLocal: boolean;
  isP2P: boolean;
  latencyMs: number | null;
  lossRate: string;
  rxBytes: string;
  txBytes: string;
  tunnel: string;
  natType: string;
}

export interface MeshRoomSummary {
  id: string;
  title: string;
  networkName: string;
  isOwner: boolean;
  createdAt: string;
  lastUsedAt?: string | null;
  isActive: boolean;
}

export interface MeshSettingsDto {
  nickname: string;
  relayPeers: string[];
  subnet: string;
  fixedIpv4: string;
  listenPort: number;
  broadcastRelay: boolean;
  latencyFirst: boolean;
  kcpProxy: boolean;
  multiThread: boolean;
  tuneInterfaceMetric: boolean;
  magicDns: boolean;
  shareDirectAddresses: boolean;
  minimizeToTray: boolean;
  autoReconnect: boolean;
}

export interface MeshLocalStatus {
  embedded?: boolean;
  running: boolean;
  state?: string;
  isAdministrator?: boolean;
  engineInstalled?: boolean;
  engineVersion?: string;
  engineDir?: string;
  isDownloading?: boolean;
  downloadProgress?: string;
  roomId?: string;
  roomTitle?: string;
  networkName?: string;
  deviceName?: string;
  virtualIpv4?: string;
  natType?: string;
  rpcPortal?: string;
  startedAt?: string;
  uptimeSec?: number;
  tuningStatus?: string;
  gameFirewall?: { message: string; warning: boolean; granted: boolean };
  routeHint?: string;
  inviteCode?: string;
  inviteText?: string;
  peers: MeshPeerInfo[];
  rooms?: MeshRoomSummary[];
  settings?: MeshSettingsDto;
  executablePath?: string;
  easyTierPath?: string;
  error?: string;
}

export interface MeshLaunchResult {
  ok: boolean;
  launched: boolean;
  executablePath?: string;
  message: string;
}

export interface MeshPingResult {
  ip: string;
  reachable: boolean;
  avgMs: number | null;
  jitterMs: number | null;
  lossPct: number;
  summary: string;
}

export interface MeshGameGuide {
  name: string;
  mode: string;
  host: string;
  join: string;
  ports: string;
}

export interface MeshRoomCheck {
  id: string;
  roomId: string;
  peerId: string;
  peerIpv4: string;
  port: number;
  expiresAt: string;
  state: 'waiting' | 'testing' | 'finished' | 'expired' | 'stopped' | 'failed';
  peerConfirmed: boolean;
  versionMatches: boolean | null;
  modsMatch: boolean | null;
  broadcastAllowed: boolean;
  broadcastReceived: boolean;
  broadcastDelivered: boolean;
  socketReleased: boolean;
  detail: string | null;
}

export interface MeshRoomCheckStatus {
  check: MeshRoomCheck | null;
  roomExited: boolean;
  exitAddressRemoved: boolean | null;
}

export interface MeshRoomCheckRequest {
  roomId: string;
  peerId: string;
  port: number;
  mode: 'offer' | 'join';
  code: string;
  consent: boolean;
  allowBroadcast: boolean;
  game: string;
  version: string;
  mods: string;
  noMods: boolean;
}

export interface LatencyStats {
  attempts: number;
  received: number;
  medianMs: number | null;
  maxMs: number | null;
}

export interface LatencyReport {
  measuredAt: number;
  timeoutMs: number;
  signaling: LatencyStats;
  route?: TransportKind;
  method?: 'net.ping' | 'net.probe';
  unavailable?: 'scope' | 'unsupported' | 'failed';
  remote?: LatencyStats;
  processing?: LatencyStats;
}

export interface RemoteDiagnosticCheck {
  id: string;
  label: string;
  status: 'ok' | 'warn' | 'fail' | 'info';
  detail: string;
  guide?: string;
  fixId?: string;
  fixLabel?: string;
  fixPayload?: string;
}

export interface RemoteDiagnosticsResponse {
  checks: RemoteDiagnosticCheck[];
  trustPaths: string[];
}

export interface RemoteFixResponse {
  ok: boolean;
  message: string;
  checks?: RemoteDiagnosticCheck[];
}

export interface MeshCheckResult {
  title: string;
  detail: string;
  level: 'Ok' | 'Info' | 'Warn' | 'Fail' | 'ok' | 'info' | 'warn' | 'fail';
  fixId?: string | null;
  fixLabel?: string | null;
  fixPayload?: string | null;
  guide?: string | null;
}

export interface MeshFixResult {
  ok: boolean;
  message: string;
  checks?: MeshCheckResult[];
  settings?: MeshSettingsDto;
}

export interface LocalAgentStatus {
  assistState?: 'offline' | 'disabled' | 'locked' | 'waiting' | 'busy' | 'ready';
  online: boolean;
  mode: 'owned' | 'assist';
  deviceId: string;
  name: string;
  serverUrl: string;
  lastError?: string | null;
  lastCloseCode?: number | null;
  directPort?: number;
  assistCode?: string;
  pin?: string;
  expiresAt?: number;
  activeSessionPinned?: boolean;
  trustedControllers?: TrustedControllerSummary[];
  activeController?: {
    sessionId: string;
    controllerId: string;
    label: string;
    connectedAt: number;
    scopes: PermissionScope[];
  };
  endpoints: DeviceInfo['endpoints'];
  stream: DeviceInfo['stream'];
  recentAudit: AuditEvent[];
}

function getAccessPinHeader(): Record<string, string> {
  if (typeof window === 'undefined') return {};
  const params = new URLSearchParams(window.location.search);
  const pin = params.get('accessPin') || window.localStorage.getItem('nexdesk_access_pin');
  return pin ? { 'X-NexDesk-Pin': pin } : {};
}

async function requestJson<T>(url: string, init?: RequestInit): Promise<T> {
  const res = await fetch(url, {
    signal: !init?.method || init.method === 'GET' ? AbortSignal.timeout(4000) : undefined,
    ...init,
    headers: {
      'content-type': 'application/json',
      ...getAccessPinHeader(),
      ...(init?.headers ?? {}),
    },
  });
  const text = await res.text();
  let data: unknown;
  try {
    data = text ? JSON.parse(text) : {};
  } catch {
    throw new Error(`Invalid JSON (${res.status}): ${text.slice(0, 160)}`);
  }
  if (!res.ok) {
    const rawErr =
      typeof data === 'object' && data && 'error' in data
        ? (data as { error: unknown }).error
        : undefined;
    const errMsg =
      typeof rawErr === 'string'
        ? rawErr
        : rawErr && typeof rawErr === 'object' && 'message' in rawErr
          ? String((rawErr as { message: unknown }).message)
          : `HTTP ${res.status}`;
    throw new Error(errMsg);
  }
  return data as T;
}

export class GatewayApi {
  constructor(private readonly baseUrl = DEFAULT_GATEWAY_URL) {}

  getStatus(): Promise<GatewayStatus> {
    return requestJson(`${this.baseUrl}/api/status`);
  }

  updateConfig(serverUrl: string, ownerToken: string): Promise<GatewayStatus> {
    return requestJson(`${this.baseUrl}/api/config`, {
      method: 'POST',
      body: JSON.stringify({ serverUrl, ownerToken }),
    });
  }

  listDevices(): Promise<{ devices: DeviceInfo[] }> {
    return requestJson(`${this.baseUrl}/api/devices`);
  }

  listSavedHosts(): Promise<{ hosts: SavedHostView[] }> {
    return requestJson(`${this.baseUrl}/api/saved-hosts`);
  }

  removeSavedHost(deviceId: string): Promise<{ ok: boolean }> {
    return requestJson(`${this.baseUrl}/api/saved-hosts/${encodeURIComponent(deviceId)}`, {
      method: 'DELETE',
    });
  }

  connectOwned(deviceId: string, scopes?: PermissionScope[]): Promise<ActiveSessionView> {
    return requestJson(`${this.baseUrl}/api/connect/owned`, {
      method: 'POST',
      body: JSON.stringify({ deviceId, scopes, reuse: true }),
    });
  }

  connectTrusted(deviceId: string, scopes?: PermissionScope[]): Promise<ActiveSessionView> {
    return requestJson(`${this.baseUrl}/api/connect/trusted`, {
      method: 'POST',
      body: JSON.stringify({ deviceId, scopes, reuse: true }),
    });
  }

  connectAssist(assistCode: string, pin: string, scopes?: PermissionScope[]): Promise<ActiveSessionView> {
    return requestJson(`${this.baseUrl}/api/connect/assist`, {
      method: 'POST',
      body: JSON.stringify({ assistCode, pin, scopes }),
    });
  }

  connectQuick(
    payload: { text?: string; assistCode?: string; pin?: string; scopes?: PermissionScope[] },
  ): Promise<ActiveSessionView> {
    return requestJson(`${this.baseUrl}/api/connect/quick`, {
      method: 'POST',
      body: JSON.stringify(payload),
    });
  }

  disconnect(sessionId: string): Promise<{ ok: boolean }> {
    return requestJson(`${this.baseUrl}/api/disconnect`, {
      method: 'POST',
      body: JSON.stringify({ sessionId }),
    });
  }

  openInput(sessionId: string): WebSocket {
    return this.sessionSocket(sessionId, 'input');
  }

  openAudio(sessionId: string): WebSocket {
    return this.sessionSocket(sessionId, 'audio');
  }

  private sessionSocket(sessionId: string, channel: 'input' | 'audio'): WebSocket {
    const url = new URL(`/api/sessions/${encodeURIComponent(sessionId)}/${channel}`, this.baseUrl);
    url.protocol = url.protocol === 'https:' ? 'wss:' : 'ws:';
    const pin = getAccessPinHeader()['X-NexDesk-Pin'];
    if (pin) url.searchParams.set('pin', pin);
    return new WebSocket(url);
  }

  rpc<M extends RpcMethod>(
    sessionId: string,
    method: M,
    params: RpcMethodMap[M]['params'],
    actor = 'human:desktop-ui',
    signal?: AbortSignal,
  ): Promise<RpcMethodMap[M]['result']> {
    return requestJson(`${this.baseUrl}/api/rpc`, {
      method: 'POST',
      body: JSON.stringify({ sessionId, method, params, actor }),
      ...(signal ? { signal } : {}),
    });
  }

  launchStream(
    sessionId: string,
    options: {
      width?: number;
      height?: number;
      fps?: number;
      bitrateKbps?: number;
      chroma444?: boolean;
      hdr?: boolean;
      useVirtualDisplay?: boolean;
      privacyScreen?: boolean;
    },
  ): Promise<{ launched: boolean; command: string; prepare: RpcMethodMap['stream.prepare']['result'] }> {
    return requestJson(`${this.baseUrl}/api/stream/launch`, {
      method: 'POST',
      body: JSON.stringify({ sessionId, ...options }),
    });
  }

  getStreamStatus(sessionId: string): Promise<StreamStatusReport> {
    return requestJson(`${this.baseUrl}/api/stream/status`, {
      method: 'POST',
      body: JSON.stringify({ sessionId }),
    });
  }

  /** 查询本机原生极速窗口组件是否可用以及当前运行中的会话（不包含任何密钥）。 */
  getNativeStreamStatus(): Promise<NativeStreamStatus> {
    return requestJson(`${this.baseUrl}/api/native-stream/status`);
  }

  /** 一键拉起原生极速窗口：自动协商一次性密钥、选最快直连 IP 并启动独立 D3D11 窗口。 */
  launchNativeStream(
    sessionId: string,
    options: NativeStreamLaunchOptions = {},
  ): Promise<NativeStreamLaunchResult> {
    return requestJson(`${this.baseUrl}/api/native-stream/launch`, {
      method: 'POST',
      body: JSON.stringify({ sessionId, ...options }),
    });
  }

  /** 关闭本机原生极速窗口并释放远端 Host。 */
  stopNativeStream(sessionId: string): Promise<{ ok: boolean }> {
    return requestJson(`${this.baseUrl}/api/native-stream/stop`, {
      method: 'POST',
      body: JSON.stringify({ sessionId }),
    });
  }

  bootstrapStream(
    sessionId: string,
    options: { dryRun?: boolean; configureFirewall?: boolean } = { dryRun: true },
  ): Promise<StreamBootstrapResult> {
    return requestJson(`${this.baseUrl}/api/stream/bootstrap`, {
      method: 'POST',
      body: JSON.stringify({ sessionId, ...options }),
    });
  }

  setPrivacyScreen(
    sessionId: string,
    enabled: boolean,
  ): Promise<{ enabled: boolean; method: string; message: string }> {
    return requestJson(`${this.baseUrl}/api/stream/privacy`, {
      method: 'POST',
      body: JSON.stringify({ sessionId, enabled }),
    });
  }

  sendWol(
    sessionId: string,
    mac: string,
    broadcast?: string,
  ): Promise<{ sent: boolean; mac: string; broadcast: string; port: number }> {
    return requestJson(`${this.baseUrl}/api/wol`, {
      method: 'POST',
      body: JSON.stringify({ sessionId, mac, broadcast }),
    });
  }

  getMobileConnectInfo(): Promise<MobileConnectInfo> {
    return requestJson(`${this.baseUrl}/api/mobile/connect-info`);
  }

  getAudit(): Promise<{ events: AuditEvent[] }> {
    return requestJson(`${this.baseUrl}/api/audit`);
  }

  getMcpConfig(): Promise<{ mcpServers: Record<string, unknown>; cliHint: string }> {
    return requestJson(`${this.baseUrl}/api/mcp-config`);
  }

  // ── Local Agent (proxied via Gateway so WebView2 uses a single origin) ──
  getLocalAgentStatus(): Promise<LocalAgentStatus> {
    return requestJson(`${this.baseUrl}/api/agent/status`);
  }

  refreshLocalAssist(): Promise<{ ok: boolean }> {
    return requestJson(`${this.baseUrl}/api/agent/assist/refresh`, { method: 'POST', body: '{}' });
  }

  setLocalAssistPin(pin?: string): Promise<{ ok: boolean; pin?: string }> {
    return requestJson(`${this.baseUrl}/api/agent/assist/pin`, {
      method: 'POST',
      body: JSON.stringify({ pin }),
    });
  }

  trustCurrentController(): Promise<{ ok: boolean; record?: TrustedControllerSummary }> {
    return requestJson(`${this.baseUrl}/api/agent/trust/current`, { method: 'POST', body: '{}' });
  }

  revokeTrustedController(payload: { trustId?: string; controllerId?: string }): Promise<{ ok: boolean }> {
    return requestJson(`${this.baseUrl}/api/agent/trust/revoke`, {
      method: 'POST',
      body: JSON.stringify(payload),
    });
  }

  revokeActiveAgentSession(): Promise<{ ok: boolean }> {
    return requestJson(`${this.baseUrl}/api/agent/revoke`, { method: 'POST', body: '{}' });
  }

  // ── Embedded Game Mesh (proxied via Gateway -> 127.0.0.1:18795) ──
  getMeshStatus(): Promise<MeshLocalStatus> {
    return requestJson(`${this.baseUrl}/api/mesh/status`);
  }

  createMeshRoom(title: string): Promise<MeshLocalStatus> {
    return requestJson(`${this.baseUrl}/api/mesh/rooms/create`, {
      method: 'POST',
      body: JSON.stringify({ title }),
    });
  }

  joinMeshRoom(code: string): Promise<MeshLocalStatus> {
    return requestJson(`${this.baseUrl}/api/mesh/rooms/join`, {
      method: 'POST',
      body: JSON.stringify({ code }),
    });
  }

  connectMeshRoom(roomId: string): Promise<MeshLocalStatus> {
    return requestJson(`${this.baseUrl}/api/mesh/rooms/connect`, {
      method: 'POST',
      body: JSON.stringify({ roomId }),
    });
  }

  disconnectMeshRoom(): Promise<MeshLocalStatus> {
    return requestJson(`${this.baseUrl}/api/mesh/rooms/disconnect`, {
      method: 'POST',
      body: '{}',
    });
  }

  deleteMeshRoom(roomId: string): Promise<MeshLocalStatus> {
    return requestJson(`${this.baseUrl}/api/mesh/rooms/delete`, {
      method: 'POST',
      body: JSON.stringify({ roomId }),
    });
  }

  getMeshInvite(roomId?: string): Promise<{ inviteCode: string; inviteText: string }> {
    return requestJson(`${this.baseUrl}/api/mesh/rooms/invite`, {
      method: 'POST',
      body: JSON.stringify(roomId ? { roomId } : {}),
    });
  }

  pingMeshPeer(ip: string): Promise<MeshPingResult> {
    return requestJson(`${this.baseUrl}/api/mesh/ping`, {
      method: 'POST',
      body: JSON.stringify({ ip }),
    });
  }

  tuneMeshNetwork(): Promise<{ ok: boolean; message: string }> {
    return requestJson(`${this.baseUrl}/api/mesh/tune`, { method: 'POST', body: '{}' });
  }

  grantMeshFirewall(scope: {
    roomId: string;
    peerId: string;
    peerIpv4: string;
    port: number;
    protocol: 'TCP' | 'UDP';
  }): Promise<{ ok: boolean; message: string }> {
    return requestJson(`${this.baseUrl}/api/mesh/firewall/grant`, {
      method: 'POST',
      body: JSON.stringify(scope),
    });
  }

  removeMeshFirewall(): Promise<{ ok: boolean; message: string }> {
    return requestJson(`${this.baseUrl}/api/mesh/firewall/remove`, { method: 'POST', body: '{}' });
  }

  updateMeshSettings(patch: Partial<MeshSettingsDto>): Promise<{ ok?: boolean; settings?: MeshSettingsDto }> {
    return requestJson(`${this.baseUrl}/api/mesh/settings`, {
      method: 'POST',
      body: JSON.stringify(patch),
    });
  }

  applyRelayPreset(preset: 'official' | 'community' | 'direct'): Promise<{ ok?: boolean; settings?: MeshSettingsDto }> {
    return requestJson(`${this.baseUrl}/api/mesh/relays/preset`, {
      method: 'POST',
      body: JSON.stringify({ preset }),
    });
  }

  getMeshGames(): Promise<{ games: MeshGameGuide[] }> {
    return requestJson(`${this.baseUrl}/api/mesh/games`);
  }

  getMeshRoomCheck(): Promise<MeshRoomCheckStatus> {
    return requestJson(`${this.baseUrl}/api/mesh/room-check`);
  }

  startMeshRoomCheck(request: MeshRoomCheckRequest): Promise<{ check: MeshRoomCheck; pairingCode: string | null }> {
    return requestJson(`${this.baseUrl}/api/mesh/room-check/start`, { method: 'POST', body: JSON.stringify(request) });
  }

  stopMeshRoomCheck(id: string): Promise<MeshRoomCheckStatus> {
    return requestJson(`${this.baseUrl}/api/mesh/room-check/stop`, {
      method: 'POST',
      body: JSON.stringify({ id }),
    });
  }

  runMeshDiagnostics(): Promise<{ checks: MeshCheckResult[] }> {
    return requestJson(`${this.baseUrl}/api/mesh/diagnostics`, { method: 'POST', body: '{}' });
  }

  runMeshDiagnosticFix(fixId: string, payload = ''): Promise<MeshFixResult> {
    return requestJson(`${this.baseUrl}/api/mesh/diagnostics/fix`, {
      method: 'POST',
      body: JSON.stringify({ fixId, payload }),
    });
  }

  getMeshLogs(): Promise<{ lines: string[] }> {
    return requestJson(`${this.baseUrl}/api/mesh/logs`);
  }

  clearMeshLogs(): Promise<{ ok: boolean }> {
    return requestJson(`${this.baseUrl}/api/mesh/logs/clear`, { method: 'POST', body: '{}' });
  }

  downloadMeshEngine(): Promise<{ ok: boolean; started?: boolean }> {
    return requestJson(`${this.baseUrl}/api/mesh/engine/download`, { method: 'POST', body: '{}' });
  }

  launchMeshUi(): Promise<MeshLaunchResult> {
    return requestJson(`${this.baseUrl}/api/mesh/launch`, {
      method: 'POST',
      body: JSON.stringify({}),
    });
  }

  getAccountStatus(): Promise<AccountServerStatus> {
    return requestJson(`${this.baseUrl}/api/account/status`);
  }

  getAccountSecurity(accountId: string): Promise<AccountSecurityView> {
    return requestJson(`${this.baseUrl}/api/account/security?accountId=${encodeURIComponent(accountId)}`);
  }

  generateRecoveryCode(accountId: string, password: string): Promise<{ recoveryCode: string }> {
    return requestJson(`${this.baseUrl}/api/account/recovery-code?accountId=${encodeURIComponent(accountId)}`, {
      method: 'POST', body: JSON.stringify({ password }),
    });
  }

  revokeLoginDevice(accountId: string, deviceId: string): Promise<{ ok: boolean }> {
    return requestJson(`${this.baseUrl}/api/account/devices/revoke?accountId=${encodeURIComponent(accountId)}`, {
      method: 'POST', body: JSON.stringify({ deviceId }),
    });
  }

  resetAccount(username: string, recoveryCode: string, newPassword: string): Promise<{ ok: boolean }> {
    return requestJson(`${this.baseUrl}/api/account/reset`, {
      method: 'POST', body: JSON.stringify({ username, recoveryCode, newPassword }),
    });
  }

  loginAccount(username: string, password: string): Promise<BindingStatus & { ok: boolean; account: AccountInfo }> {
    return requestJson(`${this.baseUrl}/api/account/login`, {
      method: 'POST',
      body: JSON.stringify({ username, password }),
    });
  }

  registerAccount(
    username: string,
    password: string,
    displayName?: string,
  ): Promise<BindingStatus & { ok: boolean; account: AccountInfo }> {
    return requestJson(`${this.baseUrl}/api/account/register`, {
      method: 'POST',
      body: JSON.stringify({ username, password, ...(displayName ? { displayName } : {}) }),
    });
  }

  logoutAccount(): Promise<BindingStatus & { ok: boolean }> {
    return requestJson(`${this.baseUrl}/api/account/logout`, {
      method: 'POST',
      body: '{}',
    });
  }

  measureLatency(gatewayId: string, sessionId: string | undefined, signal: AbortSignal): Promise<LatencyReport> {
    return requestJson(`${this.baseUrl}/api/latency`, {
      method:'POST', body: JSON.stringify({gatewayId, sessionId}), signal,
    });
  }

  runRemoteDiagnostics(): Promise<RemoteDiagnosticsResponse> {
    return requestJson(`${this.baseUrl}/api/remote/diagnostics`, {
      method: 'POST',
      body: '{}',
    });
  }

  runRemoteDiagnosticFix(fixId: string, payload = ''): Promise<RemoteFixResponse> {
    return requestJson(`${this.baseUrl}/api/remote/diagnostics/fix`, {
      method: 'POST',
      body: JSON.stringify({ fixId, payload }),
    });
  }
}
