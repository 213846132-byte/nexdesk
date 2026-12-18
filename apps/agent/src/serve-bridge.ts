import { spawn, type ChildProcess } from 'node:child_process';
import type { SystemAudioSink } from './system-audio.js';

import {
  type DisplayInfo,
  type DesktopInputEvent,
  type VideoStartParams,
  type InputClickParams,
  type InputHotkeyParams,
  type InputMoveParams,
  type InputScrollParams,
  type InputTypeParams,
  type ScreenCaptureParams,
  type ScreenCaptureResult,
  type UiNode,
  type WindowInfo,
} from '@nexdesk/protocol';

import {
  ProcessDesktopBridge,
  resolveBridgeExecutable,
  WinBridgeUnavailableError,
  type AssistDialogRequest,
  type AssistDialogResult,
  type DesktopBridge,
  type StatusBarHandle,
  type VideoProcess,
} from './winbridge.js';

interface PendingCall {
  resolve: (value: unknown) => void;
  reject: (error: Error) => void;
  timer: NodeJS.Timeout;
}

interface ServeResponse {
  id?: unknown;
  ok?: unknown;
  result?: unknown;
  error?: unknown;
  code?: unknown;
}

export interface ServeDesktopBridgeOptions {
  executablePath?: string;
  /** Per-command fallback timeout when the caller does not set one. */
  defaultTimeoutMs?: number;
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

/**
 * Long-lived `NexDesk.WinBridge.exe serve` host.
 *
 * Spawning the .NET/WinForms bridge per command costs ~80-120 ms before any work
 * happens, which made every click and every screenshot frame feel sluggish. The
 * serve host keeps one STA process warm and answers JSON lines in ~1-3 ms, so the
 * only remaining cost is the actual capture or input injection.
 */
export class ServeDesktopBridge implements DesktopBridge {
  private readonly options: ServeDesktopBridgeOptions;
  private readonly fallback: ProcessDesktopBridge;

  private child?: ChildProcess;
  private buffer = '';
  private nextId = 1;
  private readonly pending = new Map<string, PendingCall>();
  private disposed = false;

  constructor(options: ServeDesktopBridgeOptions = {}) {
    this.options = options;
    this.fallback = new ProcessDesktopBridge({
      ...(options.executablePath ? { executablePath: options.executablePath } : {}),
      ...(options.defaultTimeoutMs ? { defaultTimeoutMs: options.defaultTimeoutMs } : {}),
    });
  }

  startVideo(params: VideoStartParams, onFrame: (packet: Buffer) => void): VideoProcess {
    return this.fallback.startVideo(params, onFrame);
  }

  supportsSystemAudio(): Promise<boolean> {
    return this.fallback.supportsSystemAudio();
  }

  startSystemAudio(controller: string, sink: SystemAudioSink, owned = false, highRate = false) {
    return this.fallback.startSystemAudio(controller, sink, owned, highRate);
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

  private ensureStarted(): ChildProcess {
    if (this.child && this.child.exitCode === null && !this.child.killed) {
      return this.child;
    }

    const child = spawn(this.executable(), ['serve'], {
      windowsHide: true,
      stdio: ['pipe', 'pipe', 'pipe'],
    });
    this.child = child;
    this.buffer = '';

    child.stdout?.setEncoding('utf8');
    child.stdout?.on('data', (chunk: string) => { if (this.child === child) this.onData(chunk); });

    // Drain stderr so a chatty bridge can never block on a full pipe.
    child.stderr?.setEncoding('utf8');
    child.stderr?.on('data', () => {});

    child.stdin?.on('error', (error) => {
      if (this.child === child) this.failAll(error);
    });
    child.once('error', (error) => {
      if (this.child === child) this.failAll(new Error(`启动 WinBridge 常驻进程失败：${error.message}`));
    });

    child.once('close', (code) => {
      if (this.child === child) {
        this.child = undefined;
        this.buffer = '';
        this.failAll(new Error(`WinBridge 常驻进程已退出（code=${code ?? 'unknown'}）`));
      }
    });

    return child;
  }

  private onData(chunk: string): void {
    this.buffer += chunk;
    let index: number;
    while ((index = this.buffer.indexOf('\n')) >= 0) {
      const line = this.buffer.slice(0, index).trim();
      this.buffer = this.buffer.slice(index + 1);
      if (!line) {
        continue;
      }

      const entry = this.parseAndTake(line);
      if (!entry) {
        continue;
      }

      const { call, response } = entry;
      clearTimeout(call.timer);
      if (response.ok === false) {
        const message = typeof response.error === 'string' ? response.error : 'WinBridge 命令失败';
        const code = typeof response.code === 'string' ? ` (${response.code})` : '';
        call.reject(new Error(`${message}${code}`));
      } else {
        call.resolve(response.result);
      }
    }
  }

  private parseAndTake(line: string): { call: PendingCall; response: ServeResponse } | undefined {
    let response: ServeResponse;
    try {
      response = JSON.parse(line) as ServeResponse;
    } catch {
      // Incidental log line on stdout; ignore rather than poison the stream.
      return undefined;
    }

    const id = response.id === undefined ? '' : String(response.id);
    const call = this.pending.get(id);
    if (!call) {
      return undefined;
    }
    this.pending.delete(id);
    return { call, response };
  }

  private failAll(error: Error): void {
    for (const [id, call] of this.pending) {
      this.pending.delete(id);
      clearTimeout(call.timer);
      call.reject(error);
    }
  }

  private call<T>(command: string, args: string[] = [], timeoutMs = 15_000): Promise<T> {
    if (this.disposed) {
      return Promise.reject(new Error('WinBridge 常驻进程已关闭'));
    }

    let child: ChildProcess;
    try {
      child = this.ensureStarted();
    } catch (error) {
      return Promise.reject(error);
    }

    const id = String(this.nextId++);
    return new Promise<T>((resolve, reject) => {
      const timer = setTimeout(() => {
        this.pending.delete(id);
        reject(new Error(`WinBridge 命令 ${command} 超时（${timeoutMs}ms）`));
        // A stuck command may hold the whole pipe; restart on the next call.
        this.restart();
      }, timeoutMs);
      timer.unref?.();

      this.pending.set(id, { resolve: resolve as (value: unknown) => void, reject, timer });

      try {
        child.stdin?.write(`${JSON.stringify({ id, command, args })}\n`);
      } catch (error) {
        this.pending.delete(id);
        clearTimeout(timer);
        reject(error instanceof Error ? error : new Error(String(error)));
      }
    });
  }

  private restart(): void {
    const child = this.child;
    this.child = undefined;
    this.buffer = '';
    this.failAll(new Error('WinBridge 常驻进程已关闭'));
    if (!child) {
      return;
    }
    try {
      // EOF runs the native held-input cleanup. Give the independent lease timer
      // time to release keys even if the command loop is stuck during shutdown.
      child.stdin?.end();
      const killTimer = setTimeout(() => child.kill(), 8_000);
      killTimer.unref();
      child.once('close', () => clearTimeout(killTimer));
    } catch {
      // Already gone.
    }
  }

  dispose(): void {
    this.disposed = true;
    this.restart();
  }

  displays(): Promise<DisplayInfo[]> {
    return this.call<{ displays?: DisplayInfo[] } | DisplayInfo[]>('displays', [], 8_000).then((raw) =>
      Array.isArray(raw) ? raw : (raw.displays ?? []),
    );
  }

  screenshot(params: ScreenCaptureParams): Promise<ScreenCaptureResult> {
    const args: string[] = [];
    pushOption(args, 'display', params.displayIndex ?? 0);
    pushOption(args, 'format', params.format ?? 'png');
    pushOption(args, 'quality', params.quality);
    pushOption(args, 'max-width', params.maxWidth);
    return this.call<ScreenCaptureResult>('screenshot', args, 20_000);
  }

  windows(): Promise<WindowInfo[]> {
    return this.call<{ windows?: WindowInfo[] } | WindowInfo[]>('windows', [], 15_000).then((raw) =>
      Array.isArray(raw) ? raw : (raw.windows ?? []),
    );
  }

  uiaTree(params: { windowHandle?: string; maxDepth?: number }): Promise<UiNode | null> {
    const args: string[] = [];
    if (params.windowHandle) {
      pushOption(args, 'handle', params.windowHandle);
    }
    pushOption(args, 'max-depth', params.maxDepth);

    return this.call<{ root?: UiNode | null } | UiNode | null>('uia-tree', args, 20_000).then((raw) => {
      if (!raw) {
        return null;
      }
      if (typeof raw === 'object' && 'root' in raw) {
        return (raw as { root?: UiNode | null }).root ?? null;
      }
      return raw as UiNode;
    });
  }

  statefulInput(sessionId: string, events: DesktopInputEvent[]) {
    return this.call<{ capabilities?: { relativeMove: boolean; xButtons: boolean } }>('input-state', ['--owner', sessionId, '--events', JSON.stringify(events)], 5_000);
  }

  click(params: InputClickParams): Promise<void> {
    const args: string[] = [];
    pushOption(args, 'x', params.x);
    pushOption(args, 'y', params.y);
    pushOption(args, 'button', params.button ?? 'left');
    if (params.doubleClick) {
      args.push('--double', 'true');
    }
    return this.call<void>('click', args, 10_000);
  }

  move(params: InputMoveParams): Promise<void> {
    const args: string[] = [];
    pushOption(args, 'x', params.x);
    pushOption(args, 'y', params.y);
    return this.call<void>('move', args, 10_000);
  }

  scroll(params: InputScrollParams): Promise<void> {
    const args: string[] = [];
    pushOption(args, 'dy', params.deltaY);
    pushOption(args, 'dx', params.deltaX);
    if (params.x !== undefined && params.y !== undefined) {
      pushOption(args, 'x', params.x);
      pushOption(args, 'y', params.y);
    }
    return this.call<void>('scroll', args, 10_000);
  }

  type(params: InputTypeParams): Promise<void> {
    const args: string[] = ['--text-base64', Buffer.from(params.text, 'utf8').toString('base64')];
    if (params.pressEnter) {
      args.push('--enter', 'true');
    }
    return this.call<void>('type', args, 15_000);
  }

  hotkey(params: InputHotkeyParams): Promise<void> {
    return this.call<void>('hotkey', ['--keys', params.keys.join('+')], 10_000);
  }

  clipboardGet(): Promise<string> {
    return this.call<{ text?: string } | string>('clipboard-get', [], 10_000).then((raw) =>
      typeof raw === 'string' ? raw : (raw.text ?? ''),
    );
  }

  clipboardSet(text: string): Promise<void> {
    return this.call<void>('clipboard-set', ['--text-base64', Buffer.from(text, 'utf8').toString('base64')], 10_000);
  }

  /** The consent dialog is modal; keep it in its own process so it cannot block the host. */
  showAssistDialog(request: AssistDialogRequest): Promise<AssistDialogResult> {
    return this.fallback.showAssistDialog(request);
  }

  /** The status bar owns its own lifetime and stdin channel; it stays a separate process. */
  startStatusBar(
    controllerLabel: string,
    scopes: AssistDialogRequest['requestedScopes'],
    onRevoke: () => void,
  ): StatusBarHandle {
    return this.fallback.startStatusBar(controllerLabel, scopes, onRevoke);
  }
}
