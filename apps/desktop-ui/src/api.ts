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
export const DEFAULT_AGENT_API_URL = 'http://127.0.0.1:18794';

export type TransportKind = 'relay' | 'direct-ipv6' | 'direct-lan' | 'direct-mesh';

export interface ActiveSessionView {
  sessionId: string;
  device: DeviceInfo;
  grantedScopes: PermissionScope[];
  directControlUrl?: string;
  connectedAt: number;
  transport?: TransportKind;
  directEndpoint?: string;
  directRttMs?: number;
}

export interface GatewayStatus {
  connectedToSignaling: boolean;
  serverUrl: string;
  hasOwnerAccess: boolean;
  activeSessions: ActiveSessionView[];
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

export interface MeshLocalStatus {
  running: boolean;
  roomTitle?: string;
  networkName?: string;
  deviceName?: string;
  virtualIpv4?: string;
  natType?: string;
  rpcPortal?: string;
  startedAt?: string;
  pid?: number;
  peers: MeshPeerInfo[];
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

export interface LocalAgentStatus {
  online: boolean;
  mode: 'owned' | 'assist';
  deviceId: string;
  name: string;
  serverUrl: string;
  directPort?: number;
  assistCode?: string;
  pin?: string;
  expiresAt?: number;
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
    const errMsg =
      typeof data === 'object' && data && 'error' in data
        ? String((data as { error: unknown }).error)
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

  connectOwned(deviceId: string, scopes?: PermissionScope[]): Promise<ActiveSessionView> {
    return requestJson(`${this.baseUrl}/api/connect/owned`, {
      method: 'POST',
      body: JSON.stringify({ deviceId, scopes }),
    });
  }

  connectAssist(assistCode: string, pin: string, scopes?: PermissionScope[]): Promise<ActiveSessionView> {
    return requestJson(`${this.baseUrl}/api/connect/assist`, {
      method: 'POST',
      body: JSON.stringify({ assistCode, pin, scopes }),
    });
  }

  disconnect(sessionId: string): Promise<{ ok: boolean }> {
    return requestJson(`${this.baseUrl}/api/disconnect`, {
      method: 'POST',
      body: JSON.stringify({ sessionId }),
    });
  }

  rpc<M extends RpcMethod>(
    sessionId: string,
    method: M,
    params: RpcMethodMap[M]['params'],
    actor = 'human:desktop-ui',
  ): Promise<RpcMethodMap[M]['result']> {
    return requestJson(`${this.baseUrl}/api/rpc`, {
      method: 'POST',
      body: JSON.stringify({ sessionId, method, params, actor }),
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

  getMeshStatus(): Promise<MeshLocalStatus> {
    return requestJson(`${this.baseUrl}/api/mesh/status`);
  }

  launchMeshUi(): Promise<MeshLaunchResult> {
    return requestJson(`${this.baseUrl}/api/mesh/launch`, {
      method: 'POST',
      body: JSON.stringify({}),
    });
  }
}

export class LocalAgentApi {
  constructor(private readonly baseUrl = DEFAULT_AGENT_API_URL) {}

  getStatus(): Promise<LocalAgentStatus> {
    return requestJson(`${this.baseUrl}/api/agent/status`);
  }

  refreshAssist(): Promise<{ ok: boolean }> {
    return requestJson(`${this.baseUrl}/api/agent/assist/refresh`, { method: 'POST' });
  }

  revoke(): Promise<{ ok: boolean }> {
    return requestJson(`${this.baseUrl}/api/agent/revoke`, { method: 'POST' });
  }
}
