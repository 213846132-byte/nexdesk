import { spawn, type ChildProcess } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import readline from 'node:readline';
import { fileURLToPath } from 'node:url';

import {
  ALL_PERMISSION_SCOPES,
  NXV1_HEADER_BYTES,
  readVideoHeader,
  type VideoStartParams,
  type VideoStartResult,
  type DisplayInfo,
  type DesktopInputEvent,
  type InputClickParams,
  type InputHotkeyParams,
  type InputMoveParams,
  type InputScrollParams,
  type InputTypeParams,
  type PermissionScope,
  type ScreenCaptureParams,
  type ScreenCaptureResult,
  type UiNode,
  type WindowInfo,
} from '@nexdesk/protocol';
import { spawnSystemAudio, type SystemAudioProcess, type SystemAudioSink } from './system-audio.js';

export interface AssistDialogRequest {
  controllerLabel: string;
  requestedScopes: PermissionScope[];
  assistCode?: string;
}

export interface AssistDialogResult {
  approved: boolean;
  grantedScopes: PermissionScope[];
  trustController?: boolean;
  reason?: string;
}

export interface StatusBarHandle {
  updateActivity(text: string): void;
  close(): void;
}

/**
 * Native desktop bridge contract. The daemon depends only on this interface so
 * tests (and alternate platforms) can inject a mock implementation.
 */
export interface DesktopBridge {
  displays(): Promise<DisplayInfo[]>;
  screenshot(params: ScreenCaptureParams): Promise<ScreenCaptureResult>;
  windows(): Promise<WindowInfo[]>;
  uiaTree(params: { windowHandle?: string; maxDepth?: number }): Promise<UiNode | null>;
  statefulInput?(sessionId: string, events: DesktopInputEvent[]): Promise<void | { capabilities?: { relativeMove: boolean; xButtons: boolean } }>;
  click(params: InputClickParams): Promise<void>;
  move(params: InputMoveParams): Promise<void>;
  scroll(params: InputScrollParams): Promise<void>;
  type(params: InputTypeParams): Promise<void>;
  hotkey(params: InputHotkeyParams): Promise<void>;
  clipboardGet(): Promise<string>;
  clipboardSet(text: string): Promise<void>;
  showAssistDialog(request: AssistDialogRequest): Promise<AssistDialogResult>;
  startStatusBar(
    controllerLabel: string,
    scopes: PermissionScope[],
    onRevoke: () => void,
  ): StatusBarHandle;
  startVideo?(params: VideoStartParams, onFrame: (packet: Buffer) => void): VideoProcess;
  supportsSystemAudio?(): Promise<boolean>;
  startSystemAudio?(controller: string, sink: SystemAudioSink, owned?: boolean, highRate?: boolean): SystemAudioProcess;
  /** Optional teardown for bridges that keep a warm worker process alive. */
  dispose?(): void;
}

export interface VideoProcess {
  ready: Promise<VideoStartResult>;
  closed: Promise<void>;
  keyframe(): boolean;
  stop(): void;
}

export class WinBridgeUnavailableError extends Error {
  readonly code = 'winbridge_unavailable';

  constructor(message = 'NexDesk.WinBridge.exe 未找到') {
    super(message);
    this.name = 'WinBridgeUnavailableError';
  }
}

const BRIDGE_RELATIVE_RELEASE = path.join(
  'native',
  'NexDesk.WinBridge',
  'bin',
  'Release',
  'net6.0-windows',
  'NexDesk.WinBridge.exe',
);

const BRIDGE_RELATIVE_DEBUG = path.join(
  'native',
  'NexDesk.WinBridge',
  'bin',
  'Debug',
  'net6.0-windows',
  'NexDesk.WinBridge.exe',
);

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

/**
 * Locate the native bridge executable. Resolution order:
 * 1. NEXDESK_WINBRIDGE_PATH
 * 2. repo-relative native/.../Release/net6.0-windows
 * 3. repo-relative native/.../Debug/net6.0-windows
 * 4. the same paths relative to the current working directory
 */
export function resolveBridgeExecutable(explicitPath?: string): string | undefined {
  const moduleDir = path.dirname(fileURLToPath(import.meta.url));
  // dist (or src) -> agent -> apps -> repo root
  const repoRoot = path.resolve(moduleDir, '..', '..', '..');

  const candidates = [
    explicitPath,
    process.env['NEXDESK_WINBRIDGE_PATH'],
    path.join(repoRoot, BRIDGE_RELATIVE_RELEASE),
    path.join(repoRoot, BRIDGE_RELATIVE_DEBUG),
    path.join(process.cwd(), BRIDGE_RELATIVE_RELEASE),
    path.join(process.cwd(), BRIDGE_RELATIVE_DEBUG),
    path.join(process.cwd(), '..', '..', BRIDGE_RELATIVE_RELEASE),
    path.join(process.cwd(), '..', '..', BRIDGE_RELATIVE_DEBUG),
  ];

  for (const candidate of candidates) {
    if (isFile(candidate)) {
      return candidate;
    }
  }
  return undefined;
}

function isPermissionScope(value: unknown): value is PermissionScope {
  return typeof value === 'string' && (ALL_PERMISSION_SCOPES as readonly string[]).includes(value);
}

function pushOption(
  args: string[],
  name: string,
  value: string | number | boolean | undefined,
): void {
  if (value === undefined) {
    return;
  }
  args.push(`--${name}`, String(value));
}

function encodeUtf8Base64(value: string): string {
  return Buffer.from(value, 'utf8').toString('base64');
}

function parseJsonLine(line: string): Record<string, unknown> | undefined {
  const trimmed = line.trim();
  if (!trimmed) {
    return undefined;
  }
  try {
    const parsed = JSON.parse(trimmed) as unknown;
    return parsed && typeof parsed === 'object' ? (parsed as Record<string, unknown>) : undefined;
  } catch {
    return undefined;
  }
}

function unwrapBridgeResult<T>(parsed: unknown): T {
  if (parsed && typeof parsed === 'object' && 'ok' in parsed) {
    const record = parsed as Record<string, unknown>;
    if (record['ok'] === false) {
      const message =
        typeof record['error'] === 'string'
          ? record['error']
          : typeof record['message'] === 'string'
            ? record['message']
            : 'WinBridge returned an error';
      throw new Error(message);
    }
    if ('result' in record) {
      return record['result'] as T;
    }
  }
  return parsed as T;
}

/**
 * Parse the bridge reply. The native process is expected to print one JSON
 * object, but tolerate incidental log lines by falling back to the last
 * parseable line.
 */
function parseBridgeOutput(text: string): unknown {
  try {
    return JSON.parse(text) as unknown;
  } catch {
    // Fall through to line scanning.
  }

  const lines = text
    .split(/\r?\n/)
    .map((line) => line.trim())
    .filter(Boolean);

  for (let index = lines.length - 1; index >= 0; index -= 1) {
    try {
      return JSON.parse(lines[index] as string) as unknown;
    } catch {
      // Keep scanning upwards.
    }
  }

  throw new Error('输出不是合法 JSON');
}

function killProcessTree(child: ChildProcess): void {
  if (!child.pid) {
    return;
  }
  if (process.platform === 'win32') {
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

/** Consume arbitrary stdout chunk boundaries with one allocation per complete packet. */
export function videoPacketReader(onFrame: (packet: Buffer) => void): (chunk: Buffer) => void {
  const header = Buffer.alloc(NXV1_HEADER_BYTES);
  let packet: Buffer | undefined;
  let used = 0;
  return (chunk) => {
    let offset = 0;
    while (offset < chunk.length) {
      const target = packet ?? header;
      const count = Math.min(chunk.length - offset, target.length - used);
      chunk.copy(target, used, offset, offset + count);
      offset += count;
      used += count;
      if (used !== target.length) continue;
      if (!packet) {
        const frame = readVideoHeader(header);
        if (!frame) throw new Error('Invalid NXV1 header from WinBridge');
        packet = Buffer.allocUnsafe(NXV1_HEADER_BYTES + frame.payloadLen);
        header.copy(packet);
      } else {
        const complete = packet;
        packet = undefined;
        used = 0;
        onFrame(complete);
      }
    }
  };
}

function spawnVideo(executable: string, params: VideoStartParams, onFrame: (packet: Buffer) => void): VideoProcess {
  const child = spawn(executable, ['stream-h264',
    '--display', String(params.displayIndex ?? 0), '--fps', String(params.fps ?? 60),
    '--bitrate', String((params.bitrateKbps ?? 6000) * 1000), '--max-width', String(params.maxWidth ?? 0),
  ], { windowsHide: true, stdio: 'pipe' });
  let stopping = false;
  let killTimer: NodeJS.Timeout | undefined;
  const stop = (): void => {
    if (stopping || child.exitCode !== null || child.signalCode !== null) return;
    stopping = true;
    child.stdin.end('stop\n');
    killTimer = setTimeout(() => child.kill(), 750);
    killTimer.unref();
  };
  child.stdin.on('error', () => stop());
  const closed = new Promise<void>((resolve) => child.once('close', () => {
    clearTimeout(killTimer);
    resolve();
  }));
  const ready = new Promise<VideoStartResult>((resolve, reject) => {
    let diagnostic = '';
    const timer = setTimeout(() => { reject(new Error('WinBridge video startup timed out')); stop(); }, 8_000);
    const lines = readline.createInterface({ input: child.stderr });
    lines.on('line', (line) => {
      try {
        const info = JSON.parse(line) as Partial<VideoStartResult> & { error?: unknown };
        if (typeof info.error === 'string') {
          diagnostic = info.error.slice(0, 400);
          return;
        }
        const { encoder, width, height, fps } = info;
        if (info.ok === true && typeof encoder === 'string' && typeof width === 'number' && width > 0 &&
            typeof height === 'number' && height > 0 && typeof fps === 'number' && fps > 0) {
          clearTimeout(timer);
          resolve({ ok: true, streamId: params.streamId, codec: 'h264', encoder, width, height, fps });
          return;
        }
      } catch { /* Save text diagnostics for startup failures. */ }
      if (line.trim()) diagnostic = line.slice(0, 400);
    });
    child.on('error', reject);
    child.once('close', (code) => {
      clearTimeout(timer);
      reject(new Error(diagnostic || 'WinBridge video exited (' + code + ')'));
    });
    const consume = videoPacketReader(onFrame);
    child.stdout.on('data', (chunk: Buffer) => {
      if (stopping) return;
      try { consume(chunk); } catch (error) { reject(error); stop(); }
    });
  });
  return { ready, closed, stop, keyframe: () => {
    if (stopping || !child.stdin.writable || child.stdin.writableLength > 0) return false;
    child.stdin.write('keyframe\n');
    return true;
  } };
}

export interface ProcessDesktopBridgeOptions {
  executablePath?: string;
  defaultTimeoutMs?: number;
}

/**
 * DesktopBridge implementation backed by NexDesk.WinBridge.exe.
 * Every command receives a JSON payload on stdin and replies with one JSON
 * object on stdout.
 */
export class ProcessDesktopBridge implements DesktopBridge {
  startVideo(params: VideoStartParams, onFrame: (packet: Buffer) => void): VideoProcess {
    return spawnVideo(this.executable(), params, onFrame);
  }

  async supportsSystemAudio(): Promise<boolean> {
    if (process.platform !== 'win32') return false;
    const result = await this.invoke<{ available: boolean }>('audio-loopback', ['--probe=true'], 1_500);
    return result.available === true;
  }

  startSystemAudio(controller: string, sink: SystemAudioSink, owned = false, highRate = false): SystemAudioProcess {
    if (process.platform !== 'win32') throw new WinBridgeUnavailableError('系统声音共享仅支持 Windows 被控端。');
    return spawnSystemAudio(this.executable(), controller, sink, owned, highRate);
  }

  private readonly options: ProcessDesktopBridgeOptions;

  constructor(options: ProcessDesktopBridgeOptions = {}) {
    this.options = options;
  }

  private executable(): string {
    const resolved = resolveBridgeExecutable(this.options.executablePath);
    if (!resolved) {
      throw new WinBridgeUnavailableError(
        'NexDesk.WinBridge.exe 未找到。请先构建 native/NexDesk.WinBridge，或设置 NEXDESK_WINBRIDGE_PATH。',
      );
    }
    return resolved;
  }

  private invoke<T>(command: string, args: string[] = [], timeoutMs?: number): Promise<T> {
    let executable: string;
    try {
      executable = this.executable();
    } catch (error) {
      return Promise.reject(error);
    }

    const timeout = timeoutMs ?? this.options.defaultTimeoutMs ?? 30_000;

    return new Promise<T>((resolve, reject) => {
      let settled = false;
      let stdout = '';
      let stderr = '';
      let timer: NodeJS.Timeout | undefined;

      const child = spawn(executable, [command, ...args], {
        windowsHide: true,
        stdio: ['pipe', 'pipe', 'pipe'],
      });

      const finish = (error: Error | undefined, value?: T): void => {
        if (settled) {
          return;
        }
        settled = true;
        if (timer) {
          clearTimeout(timer);
        }
        if (error) {
          reject(error);
        } else {
          resolve(value as T);
        }
      };

      timer = setTimeout(() => {
        killProcessTree(child);
        finish(new Error(`WinBridge 命令 ${command} 超时（${timeout}ms）`));
      }, timeout);
      timer.unref?.();

      child.stdout?.setEncoding('utf8');
      child.stdout?.on('data', (chunk: string) => {
        stdout += chunk;
      });
      child.stderr?.setEncoding('utf8');
      child.stderr?.on('data', (chunk: string) => {
        stderr += chunk;
      });

      child.once('error', (error) => {
        finish(
          error instanceof WinBridgeUnavailableError
            ? error
            : new Error(`启动 WinBridge 失败：${error.message}`),
        );
      });

      child.once('close', (code) => {
        if (code !== 0) {
          const text = stdout.trim();
          let detail = stderr.trim().slice(0, 2_000);

          // WinBridge writes a compact { error, code } JSON document on stdout
          // even for failures. Prefer that over raw stderr.
          if (text) {
            try {
              const parsed = JSON.parse(text) as { error?: unknown; code?: unknown };
              if (parsed && typeof parsed === 'object' && typeof parsed['error'] === 'string') {
                detail = `${parsed['error']}${
                  typeof parsed['code'] === 'string' ? ` (${parsed['code']})` : ''
                }`;
              }
            } catch {
              // Not JSON; keep stderr.
            }
          }

          finish(
            new Error(
              `WinBridge ${command} 退出码 ${code ?? 'unknown'}${detail ? `：${detail}` : ''}`,
            ),
          );
          return;
        }
        const text = stdout.trim();
        if (!text) {
          finish(undefined, {} as T);
          return;
        }
        try {
          const parsed = parseBridgeOutput(text);
          finish(undefined, unwrapBridgeResult<T>(parsed));
        } catch (error) {
          finish(
            new Error(
              `解析 WinBridge 输出失败：${error instanceof Error ? error.message : String(error)}`,
            ),
          );
        }
      });

      try {
        child.stdin?.end();
      } catch {
        // The process may have exited immediately; close/error handles it.
      }
    });
  }

  async displays(): Promise<DisplayInfo[]> {
    const raw = await this.invoke<{ displays?: DisplayInfo[] } | DisplayInfo[]>('displays');
    if (Array.isArray(raw)) {
      return raw;
    }
    return raw.displays ?? [];
  }

  async screenshot(params: ScreenCaptureParams): Promise<ScreenCaptureResult> {
    const args: string[] = [];
    pushOption(args, 'display', params.displayIndex ?? 0);
    pushOption(args, 'format', params.format ?? 'png');
    pushOption(args, 'quality', params.quality);
    pushOption(args, 'max-width', params.maxWidth);
    return this.invoke<ScreenCaptureResult>('screenshot', args);
  }

  async windows(): Promise<WindowInfo[]> {
    const raw = await this.invoke<{ windows?: WindowInfo[] } | WindowInfo[]>('windows');
    if (Array.isArray(raw)) {
      return raw;
    }
    return raw.windows ?? [];
  }

  async uiaTree(params: { windowHandle?: string; maxDepth?: number }): Promise<UiNode | null> {
    const args: string[] = [];
    if (params.windowHandle) {
      pushOption(args, 'handle', params.windowHandle);
    }
    pushOption(args, 'max-depth', params.maxDepth);

    const raw = await this.invoke<{ root?: UiNode | null } | UiNode | null>('uia-tree', args);
    if (!raw) {
      return null;
    }
    if (typeof raw === 'object' && 'root' in raw) {
      return (raw as { root?: UiNode | null }).root ?? null;
    }
    return raw as UiNode;
  }

  async click(params: InputClickParams): Promise<void> {
    const args: string[] = [];
    pushOption(args, 'x', params.x);
    pushOption(args, 'y', params.y);
    pushOption(args, 'button', params.button ?? 'left');
    if (params.doubleClick) {
      args.push('--double', 'true');
    }
    await this.invoke('click', args);
  }

  async move(params: InputMoveParams): Promise<void> {
    const args: string[] = [];
    pushOption(args, 'x', params.x);
    pushOption(args, 'y', params.y);
    await this.invoke('move', args);
  }

  async scroll(params: InputScrollParams): Promise<void> {
    const args: string[] = [];
    pushOption(args, 'dy', params.deltaY);
    pushOption(args, 'dx', params.deltaX);
    // WinBridge requires --x and --y together.
    if (params.x !== undefined && params.y !== undefined) {
      pushOption(args, 'x', params.x);
      pushOption(args, 'y', params.y);
    }
    await this.invoke('scroll', args);
  }

  async type(params: InputTypeParams): Promise<void> {
    const args: string[] = ['--text-base64', encodeUtf8Base64(params.text)];
    if (params.pressEnter) {
      args.push('--enter', 'true');
    }
    await this.invoke('type', args);
  }

  async hotkey(params: InputHotkeyParams): Promise<void> {
    await this.invoke('hotkey', ['--keys', params.keys.join('+')]);
  }

  async clipboardGet(): Promise<string> {
    const raw = await this.invoke<{ text?: string } | string>('clipboard-get');
    if (typeof raw === 'string') {
      return raw;
    }
    return raw.text ?? '';
  }

  async clipboardSet(text: string): Promise<void> {
    await this.invoke('clipboard-set', ['--text-base64', encodeUtf8Base64(text)]);
  }

  async showAssistDialog(request: AssistDialogRequest): Promise<AssistDialogResult> {
    const args: string[] = [];
    pushOption(args, 'controller', request.controllerLabel);
    pushOption(args, 'scopes', request.requestedScopes.join(','));
    pushOption(args, 'timeout', 55);

    const raw = await this.invoke<Partial<AssistDialogResult>>(
      'assist-dialog',
      args,
      60_000,
    );

    const approved = raw.approved === true;
    const granted = Array.isArray(raw.grantedScopes)
      ? raw.grantedScopes.filter(isPermissionScope)
      : approved
        ? request.requestedScopes
        : [];

    return {
      approved,
      grantedScopes: approved ? granted : [],
      trustController: approved && raw.trustController === true,
      ...(typeof raw.reason === 'string' ? { reason: raw.reason } : {}),
    };
  }

  startStatusBar(
    controllerLabel: string,
    scopes: PermissionScope[],
    onRevoke: () => void,
  ): StatusBarHandle {
    const executable = this.executable();
    const child = spawn(
      executable,
      ['status-bar', '--controller', controllerLabel, '--scopes', scopes.join(',')],
      {
        windowsHide: true,
        stdio: ['pipe', 'pipe', 'pipe'],
      },
    );

    let closed = false;
    let revoked = false;
    let killTimer: NodeJS.Timeout | undefined;

    const write = (value: unknown): void => {
      if (closed || !child.stdin || child.stdin.destroyed) {
        return;
      }
      try {
        child.stdin.write(`${JSON.stringify(value)}\n`);
      } catch {
        // The UI process disappeared; nothing else to do.
      }
    };

    const stdout = child.stdout;
    if (stdout) {
      const lines = readline.createInterface({ input: stdout });
      lines.on('line', (line) => {
        const event = parseJsonLine(line);
        if (!event) {
          return;
        }
        if (event['event'] === 'revoke' || event['type'] === 'revoke') {
          if (!revoked) {
            revoked = true;
            try {
              onRevoke();
            } catch {
              // User callback must not crash the status bar reader.
            }
          }
        }
      });
      lines.on('error', () => {
        // Ignore stdout read errors.
      });
    }

    child.stderr?.on('data', () => {
      // Drain stderr so the child never blocks on a full pipe.
    });

    child.once('error', () => {
      // Spawning errors surface through updateActivity/close being no-ops;
      // callers can check the process independently.
    });

    child.once('close', () => {
      if (killTimer) {
        clearTimeout(killTimer);
        killTimer = undefined;
      }
    });

    const close = (): void => {
      if (closed) {
        return;
      }
      write({ close: true });
      closed = true;
      try {
        child.stdin?.end();
      } catch {
        // Already ended.
      }
      killTimer = setTimeout(() => {
        if (child.exitCode === null && !child.killed) {
          killProcessTree(child);
        }
      }, 1_000);
      killTimer.unref?.();
    };

    return {
      updateActivity: (text: string): void => {
        write({ activity: text });
      },
      close,
    };
  }
}
