export type AgentMode = 'owned' | 'assist';

export type PermissionScope =
  | 'view_screen'
  | 'input_control'
  | 'file_transfer'
  | 'shell_exec'
  | 'ai_automation';

export const ALL_PERMISSION_SCOPES: readonly PermissionScope[] = [
  'view_screen',
  'input_control',
  'file_transfer',
  'shell_exec',
  'ai_automation',
] as const;

export const DEFAULT_ASSIST_SCOPES: readonly PermissionScope[] = [
  'view_screen',
  'input_control',
  'file_transfer',
  'shell_exec',
  'ai_automation',
] as const;

export type EndpointKind = 'ipv6' | 'ipv4_lan' | 'easytier' | 'tailscale' | 'relay';

export interface NetworkEndpoint {
  kind: EndpointKind;
  host: string;
  port: number;
  priority: number;
  interfaceName?: string;
  rttMs?: number;
}

export interface StreamCapabilities {
  apolloInstalled: boolean;
  apolloRunning: boolean;
  apolloPort: number;
  virtualDisplayAvailable: boolean;
  codecs: string[];
  maxFps: number;
  supports444: boolean;
  supportsHdr: boolean;
  moonlightPath?: string;
  apolloWebUrl?: string;
  easyTierInstalled?: boolean;
  easyTierRunning?: boolean;
  privacyScreenActive?: boolean;
}

export interface StreamBootstrapAction {
  id: string;
  title: string;
  status: 'ok' | 'missing' | 'applied' | 'skipped' | 'error';
  detail: string;
  commandHint?: string;
}

export interface StreamStatusReport {
  stream: StreamCapabilities;
  endpoints: NetworkEndpoint[];
  displays: DisplayInfo[];
  firewallReady: boolean;
  recommendations: string[];
}

export interface ArtemisConnectProfile {
  host: string;
  port: number;
  endpointKind: EndpointKind;
  width: number;
  height: number;
  fps: number;
  bitrateKbps: number;
  chroma444: boolean;
  hdr: boolean;
  useVirtualDisplay: boolean;
  appName: string;
  deepLink: string;
}

export interface ActiveControllerSummary {
  sessionId: string;
  controllerId: string;
  label: string;
  connectedAt: number;
  scopes: PermissionScope[];
}

export interface TrustedControllerSummary {
  trustId: string;
  controllerId: string;
  controllerLabel: string;
  scopes: PermissionScope[];
  grantedAt: number;
  lastUsedAt?: number;
}

export interface TrustGrantPayload {
  trustId: string;
  trustToken: string;
  deviceId: string;
  deviceName: string;
  hostname: string;
  scopes: PermissionScope[];
  grantedAt: number;
}

export interface SavedHostRecord {
  deviceId: string;
  name: string;
  hostname: string;
  trustId: string;
  trustToken: string;
  scopes: PermissionScope[];
  pinnedAt: number;
  serverUrl?: string;
}

export interface AccountInfo {
  userId: string;
  username: string;
  displayName: string;
}

export interface DeviceInfo {
  ownerId?: string;
  deviceId: string;
  name: string;
  hostname: string;
  platform: 'win32' | 'android' | 'linux' | 'darwin';
  arch: string;
  osVersion: string;
  mode: AgentMode;
  online: boolean;
  lastSeenAt: number;
  endpoints: NetworkEndpoint[];
  macAddresses?: string[];
  stream: StreamCapabilities;
  assistCode?: string;
  grantedScopes: PermissionScope[];
  activeController?: ActiveControllerSummary;
}

export interface AssistInvite {
  assistCode: string;
  pin: string;
  expiresAt: number;
  deviceId: string;
}

export type RiskLevel = 'safe' | 'confirm' | 'blocked';

export interface AuditEvent {
  id: string;
  timestamp: number;
  deviceId: string;
  sessionId: string;
  actor: string;
  method: string;
  summary: string;
  riskLevel: RiskLevel;
  status: 'ok' | 'denied' | 'error';
  durationMs?: number;
  errorMessage?: string;
}

export interface DisplayInfo {
  index: number;
  name: string;
  primary: boolean;
  x: number;
  y: number;
  width: number;
  height: number;
  refreshRate?: number;
  isVirtual?: boolean;
}

export interface WindowInfo {
  handle: string;
  title: string;
  processName: string;
  pid: number;
  x: number;
  y: number;
  width: number;
  height: number;
  isActive: boolean;
  isMinimized: boolean;
}

export interface UiNode {
  id: string;
  name: string;
  controlType: string;
  automationId?: string;
  className?: string;
  x: number;
  y: number;
  width: number;
  height: number;
  isEnabled: boolean;
  value?: string;
  children?: UiNode[];
}
