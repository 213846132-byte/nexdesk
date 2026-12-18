import type {
  AccountInfo,
  AgentMode,
  ArtemisConnectProfile,
  AssistInvite,
  AuditEvent,
  DeviceInfo,
  DisplayInfo,
  NetworkEndpoint,
  PermissionScope,
  StreamBootstrapAction,
  StreamCapabilities,
  StreamStatusReport,
  TrustGrantPayload,
  UiNode,
  WindowInfo,
} from './types.js';
import type { SystemAudioReadResult, SystemAudioStreamParams } from './audio.js';

// ============================================================
// RPC Method Contracts (Control Plane)
// ============================================================

export interface ShellExecParams {
  command: string;
  shell?: 'pwsh' | 'powershell' | 'cmd';
  cwd?: string;
  timeoutMs?: number;
  env?: Record<string, string>;
  allowConfirmBypass?: boolean;
}

export interface ShellExecResult {
  exitCode: number;
  stdout: string;
  stderr: string;
  durationMs: number;
  truncated: boolean;
  shellUsed: string;
}

export interface FsListParams {
  path: string;
  includeHidden?: boolean;
}

export interface FsEntry {
  name: string;
  path: string;
  isDir: boolean;
  size: number;
  mtimeMs: number;
}

export interface FsReadParams {
  path: string;
  encoding?: 'utf8' | 'base64';
  maxBytes?: number;
}

export interface FsReadResult {
  path: string;
  encoding: 'utf8' | 'base64';
  content: string;
  size: number;
  sha256: string;
  truncated: boolean;
}

export interface FsWriteParams {
  path: string;
  content: string;
  encoding?: 'utf8' | 'base64';
  createDirs?: boolean;
  append?: boolean;
}

export interface FsWriteResult {
  path: string;
  bytesWritten: number;
  sha256: string;
}

export interface FsChunkUploadParams {
  path: string;
  offset: number;
  dataBase64: string;
  totalSize: number;
  final: boolean;
  expectedSha256?: string;
  /** Publish a verified .nexdesk-<uuid>.part file without replacing an existing name. */
  publishName?: string;
}

export interface FsChunkDownloadParams {
  path: string;
  offset: number;
  chunkSize?: number;
}

export interface FsChunkDownloadResult {
  path: string;
  offset: number;
  totalSize: number;
  dataBase64: string;
  eof: boolean;
  sha256?: string;
}

export interface ScreenCaptureParams {
  displayIndex?: number;
  format?: 'png' | 'jpeg';
  quality?: number;
  maxWidth?: number;
}

export interface ScreenCaptureResult {
  displayIndex: number;
  width: number;
  height: number;
  mimeType: string;
  base64: string;
}

export interface InputClickParams {
  x: number;
  y: number;
  button?: 'left' | 'right' | 'middle';
  doubleClick?: boolean;
}

export interface InputMoveParams {
  x: number;
  y: number;
}

export interface InputScrollParams {
  deltaY: number;
  deltaX?: number;
  x?: number;
  y?: number;
}

export interface InputTypeParams {
  text: string;
  pressEnter?: boolean;
}

export interface UiSummaryElement {
  index: number;
  text: string;
  description: string;
  resourceId: string;
  controlType: string;
  centerX: number;
  centerY: number;
  bounds: { x: number; y: number; width: number; height: number };
  clickable: boolean;
  editable: boolean;
  scrollable: boolean;
  checked: boolean;
}

export interface UiSummaryResult {
  packageName: string;
  windowTitle: string;
  displayWidth?: number;
  displayHeight?: number;
  nodeCount: number;
  elements: UiSummaryElement[];
  summaryText: string;
}

export interface UiWaitParams {
  text?: string;
  description?: string;
  resourceId?: string;
  packageName?: string;
  exact?: boolean;
  timeoutMs?: number;
  intervalMs?: number;
  maxNodes?: number;
  windowHandle?: string;
}

export interface InputTapTargetParams {
  text?: string;
  description?: string;
  resourceId?: string;
  exact?: boolean;
  index?: number;
  doubleClick?: boolean;
  longPress?: boolean;
  observe?: boolean;
  waitMs?: number;
  maxNodes?: number;
  windowHandle?: string;
}

export interface InputTypeTargetParams {
  text: string;
  targetText?: string;
  description?: string;
  resourceId?: string;
  clear?: boolean;
  pressEnter?: boolean;
  observe?: boolean;
  waitMs?: number;
  maxNodes?: number;
  windowHandle?: string;
}

export interface AppLaunchParams {
  packageName?: string;
  appName?: string;
  observe?: boolean;
  waitMs?: number;
  maxNodes?: number;
}

export interface ActAndObserveAction {
  type: 'click' | 'tap_target' | 'type' | 'type_target' | 'scroll' | 'hotkey' | 'wait' | 'launch_app';
  [key: string]: unknown;
}

export interface ActAndObserveParams {
  actions: ActAndObserveAction[];
  waitMs?: number;
  maxNodes?: number;
  windowHandle?: string;
}

export interface InputHotkeyParams {
  keys: string[];
}

export interface StreamPrepareParams {
  width?: number;
  height?: number;
  fps?: number;
  bitrateKbps?: number;
  chroma444?: boolean;
  hdr?: boolean;
  useVirtualDisplay?: boolean;
  privacyScreen?: boolean;
  clientName?: string;
}

export interface StreamPrepareResult {
  ready: boolean;
  reason?: string;
  stream: StreamCapabilities;
  recommendedEndpoint?: NetworkEndpoint;
  candidates: NetworkEndpoint[];
  moonlightArgs: string[];
  directControlUrl?: string;
  artemisProfile?: ArtemisConnectProfile;
}

export interface StreamBootstrapParams {
  dryRun?: boolean;
  configureFirewall?: boolean;
  ensureVirtualDisplay?: boolean;
}

export interface StreamBootstrapResult {
  dryRun: boolean;
  actions: StreamBootstrapAction[];
  setupCommand: string;
}

export interface PowerWolParams {
  mac: string;
  broadcast?: string;
  port?: number;
}

export interface PowerWolResult {
  sent: boolean;
  mac: string;
  broadcast: string;
  port: number;
}

/** Minimum time between ICE offers in one authorized session. */
export const RTC_OFFER_INTERVAL_MS = 10_000;

export const NXV1_HEADER_BYTES = 17;
export const NXV1_MAX_PAYLOAD_BYTES = 8 * 1024 * 1024;

export function readVideoHeader(data: Uint8Array) {
  if (data.byteLength < NXV1_HEADER_BYTES) return undefined;
  const header = new DataView(data.buffer, data.byteOffset, NXV1_HEADER_BYTES);
  if (header.getUint32(0) !== 0x4e585631) return undefined;
  const payloadLen = header.getUint32(13, true);
  const width = header.getUint16(5, true);
  const height = header.getUint16(7, true);
  if (!width || !height || !payloadLen || payloadLen > NXV1_MAX_PAYLOAD_BYTES) return undefined;
  return { keyFrame: (header.getUint8(4) & 1) !== 0, width, height,
    timestampMs: header.getUint32(9, true), payloadLen };
}

export interface VideoStartParams {
  streamId: string;
  displayIndex?: number;
  fps?: number;
  bitrateKbps?: number;
  maxWidth?: number;
}

export interface VideoStartResult {
  ok: boolean;
  streamId: string;
  codec: 'h264';
  encoder: string;
  width: number;
  height: number;
  fps: number;
}

export type NativeStreamCodec = 'h264' | 'hevc';
export type NativeStreamAudio = 'off' | 'pcm16' | 'adpcm';
export type NativeStreamEncryption = 'gcm' | 'hmac';

export interface NativeStreamStartParams {
  displayIndex?: number;
  fps?: number;
  bitrateKbps?: number;
  codec?: NativeStreamCodec;
  audio?: NativeStreamAudio;
  encryption?: NativeStreamEncryption;
}

export interface NativeStreamStartResult {
  ok: boolean;
  streamId: string;
  udpPort: number;
  udpSessionId: number;
  /** One-time 256-bit session key (64 hex chars). Never log or persist this value. */
  sessionKeyHex: string;
  encryption: NativeStreamEncryption;
  codec: NativeStreamCodec;
  audio: NativeStreamAudio;
  allowInput: boolean;
  endpoints: NetworkEndpoint[];
}

export interface NativeStreamStopParams {
  streamId?: string;
}

export interface NativeStreamStopResult {
  ok: boolean;
}

export type DesktopInputEvent =
  | { kind: 'move'; x: number; y: number }
  | { kind: 'move_rel'; dx: number; dy: number }
  | { kind: 'button'; button: 'left' | 'right' | 'middle' | 'x1' | 'x2'; down: boolean; x?: number; y?: number }
  | { kind: 'key'; scan: number; down: boolean; repeat?: boolean }
  | { kind: 'keepalive' | 'release' | 'probe' };

export function isDesktopInputEvent(value: unknown): value is DesktopInputEvent {
  if (!value || typeof value !== 'object') return false;
  const e = value as Record<string, unknown>;
  const int32 = (n: unknown): n is number => typeof n === 'number' && Number.isInteger(n) &&
    n >= -2147483648 && n <= 2147483647;
  const coords = () => int32(e.x) && int32(e.y);
  switch (e.kind) {
    case 'move': return coords();
    case 'move_rel': return int32(e.dx) && int32(e.dy) && Math.abs(e.dx) <= 4096 && Math.abs(e.dy) <= 4096;
    case 'button': return typeof e.button === 'string' && ['left','right','middle','x1','x2'].includes(e.button) &&
      typeof e.down === 'boolean' && ((e.x === undefined && e.y === undefined) || coords());
    case 'key': return int32(e.scan) && e.scan > 0 && e.scan <= 0x17f && (e.scan & 255) > 0 &&
      (e.scan & 255) <= 0x7f && typeof e.down === 'boolean' &&
      (e.repeat === undefined || typeof e.repeat === 'boolean');
    case 'probe': case 'release': case 'keepalive': return true;
    default: return false;
  }
}

export interface RpcMethodMap {
  'audio.status': { params: Record<string, never>; result: { available: boolean } };
  'audio.start': { params: { sampleRate?: 48000 }; result: SystemAudioStreamParams };
  'audio.read': { params: SystemAudioStreamParams; result: SystemAudioReadResult };
  'audio.stop': { params: SystemAudioStreamParams; result: { stopped: boolean } };
  'net.ping': { params: Record<string, never>; result: { ok: true } };
  'input.state': { params: { events: DesktopInputEvent[] }; result: { ok: true; capabilities?: { relativeMove: boolean; xButtons: boolean } } };
  'video.start': { params: VideoStartParams; result: VideoStartResult };
  'video.stop': { params: { streamId?: string }; result: { ok: boolean } };
  'video.keyframe': { params: { streamId?: string }; result: { ok: boolean } };
  'nativeStream.start': { params: NativeStreamStartParams; result: NativeStreamStartResult };
  'nativeStream.stop': { params: NativeStreamStopParams; result: NativeStreamStopResult };
  'sys.info': {
    params: Record<string, never> | undefined;
    result: {
      device: DeviceInfo;
      uptimeSec: number;
      cpuModel: string;
      cpuCores: number;
      totalMemMb: number;
      freeMemMb: number;
      displays: DisplayInfo[];
    };
  };
  'shell.exec': {
    params: ShellExecParams;
    result: ShellExecResult;
  };
  'fs.list': {
    params: FsListParams;
    result: { path: string; entries: FsEntry[] };
  };
  'fs.read': {
    params: FsReadParams;
    result: FsReadResult;
  };
  'fs.write': {
    params: FsWriteParams;
    result: FsWriteResult;
  };
  'fs.mkdir': {
    params: { path: string };
    result: { path: string; created: boolean };
  };
  'fs.delete': {
    params: { path: string; recursive?: boolean };
    result: { path: string; deleted: boolean };
  };
  'fs.upload_chunk': {
    params: FsChunkUploadParams;
    result: { path: string; bytesWritten: number; completed: boolean; sha256?: string };
  };
  'fs.download_chunk': {
    params: FsChunkDownloadParams;
    result: FsChunkDownloadResult;
  };
  'screen.displays': {
    params: Record<string, never> | undefined;
    result: { displays: DisplayInfo[] };
  };
  'screen.capture': {
    params: ScreenCaptureParams;
    result: ScreenCaptureResult;
  };
  'ui.windows': {
    params: Record<string, never> | undefined;
    result: { windows: WindowInfo[] };
  };
  'ui.tree': {
    params: { windowHandle?: string; maxDepth?: number };
    result: { root: UiNode | null };
  };
  'ui.summary': {
    params: { windowHandle?: string; maxNodes?: number };
    result: UiSummaryResult;
  };
  'ui.wait': {
    params: UiWaitParams;
    result: { matched: boolean; elapsedMs: number; matchedElement: UiSummaryElement | null; summary: UiSummaryResult };
  };
  'input.click': {
    params: InputClickParams;
    result: { ok: true };
  };
  'input.move': {
    params: InputMoveParams;
    result: { ok: true };
  };
  'input.scroll': {
    params: InputScrollParams;
    result: { ok: true };
  };
  'input.type': {
    params: InputTypeParams;
    result: { ok: true };
  };
  'input.hotkey': {
    params: InputHotkeyParams;
    result: { ok: true };
  };
  'input.tap_target': {
    params: InputTapTargetParams;
    result: { ok: true; matchedElement: UiSummaryElement; summary?: UiSummaryResult };
  };
  'input.type_target': {
    params: InputTypeTargetParams;
    result: { ok: true; matchedElement: UiSummaryElement; summary?: UiSummaryResult };
  };
  'app.launch': {
    params: AppLaunchParams;
    result: { launched: boolean; packageName: string; appName: string; summary?: UiSummaryResult };
  };
  'act.and_observe': {
    params: ActAndObserveParams;
    result: { ok: boolean; executed: number; results: Array<{ type: string; result: unknown }>; summary: UiSummaryResult };
  };
  'clipboard.get': {
    params: Record<string, never> | undefined;
    result: { text: string };
  };
  'clipboard.set': {
    params: { text: string };
    result: { ok: true };
  };
  'stream.prepare': {
    params: StreamPrepareParams;
    result: StreamPrepareResult;
  };
  'stream.status': {
    params: Record<string, never> | undefined;
    result: StreamStatusReport;
  };
  'stream.bootstrap': {
    params: StreamBootstrapParams;
    result: StreamBootstrapResult;
  };
  'stream.privacy': {
    params: { enabled: boolean };
    result: { enabled: boolean; method: string; message: string };
  };
  'stream.pair_pin': {
    params: { pin: string; clientName?: string };
    result: { paired: boolean; message: string };
  };
  'power.wol': {
    params: PowerWolParams;
    result: PowerWolResult;
  };
  'net.probe': {
    params: Record<string, never> | undefined;
    result: {
      endpoints: NetworkEndpoint[];
      hasPublicIpv6: boolean;
      hasEasyTier: boolean;
      hasTailscale: boolean;
    };
  };
  'audit.recent': {
    params: { limit?: number };
    result: { events: AuditEvent[] };
  };
}

export type RpcMethod = keyof RpcMethodMap;

// ============================================================
// WebSocket Signaling & Tunnel Wire Frames
// ============================================================

export interface RpcRequestFrame<M extends RpcMethod = RpcMethod> {
  type: 'rpc.request';
  requestId: string;
  sessionId: string;
  actor: string;
  method: M;
  params: RpcMethodMap[M]['params'];
}

export interface RpcResponseFrame<M extends RpcMethod = RpcMethod> {
  type: 'rpc.response';
  requestId: string;
  sessionId: string;
  ok: boolean;
  result?: RpcMethodMap[M]['result'];
  error?: {
    code: string;
    message: string;
    riskLevel?: 'confirm' | 'blocked';
  };
  durationMs?: number;
}

export type WireMessage =
  | { type: 'session.routes'; sessionId: string; endpoints: NetworkEndpoint[] }
  | import('./peer.js').PeerSignal
  | { type: 'video.frame'; sessionId: string; seq: number; keyFrame: boolean;
      width: number; height: number; timestampMs: number; dataBase64: string }
  // Handshake & Agent lifecycle
  | {
      type: 'agent.register';
      routeMeasure?: boolean;
      rtc?: boolean;
      deviceId: string;
      name: string;
      hostname: string;
      platform: DeviceInfo['platform'];
      arch: string;
      osVersion: string;
      mode: AgentMode;
      ownerToken?: string;
      endpoints: NetworkEndpoint[];
      macAddresses?: string[];
      stream: StreamCapabilities;
      directControlPort?: number;
      allowAssistCode?: boolean;
      assistPin?: string;
      trustIdentity?: string;
      trustedIds?: string[];
    }
  | {
      type: 'agent.registered';
      deviceId: string;
      assistInvite?: AssistInvite;
      serverTime: number;
    }
  | {
      type: 'agent.heartbeat';
      deviceId: string;
      endpoints?: NetworkEndpoint[];
      stream?: StreamCapabilities;
    }
  | {
      type: 'assist.refresh';
      deviceId: string;
      pin?: string;
      requestId?: string;
    }
  | {
      type: 'assist.invite';
      invite: AssistInvite;
      requestId?: string;
    }
  | {
      type: 'assist.request';
      requestId: string;
      sessionId: string;
      controllerId: string;
      controllerLabel: string;
      requestedScopes: PermissionScope[];
    }
  | {
      type: 'assist.decision';
      requestId: string;
      sessionId: string;
      approved: boolean;
      grantedScopes: PermissionScope[];
      trustController?: boolean;
      trustGrant?: TrustGrantPayload;
      reason?: string;
    }
  | {
      type: 'assist.revoke';
      sessionId: string;
      reason: string;
    }
  | {
      type: 'trust.verify';
      requestId: string;
      controllerId: string;
      controllerLabel: string;
      trustToken: string;
      requestedScopes: PermissionScope[];
    }
  | {
      type: 'trust.verified';
      requestId: string;
      approved: boolean;
      grantedScopes: PermissionScope[];
      reason?: string;
    }
  | (({ type: 'trust.grant_active' } | { type: 'trust.granted' }) & {
      sessionId: string;
      trustGrant: TrustGrantPayload;
    })
  | {
      type: 'trust.revoked';
      controllerId: string;
      trustId: string;
    }
  // Controller lifecycle
  | {
      type: 'controller.hello';
      binaryVideo?: boolean;
      controllerId?: string;
      label: string;
      ownerToken?: string;
    }
  | {
      type: 'controller.auth';
      binaryVideo?: boolean;
      controllerId: string;
      label: string;
      ownerToken?: string;
    }
  | {
      type: 'controller.authed';
      controllerId: string;
      hasOwnerAccess: boolean;
      account?: AccountInfo;
      serverTime: number;
    }
  | {
      type: 'controller.auth.ok';
      controllerId: string;
      hasOwnerAccess: boolean;
      account?: AccountInfo;
      serverTime: number;
    }
  | {
      type: 'devices.list';
      requestId: string;
    }
  | {
      type: 'devices.list.result';
      requestId: string;
      devices: DeviceInfo[];
    }
  | {
      type: 'session.connect_owned';
      requestId: string;
      deviceId: string;
      requestedScopes?: PermissionScope[];
    }
  | {
      type: 'session.connect_assist';
      requestId: string;
      assistCode: string;
      pin: string;
      requestedScopes?: PermissionScope[];
    }
  | {
      type: 'session.connect_trusted';
      requestId: string;
      deviceId: string;
      trustToken: string;
      requestedScopes?: PermissionScope[];
    }
  | {
      type: 'devices.query_trusted';
      requestId: string;
      credentials: Array<{ deviceId: string; trustToken: string }>;
    }
  | {
      type: 'devices.trusted_result';
      requestId: string;
      devices: DeviceInfo[];
    }
  | (({ type: 'session.ready' } | { type: 'session.established' }) & {
      requestId: string;
      sessionId: string;
      device: DeviceInfo;
      grantedScopes: PermissionScope[];
      directControlUrl?: string;
      directEndpoints?: NetworkEndpoint[];
      rtc?: boolean;
      directExpiresAt?: number;
      routeMeasure?: boolean;
      directToken?: string;
      trustGrant?: TrustGrantPayload;
      trusted?: boolean;
    })
  | {
      type: 'session.direct_grant';
      binaryVideo?: boolean;
      sessionId: string;
      controllerId: string;
      controllerLabel: string;
      grantedScopes: PermissionScope[];
      directToken: string;
      expiresAt: number;
      trustedRequestId?: string;
    }
  | {
      type: 'direct.auth';
      sessionId: string;
      directToken: string;
      controllerId: string;
    }
  | {
      type: 'direct.authed';
      sessionId: string;
      ok: boolean;
      message?: string;
    }
  | {
      type: 'session.rejected';
      requestId: string;
      code: string;
      message: string;
    }
  | {
      type: 'session.close';
      sessionId: string;
      reason?: string;
    }
  | {
      type: 'session.closed';
      sessionId: string;
      reason: string;
    }
  // RPC & Notifications
  | RpcRequestFrame
  | RpcResponseFrame
  | {
      type: 'audit.push';
      event: AuditEvent;
    }
  | {
      type: 'error';
      code: string;
      message: string;
      requestId?: string;
    };

// Binary signaling relay: version, one-byte ASCII session ID length, session ID, exact NXV1 packet.
export function parseVideoRelay(data: Uint8Array) {
  const count = data[1];
  if (data[0] !== 1 || !count || count > 128 || data.length < count + 2 + NXV1_HEADER_BYTES) return;
  const sessionId = String.fromCharCode(...data.subarray(2, 2 + count));
  if (!/^[a-zA-Z0-9_-]+$/.test(sessionId)) return;
  const packet = data.subarray(count + 2);
  const header = readVideoHeader(packet);
  if (!header || packet.length !== NXV1_HEADER_BYTES + header.payloadLen) return;
  return { sessionId, packet, header };
}
