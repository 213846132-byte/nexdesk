import { spawn, type ChildProcess } from 'node:child_process';
import crypto from 'node:crypto';
import fs from 'node:fs';
import net from 'node:net';
import path from 'node:path';
import readline from 'node:readline';
import { fileURLToPath } from 'node:url';

import type {
  NativeStreamAudio,
  NativeStreamCodec,
  NativeStreamEncryption,
  NativeStreamStartParams,
  NativeStreamStartResult,
  NetworkEndpoint,
  PermissionScope,
} from '@nexdesk/protocol';

import { RpcError } from './rpc.js';

/** Environment variable used to hand the one-time session key to the native host process. */
export const NATIVE_STREAM_KEY_ENV = 'NEXDESK_NATIVE_STREAM_KEY';

export const NATIVE_STREAM_DEFAULT_FPS = 60;
export const NATIVE_STREAM_MIN_FPS = 1;
export const NATIVE_STREAM_MAX_FPS = 144;
export const NATIVE_STREAM_DEFAULT_BITRATE_KBPS = 12_000;
export const NATIVE_STREAM_MIN_BITRATE_KBPS = 500;
export const NATIVE_STREAM_MAX_BITRATE_KBPS = 100_000;
export const NATIVE_STREAM_READY_TIMEOUT_MS = 8_000;
export const NATIVE_STREAM_STOP_GRACE_MS = 1_500;

const HOST_RELATIVE_SUFFIX = ['native', 'NexDesk.Stream.Host', 'bin'];
const HOST_EXE = 'NexDesk.Stream.Host.exe';
const BRIDGE_RELATIVE_SUFFIX = ['native', 'NexDesk.WinBridge', 'bin'];

/** Clearly virtual / non-routable adapters that must not be advertised as direct media targets. */
const VIRTUAL_ADAPTER_PATTERN = /(vethernet|hyper-v|wsl|teredo|isatap|virtualbox|vmware|vmnet|docker|loopback|bluetooth|npcap|wi-fi direct|hosted network|pseudo-interface|蓝牙)/i;

export type NativeStreamSpawn = (
  command: string,
  args: readonly string[],
  options: { env: NodeJS.ProcessEnv; windowsHide: boolean; stdio: ['pipe', 'pipe', 'pipe'] },
) => ChildProcess;

export interface NativeHostResolutionOptions {
  env?: NodeJS.ProcessEnv;
  repoRoot?: string;
  bridgeExecutablePath?: string;
  explicitPath?: string;
}

function isFile(candidate: string | undefined): candidate is string {
  if (!candidate) {
    return false;
  }
  try {
    return fs.statSync(candidate).isFile();
  } catch {
    return false;
  }
}

function defaultRepoRoot(): string {
  const moduleDir = path.dirname(fileURLToPath(import.meta.url));
  // dist (or src) -> agent -> apps -> repo root
  return path.resolve(moduleDir, '..', '..', '..');
}

function hostBuildCandidates(repoRoot: string): string[] {
  return ['Release', 'Debug'].map((configuration) =>
    path.join(repoRoot, ...HOST_RELATIVE_SUFFIX, configuration, 'net6.0-windows', HOST_EXE),
  );
}

function resolveBridgePath(env: NodeJS.ProcessEnv, repoRoot: string): string | undefined {
  const explicit = env['NEXDESK_WINBRIDGE_PATH'];
  if (isFile(explicit)) {
    return explicit;
  }
  const candidates: string[] = [];
  for (const configuration of ['Release', 'Debug']) {
    candidates.push(path.join(repoRoot, ...BRIDGE_RELATIVE_SUFFIX, configuration, 'net6.0-windows', 'NexDesk.WinBridge.exe'));
  }
  for (const configuration of ['Release', 'Debug']) {
    candidates.push(path.join(process.cwd(), ...BRIDGE_RELATIVE_SUFFIX, configuration, 'net6.0-windows', 'NexDesk.WinBridge.exe'));
  }
  return candidates.find(isFile);
}

/**
 * Locate `NexDesk.Stream.Host.exe` in the documented order:
 * 1. explicit path (tests)
 * 2. `NEXDESK_STREAM_HOST_PATH`
 * 3. same directory as the resolved `NexDesk.WinBridge.exe`
 * 4. repository `native/NexDesk.Stream.Host/bin/Release/net6.0-windows`
 * 5. repository `native/NexDesk.Stream.Host/bin/Debug/net6.0-windows`
 */
export function resolveNativeHostExecutable(options: NativeHostResolutionOptions = {}): string | undefined {
  const env = options.env ?? process.env;
  const repoRoot = options.repoRoot ?? defaultRepoRoot();
  const bridgePath = options.bridgeExecutablePath ?? resolveBridgePath(env, repoRoot);
  const candidates: Array<string | undefined> = [
    options.explicitPath,
    env['NEXDESK_STREAM_HOST_PATH'],
    bridgePath ? path.join(path.dirname(bridgePath), HOST_EXE) : undefined,
    ...hostBuildCandidates(repoRoot),
  ];
  for (const candidate of candidates) {
    if (isFile(candidate)) {
      return candidate;
    }
  }
  return undefined;
}

/** True for IPv6 literals inside fe80::/10 (link-local: first hextet 0xfe80..0xfebf). */
function isIpv6LinkLocal(host: string): boolean {
  if (net.isIP(host) !== 6) {
    return false;
  }
  const colon = host.indexOf(':');
  if (colon <= 0) {
    return false;
  }
  const firstHextet = Number.parseInt(host.slice(0, colon), 16);
  return Number.isFinite(firstHextet) && firstHextet >= 0xfe80 && firstHextet <= 0xfebf;
}

function isUsableHost(host: string): boolean {
  if (!host || host.length > 255 || /[\s%]/.test(host)) {
    return false;
  }
  const lower = host.toLowerCase();
  if (lower === '::1' || lower === '::' || lower === '0.0.0.0' || lower.startsWith('127.') ||
      lower.startsWith('169.254.') || isIpv6LinkLocal(lower) || lower.startsWith('ff')) {
    return false;
  }
  return /^[0-9a-f:.]+$/i.test(lower);
}

/**
 * Keep only direct-usable addresses from the agent's probed endpoints, drop obvious virtual
 * adapters / relay placeholders, rewrite the port to the host's actual UDP port and sort by
 * priority (highest first).
 */
export function sanitizeNativeStreamEndpoints(
  endpoints: readonly NetworkEndpoint[] | undefined,
  udpPort: number,
): NetworkEndpoint[] {
  const seen = new Set<string>();
  const result: NetworkEndpoint[] = [];
  for (const endpoint of endpoints ?? []) {
    if (!endpoint || endpoint.kind === 'relay') {
      continue;
    }
    const host = typeof endpoint.host === 'string' ? endpoint.host.trim() : '';
    if (!isUsableHost(host)) {
      continue;
    }
    if (endpoint.interfaceName && VIRTUAL_ADAPTER_PATTERN.test(endpoint.interfaceName)) {
      continue;
    }
    const key = host.toLowerCase();
    if (seen.has(key)) {
      continue;
    }
    seen.add(key);
    result.push({ ...endpoint, host, port: udpPort });
  }
  result.sort((a, b) => (b.priority - a.priority) || a.host.localeCompare(b.host));
  return result;
}

function integerOption(
  value: unknown,
  label: string,
  fallback: number,
  min: number,
  max: number,
): number {
  if (value === undefined || value === null) {
    return fallback;
  }
  if (typeof value !== 'number' || !Number.isInteger(value) || value < min || value > max) {
    throw new RpcError('invalid_params', `nativeStream ${label} 必须是 ${min}..${max} 的整数`);
  }
  return value;
}

function enumOption<T extends string>(
  value: unknown,
  label: string,
  allowed: readonly T[],
  fallback: T,
): T {
  if (value === undefined || value === null) {
    return fallback;
  }
  if (typeof value !== 'string' || !(allowed as readonly string[]).includes(value)) {
    throw new RpcError('invalid_params', `nativeStream ${label} 必须是 ${allowed.join(' / ')}`);
  }
  return value as T;
}

function isExited(child: ChildProcess): boolean {
  return child.exitCode !== null || child.signalCode !== null;
}

function killChildTree(child: ChildProcess): void {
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
    child.kill();
  } catch {
    // Already exited.
  }
}

function waitForExit(child: ChildProcess, exited: Promise<void>, timeoutMs: number): Promise<boolean> {
  if (isExited(child)) {
    return Promise.resolve(true);
  }
  return new Promise<boolean>((resolve) => {
    let settled = false;
    const timer = setTimeout(() => {
      if (settled) return;
      settled = true;
      resolve(false);
    }, timeoutMs);
    void exited.then(() => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      resolve(true);
    });
  });
}

function redactSecret(text: string, secret: string): string {
  if (!text || !secret) {
    return text;
  }
  return text.replace(new RegExp(secret, 'gi'), '<redacted>');
}

interface ManagedNativeHost {
  sessionId: string;
  streamId: string;
  child: ChildProcess;
  exited: Promise<void>;
  stopping: boolean;
}

export interface NativeStreamManagerOptions {
  /** Override executable lookup (tests). */
  resolveExecutable?: () => string | undefined;
  /** Override child spawning (tests). */
  spawnProcess?: NativeStreamSpawn;
  /** Environment used for spawning (tests). */
  env?: NodeJS.ProcessEnv;
  /** Current agent endpoints provider. */
  getEndpoints?: () => readonly NetworkEndpoint[];
  /** Startup ready-line timeout, default 8000 ms. */
  readyTimeoutMs?: number;
  /** Graceful stdin stop wait before force-killing the tree, default 1500 ms. */
  stopGraceMs?: number;
  /** Clock for bookkeeping (tests). */
  now?: () => number;
  /** Optional diagnostic sink; never receives key material. */
  logger?: (message: string) => void;
}

/**
 * Owns at most one native `NexDesk.Stream.Host.exe` process per agent session.
 *
 * Security invariants:
 * - The one-time 256-bit key is passed only through the child environment
 *   (`NEXDESK_NATIVE_STREAM_KEY`) and is never placed on the command line, logged or audited.
 * - Only the RPC result carries `sessionKeyHex` back to the authorized controller.
 */
export class NativeStreamManager {
  private readonly hosts = new Map<string, ManagedNativeHost>();
  private readonly operations = new Map<string, Promise<unknown>>();
  private readonly options: NativeStreamManagerOptions;

  constructor(options: NativeStreamManagerOptions = {}) {
    this.options = options;
  }

  activeStreamIds(): Map<string, string> {
    const snapshot = new Map<string, string>();
    for (const [sessionId, host] of this.hosts) {
      snapshot.set(sessionId, host.streamId);
    }
    return snapshot;
  }

  start(
    sessionId: string,
    params: NativeStreamStartParams,
    grantedScopes: readonly PermissionScope[],
    isAi = false,
  ): Promise<NativeStreamStartResult> {
    return this.serialize(sessionId, () => this.startInternal(sessionId, params, grantedScopes, isAi));
  }

  stop(sessionId: string, streamId?: string): Promise<void> {
    return this.serialize(sessionId, () => this.stopInternal(sessionId, streamId));
  }

  async stopAll(): Promise<void> {
    const sessionIds = [...new Set([...this.hosts.keys(), ...this.operations.keys()])];
    await Promise.allSettled(sessionIds.map((sessionId) => this.stop(sessionId)));
  }

  private serialize<T>(key: string, operation: () => Promise<T>): Promise<T> {
    const previous = this.operations.get(key) ?? Promise.resolve();
    const next = previous.catch(() => undefined).then(operation);
    const tracked = next.catch(() => undefined);
    this.operations.set(key, tracked);
    void tracked.finally(() => {
      if (this.operations.get(key) === tracked) {
        this.operations.delete(key);
      }
    });
    return next;
  }

  private async startInternal(
    sessionId: string,
    params: NativeStreamStartParams,
    grantedScopes: readonly PermissionScope[],
    isAi: boolean,
  ): Promise<NativeStreamStartResult> {
    // Always tear down this session's previous host before starting a replacement.
    await this.stopInternal(sessionId);

    const displayIndex = integerOption(params.displayIndex, 'displayIndex', 0, 0, 63);
    const fps = integerOption(params.fps, 'fps', NATIVE_STREAM_DEFAULT_FPS, NATIVE_STREAM_MIN_FPS, NATIVE_STREAM_MAX_FPS);
    const bitrateKbps = integerOption(
      params.bitrateKbps,
      'bitrateKbps',
      NATIVE_STREAM_DEFAULT_BITRATE_KBPS,
      NATIVE_STREAM_MIN_BITRATE_KBPS,
      NATIVE_STREAM_MAX_BITRATE_KBPS,
    );
    const codec: NativeStreamCodec = enumOption(params.codec, 'codec', ['h264', 'hevc'] as const, 'hevc');
    const audio: NativeStreamAudio = enumOption(params.audio, 'audio', ['off', 'pcm16', 'adpcm'] as const, 'pcm16');
    const encryption: NativeStreamEncryption = enumOption(params.encryption, 'encryption', ['gcm', 'hmac'] as const, 'gcm');
    // AI actors need the explicit ai_automation gate (in addition to input_control) before the
    // out-of-band UDP Ch1 input channel is enabled; otherwise nativeStream.start would bypass the
    // standard AI scope policy because REQUIRED_SCOPE_BY_METHOD only asks for view_screen.
    const allowInput = grantedScopes.includes('input_control') && (!isAi || grantedScopes.includes('ai_automation'));

    const executable = this.options.resolveExecutable
      ? this.options.resolveExecutable()
      : resolveNativeHostExecutable({ env: this.options.env });
    if (!executable) {
      throw new RpcError(
        'native_stream_unavailable',
        '被控端未找到 NexDesk.Stream.Host.exe，请先构建原生串流组件或设置 NEXDESK_STREAM_HOST_PATH。',
      );
    }

    // Fresh one-time 256-bit key and non-zero UDP session id for every start request.
    const sessionKeyHex = crypto.randomBytes(32).toString('hex');
    const generatedSessionId = crypto.randomBytes(4).readUInt32LE(0) || 1;
    const streamId = crypto.randomUUID();
    const args = [
      '--port', '0',
      '--session-id', String(generatedSessionId),
      '--session-key-env', NATIVE_STREAM_KEY_ENV,
      '--display', String(displayIndex),
      '--fps', String(fps),
      '--bitrate-kbps', String(bitrateKbps),
      '--codec', codec,
      '--audio', audio,
      '--encryption', encryption,
      '--allow-input', allowInput ? 'true' : 'false',
    ];
    const spawnProcess = this.options.spawnProcess ?? ((command, commandArgs, options) => spawn(command, commandArgs, options));
    const child = spawnProcess(executable, args, {
      env: { ...(this.options.env ?? process.env), [NATIVE_STREAM_KEY_ENV]: sessionKeyHex },
      windowsHide: true,
      stdio: ['pipe', 'pipe', 'pipe'],
    });

    let resolveExited!: () => void;
    const exited = new Promise<void>((resolve) => {
      resolveExited = resolve;
    });
    let exitRecorded = false;
    const recordExit = (): void => {
      if (exitRecorded) return;
      exitRecorded = true;
      resolveExited();
    };
    child.once('exit', recordExit);
    child.once('close', recordExit);
    child.once('error', recordExit);
    child.stdin?.on('error', () => {
      // The host may close stdin while shutting down; exit/close handlers own cleanup.
    });

    try {
      const readyInfo = await this.waitForReady(child, exited, sessionKeyHex);
      const actualPort = readyInfo.port;
      const actualCodec = readyInfo.codec;
      const actualAudio = readyInfo.audio;
      const actualEncryption = readyInfo.encryption;
      // The host can only narrow input, never enable it when the controller asked for read-only.
      const actualAllowInput = allowInput && (readyInfo.allowInput ?? allowInput);

      const entry: ManagedNativeHost = {
        sessionId,
        streamId,
        child,
        exited,
        stopping: false,
      };
      this.hosts.set(sessionId, entry);
      child.once('exit', () => {
        if (this.hosts.get(sessionId) === entry) {
          this.hosts.delete(sessionId);
        }
      });

      const endpoints = sanitizeNativeStreamEndpoints(this.options.getEndpoints?.() ?? [], actualPort);
      return {
        ok: true,
        streamId,
        udpPort: actualPort,
        udpSessionId: generatedSessionId,
        sessionKeyHex,
        encryption: actualEncryption,
        codec: actualCodec,
        audio: actualAudio,
        allowInput: actualAllowInput,
        endpoints,
      };
    } catch (error) {
      // Never leave a half-started host behind; error text is always redacted.
      await this.stopChild(child, exited);
      if (error instanceof RpcError) {
        throw error;
      }
      const message = redactSecret(error instanceof Error ? error.message : String(error), sessionKeyHex);
      throw new RpcError('native_stream_failed', `原生串流宿主启动失败：${message}`);
    }
  }

  private waitForReady(
    child: ChildProcess,
    exited: Promise<void>,
    sessionKeyHex: string,
  ): Promise<{
    port: number;
    codec: NativeStreamCodec;
    audio: NativeStreamAudio;
    encryption: NativeStreamEncryption;
    allowInput?: boolean;
  }> {
    const timeoutMs = this.options.readyTimeoutMs ?? NATIVE_STREAM_READY_TIMEOUT_MS;
    return new Promise((resolve, reject) => {
      let settled = false;
      let stderr = '';
      const finish = (error: RpcError | undefined, value?: {
        port: number;
        codec: NativeStreamCodec;
        audio: NativeStreamAudio;
        encryption: NativeStreamEncryption;
        allowInput?: boolean;
      }): void => {
        if (settled) return;
        settled = true;
        clearTimeout(timer);
        lines?.close();
        if (error) {
          reject(error);
        } else {
          resolve(value!);
        }
      };
      const timer = setTimeout(() => {
        finish(new RpcError('native_stream_timeout', `原生串流宿主启动超时（${Math.round(timeoutMs / 1000 * 10) / 10} 秒）`));
      }, timeoutMs);

      let lines: readline.Interface | undefined;
      if (child.stdout) {
        lines = readline.createInterface({ input: child.stdout });
        lines.on('line', (line) => {
          if (settled) return;
          let info: Record<string, unknown>;
          try {
            const parsed: unknown = JSON.parse(line);
            if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) return;
            info = parsed as Record<string, unknown>;
          } catch {
            return; // Tolerate incidental non-JSON log lines.
          }
          if (info['ok'] !== true) {
            const detail = typeof info['error'] === 'string' ? redactSecret(info['error'], sessionKeyHex) : '';
            finish(new RpcError('native_stream_failed', `原生串流宿主拒绝启动${detail ? `：${detail}` : ''}`));
            return;
          }
          const port = info['port'];
          const rawCodec = info['codec'];
          const rawAudio = info['audio'];
          const rawEncryption = info['encryption'];
          const codec: NativeStreamCodec | undefined = rawCodec === 'h264' || rawCodec === 'hevc' ? rawCodec : undefined;
          const audio: NativeStreamAudio | undefined =
            rawAudio === 'off' || rawAudio === 'pcm16' || rawAudio === 'adpcm' ? rawAudio : undefined;
          const encryption: NativeStreamEncryption | undefined =
            rawEncryption === 'gcm' || rawEncryption === 'hmac' ? rawEncryption : undefined;
          if (typeof port !== 'number' || !Number.isInteger(port) || port < 1 || port > 65_535 ||
              !codec || !audio || !encryption) {
            finish(new RpcError('native_stream_failed', '原生串流宿主返回了无效的就绪信息'));
            return;
          }
          finish(undefined, {
            port,
            codec,
            audio,
            encryption,
            ...(typeof info['allowInput'] === 'boolean' ? { allowInput: info['allowInput'] } : {}),
          });
        });
      }
      child.stderr?.setEncoding('utf8');
      child.stderr?.on('data', (chunk: string) => {
        stderr = (stderr + chunk).slice(-4000);
      });
      child.once('error', (error: Error) => {
        finish(new RpcError('native_stream_failed', `启动原生串流宿主失败：${redactSecret(error.message, sessionKeyHex)}`));
      });
      void exited.then(() => {
        if (settled) return;
        const code = child.exitCode;
        const detail = redactSecret(stderr.trim().slice(-400), sessionKeyHex);
        finish(new RpcError('native_stream_failed', `原生串流宿主提前退出（退出码 ${code ?? 'unknown'}）${detail ? `：${detail}` : ''}`));
      });
    });
  }

  private async stopInternal(sessionId: string, streamId?: string): Promise<void> {
    const entry = this.hosts.get(sessionId);
    if (!entry) {
      return;
    }
    if (streamId !== undefined && entry.streamId !== streamId) {
      return;
    }
    this.hosts.delete(sessionId);
    await this.stopChild(entry.child, entry.exited);
  }

  private async stopChild(child: ChildProcess, exited: Promise<void>): Promise<void> {
    if (isExited(child)) {
      return;
    }
    try {
      if (child.stdin && !child.stdin.destroyed) {
        child.stdin.write('stop\n');
        child.stdin.end();
      }
    } catch {
      // Stdin may already be closed; fall through to waiting/killing.
    }
    const graceMs = this.options.stopGraceMs ?? NATIVE_STREAM_STOP_GRACE_MS;
    const graceful = await waitForExit(child, exited, graceMs);
    if (graceful) {
      return;
    }
    killChildTree(child);
    const killed = await waitForExit(child, exited, 1_500);
    if (!killed) {
      this.options.logger?.('原生串流宿主未在强制终止后及时退出');
    }
  }
}
