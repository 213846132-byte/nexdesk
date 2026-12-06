import type { AuditEvent, DeviceInfo, PermissionScope, RpcMethod, RpcMethodMap } from '@nexdesk/protocol';

export const DEFAULT_GATEWAY_URL = 'http://127.0.0.1:18792';
export const DEFAULT_AGENT_API_URL = 'http://127.0.0.1:18794';

export interface ActiveSessionView {
  sessionId: string;
  device: DeviceInfo;
  grantedScopes: PermissionScope[];
  directControlUrl?: string;
  connectedAt: number;
}

export interface GatewayStatus {
  connectedToSignaling: boolean;
  serverUrl: string;
  hasOwnerAccess: boolean;
  activeSessions: ActiveSessionView[];
}

export interface LocalAgentStatus {
  online: boolean;
  mode: 'owned' | 'assist';
  deviceId: string;
  name: string;
  serverUrl: string;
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

async function requestJson<T>(url: string, init?: RequestInit): Promise<T> {
  const res = await fetch(url, {
    ...init,
    headers: {
      'content-type': 'application/json',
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

  getAudit(): Promise<{ events: AuditEvent[] }> {
    return requestJson(`${this.baseUrl}/api/audit`);
  }

  getMcpConfig(): Promise<{ mcpServers: Record<string, unknown>; cliHint: string }> {
    return requestJson(`${this.baseUrl}/api/mcp-config`);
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
