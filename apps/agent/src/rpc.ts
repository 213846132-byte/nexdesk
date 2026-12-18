import { spawn, spawnSync } from 'node:child_process';
import crypto from 'node:crypto';
import fs from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';

import {
  ALL_PERMISSION_SCOPES,
  REQUIRED_SCOPE_BY_METHOD,
  assessCommandRisk,
  hasRequiredScope,
  type AgentMode,
  type AuditEvent,
  type DeviceInfo,
  type DesktopInputEvent,
  type DisplayInfo,
  type FsChunkDownloadParams,
  type FsChunkDownloadResult,
  type FsChunkUploadParams,
  type FsEntry,
  type FsListParams,
  type FsReadParams,
  type FsReadResult,
  type FsWriteParams,
  type FsWriteResult,
  type NetworkEndpoint,
  type PermissionScope,
  type PowerWolParams,
  type RiskLevel,
  type RpcMethod,
  type RpcMethodMap,
  type ScreenCaptureParams,
  type ShellExecParams,
  type ShellExecResult,
  type StreamBootstrapParams,
  type StreamCapabilities,
  type StreamPrepareParams,
  type UiNode,
  type WindowInfo,
} from '@nexdesk/protocol';

import { probeNetworkEndpoints } from './network.js';
import {
  bootstrapStream,
  detectStreamingCapabilities,
  getStreamStatus,
  pairApolloPin,
  prepareStream,
  setWindowsPrivacyScreen,
  type PrivacyScreenControl,
  type StreamFirewallCheck,
} from './stream.js';
import type { DesktopBridge } from './winbridge.js';
import { SystemAudioSessions } from './system-audio.js';
import { sendWakeOnLan } from './wol.js';

const DEFAULT_TIMEOUT_MS = 30_000;
const MAX_TIMEOUT_MS = 300_000;
const MAX_OUTPUT_BYTES = 256 * 1024;
const DEFAULT_READ_BYTES = 8 * 1024 * 1024;
const MAX_READ_BYTES = 64 * 1024 * 1024;
const DEFAULT_CHUNK_SIZE = 256 * 1024;
const MAX_CHUNK_SIZE = 8 * 1024 * 1024;
const DEFAULT_AUDIT_LIMIT = 200;
const MB = 1024 * 1024;

export class RpcError extends Error {
  readonly code: string;
  readonly riskLevel?: 'confirm' | 'blocked';

  constructor(code: string, message: string, riskLevel?: 'confirm' | 'blocked') {
    super(message);
    this.name = 'RpcError';
    this.code = code;
    this.riskLevel = riskLevel;
  }
}

export interface RpcCallContext {
  sessionId: string;
  actor: string;
  /** Omit to skip scope checks (local/owned trusted callers). */
  grantedScopes?: readonly PermissionScope[];
  isAi?: boolean;
  /** Direct clients cannot attest to a signaling-side confirmation. */
  allowConfirmBypass?: boolean;
  /** Host-verified identity of an active desktop session. */
  audioControllerLabel?: string;
  ownedAudio?: boolean;
}

export interface RpcExecutorOptions {
  deviceId: string;
  mode: AgentMode;
  bridge: DesktopBridge;
  directPort: number | (() => number);
  apolloPort?: number;
  getDevice?: () => DeviceInfo;
  getEndpoints?: () => NetworkEndpoint[];
  getStream?: () => StreamCapabilities;
  privacyScreenControl?: PrivacyScreenControl;
  streamFirewall?: StreamFirewallCheck;
  onAudit?: (event: AuditEvent) => void;
  now?: () => number;
  maxAuditEvents?: number;
  videoRpc?: (sessionId: string, method: 'video.start' | 'video.stop' | 'video.keyframe', params: unknown) => Promise<unknown>;
  nativeStreamRpc?: (
    sessionId: string,
    method: 'nativeStream.start' | 'nativeStream.stop',
    params: unknown,
    grantedScopes?: readonly PermissionScope[],
    isAi?: boolean,
  ) => Promise<unknown>;
}

const RPC_METHODS = new Set<string>(Object.keys(REQUIRED_SCOPE_BY_METHOD));

export function isRpcMethod(value: string): value is RpcMethod {
  return RPC_METHODS.has(value);
}

function clamp(value: number, min: number, max: number): number {
  return Math.min(max, Math.max(min, value));
}

function integerInRange(value: unknown, fallback: number, min: number, max: number): number {
  const parsed = typeof value === 'number' && Number.isFinite(value) ? Math.floor(value) : fallback;
  return clamp(parsed, min, max);
}

function nonNegativeInteger(value: unknown, label: string): number {
  if (typeof value !== 'number' || !Number.isFinite(value) || value < 0) {
    throw new RpcError('invalid_params', `${label} 必须是非负整数`);
  }
  return Math.floor(value);
}

function sha256(data: string | Buffer): string {
  return crypto.createHash('sha256').update(data).digest('hex');
}

function errorCode(error: unknown): string | undefined {
  if (error && typeof error === 'object' && 'code' in error) {
    return String((error as { code?: unknown }).code);
  }
  return undefined;
}

function requirePath(value: unknown, label = 'path'): string {
  if (typeof value !== 'string' || value.trim().length === 0) {
    throw new RpcError('invalid_path', `${label} 不能为空`);
  }
  if (value.includes('\0')) {
    throw new RpcError('invalid_path', `${label} 不能包含 NUL 字节`);
  }
  return path.resolve(value);
}

function asRecord(params: unknown): Record<string, unknown> {
  return params && typeof params === 'object' ? (params as Record<string, unknown>) : {};
}

function truncateText(value: unknown, max = 160): string {
  const text = typeof value === 'string' ? value : '';
  return text.length > max ? `${text.slice(0, max)}…` : text;
}

function summarize(method: RpcMethod, params: unknown): string {
  const record = asRecord(params);
  switch (method) {
    case 'audio.start':
      return '请求共享系统声音';
    case 'audio.stop':
      return '停止共享系统声音';
    case 'shell.exec':
      return `执行命令: ${truncateText(record['command'], 200)}`;
    case 'fs.list':
      return `列出目录: ${truncateText(record['path'])}`;
    case 'fs.read':
      return `读取文件: ${truncateText(record['path'])}`;
    case 'fs.write':
      return `写入文件: ${truncateText(record['path'])}`;
    case 'fs.mkdir':
      return `创建目录: ${truncateText(record['path'])}`;
    case 'fs.delete':
      return `删除: ${truncateText(record['path'])}`;
    case 'fs.upload_chunk':
      return `上传分片: ${truncateText(record['path'])} @ ${String(record['offset'] ?? 0)}`;
    case 'fs.download_chunk':
      return `下载分片: ${truncateText(record['path'])} @ ${String(record['offset'] ?? 0)}`;
    case 'screen.capture':
      return `截屏: 显示器 ${String(record['displayIndex'] ?? 0)}`;
    case 'ui.tree':
      return `读取 UIA 控件树: ${truncateText(record['windowHandle']) || '前台窗口'}`;
    case 'input.click':
      return `点击: (${String(record['x'] ?? '?')}, ${String(record['y'] ?? '?')})`;
    case 'input.type':
      return `输入文本: ${truncateText(record['text'], 80)}`;
    case 'input.hotkey':
      return `快捷键: ${Array.isArray(record['keys']) ? record['keys'].join('+') : ''}`;
    case 'clipboard.set':
      return `写入剪贴板: ${truncateText(record['text'], 80)}`;
    case 'stream.prepare':
      return `准备串流: ${String(record['width'] ?? 'auto')}x${String(record['height'] ?? 'auto')} @ ${String(record['fps'] ?? 60)}fps`;
    case 'nativeStream.start':
      return `启动原生直连串流: 显示器 ${String(record['displayIndex'] ?? 0)} · ${String(record['codec'] ?? 'hevc')} · ${String(record['fps'] ?? 60)}fps`;
    case 'nativeStream.stop':
      return '停止原生直连串流';
    case 'stream.pair_pin':
      return `Apollo PIN 配对: ${truncateText(record['clientName'], 60) || 'NexDesk'}`;
    case 'net.probe':
      return '探测本机网络地址';
    case 'sys.info':
      return '读取系统信息';
    case 'screen.displays':
      return '枚举显示器';
    case 'ui.windows':
      return '枚举窗口';
    case 'clipboard.get':
      return '读取剪贴板';
    case 'audit.recent':
      return '读取最近审计记录';
    default:
      return method;
  }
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

function normalizePlatform(): DeviceInfo['platform'] {
  if (process.platform === 'win32' || process.platform === 'linux' || process.platform === 'darwin') {
    return process.platform;
  }
  return 'linux';
}

interface ShellSelection {
  shell: 'pwsh' | 'powershell' | 'cmd' | 'sh';
  executable: string;
  buildArgs: (command: string) => string[];
}

function killProcessTree(child: ReturnType<typeof spawn>): void {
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

/**
 * Executes the complete NexDesk RPC surface, enforces the command safety guard
 * and records a bounded audit trail (200 events by default).
 */
export class RpcExecutor {
  readonly systemAudio: SystemAudioSessions;
  private privacyChange: Promise<unknown> = Promise.resolve();
  private readonly inputSessions = new Set<string>();

  get privacyScreenActive(): boolean {
    return false; // A monitor power request has no reliable state feedback.
  }

  private readonly options: RpcExecutorOptions;
  private readonly auditEvents: AuditEvent[] = [];
  private readonly recentStreamAudit = new Map<string, number>();
  private readonly executableCache = new Map<string, boolean>();

  constructor(options: RpcExecutorOptions) {
    this.options = options;
    this.systemAudio = new SystemAudioSessions(options.bridge);
  }

  async execute<M extends RpcMethod>(
    method: M,
    params: RpcMethodMap[M]['params'],
    context: RpcCallContext,
  ): Promise<RpcMethodMap[M]['result']> {
    return (await this.executeRaw(method, params, context)) as RpcMethodMap[M]['result'];
  }

  async executeRaw(method: string, params: unknown, context: RpcCallContext): Promise<unknown> {
    if (!isRpcMethod(method)) {
      throw new RpcError('unknown_method', `未知 RPC 方法: ${method}`);
    }

    const started = this.now();
    let riskLevel: RiskLevel = 'safe';

    try {
      if (context.grantedScopes && !hasRequiredScope(context.grantedScopes, method, context.isAi)) {
        throw new RpcError('scope_denied', `当前会话未被授予 ${method} 所需的权限`);
      }

      if (method === 'shell.exec') {
        const shellParams = asRecord(params);
        const command = typeof shellParams['command'] === 'string' ? shellParams['command'] : '';
        const assessment = assessCommandRisk(command);
        riskLevel = assessment.level;

        if (assessment.level === 'blocked') {
          throw new RpcError(
            'command_blocked',
            assessment.reason ?? '该命令已被 NexDesk 安全护栏拦截',
            'blocked',
          );
        }
        if (
          assessment.level === 'confirm' &&
          this.options.mode === 'assist' &&
          (context.allowConfirmBypass === false || shellParams['allowConfirmBypass'] !== true)
        ) {
          throw new RpcError(
            'command_requires_confirmation',
            assessment.reason ?? '该命令需要被控端用户明确确认',
            'confirm',
          );
        }
      }

      const result = await this.dispatch(method, params, context);
      if (method === 'audio.read') return result;
      this.recordAudit({
        method,
        summary: summarize(method, params),
        riskLevel,
        status: 'ok',
        sessionId: context.sessionId,
        actor: context.actor,
        startedAt: started,
      });
      return result;
    } catch (error) {
      const rpcError =
        error instanceof RpcError
          ? error
          : new RpcError('internal_error', error instanceof Error ? error.message : String(error));

      const status: AuditEvent['status'] =
        rpcError.riskLevel || rpcError.code === 'scope_denied' ? 'denied' : 'error';

      this.recordAudit({
        method,
        summary: summarize(method, params),
        riskLevel: rpcError.riskLevel ?? riskLevel,
        status,
        sessionId: context.sessionId,
        actor: context.actor,
        startedAt: started,
        errorMessage: rpcError.message,
      });
      throw rpcError;
    }
  }

  getRecentAudit(limit = 50): AuditEvent[] {
    const safeLimit = integerInRange(limit, 50, 1, this.maxAuditEvents());
    return this.auditEvents.slice(-safeLimit).reverse();
  }

  private maxAuditEvents(): number {
    return this.options.maxAuditEvents ?? DEFAULT_AUDIT_LIMIT;
  }

  private now(): number {
    return this.options.now?.() ?? Date.now();
  }

  private recordAudit(input: {
    method: RpcMethod;
    summary: string;
    riskLevel: RiskLevel;
    status: AuditEvent['status'];
    sessionId: string;
    actor: string;
    startedAt: number;
    errorMessage?: string;
  }): void {
    // Mouse-move and frame polling fire 20+ times per second. Keep one audit
    // entry every two seconds so the status bar, audit log and controller
    // WebSocket stay quiet during an active remote-desktop session.
    if (
      input.status === 'ok' &&
      ['screen.capture', 'input.move', 'input.state', 'net.ping'].includes(input.method)
    ) {
      const now = this.now();
      const last = this.recentStreamAudit.get(input.method) ?? 0;
      if (now - last < 2_000) {
        return;
      }
      this.recentStreamAudit.set(input.method, now);
    }

    const event: AuditEvent = {
      id: crypto.randomUUID(),
      timestamp: this.now(),
      deviceId: this.options.deviceId,
      sessionId: input.sessionId,
      actor: input.actor,
      method: input.method,
      summary: input.summary,
      riskLevel: input.riskLevel,
      status: input.status,
      durationMs: Math.max(0, this.now() - input.startedAt),
      ...(input.errorMessage ? { errorMessage: input.errorMessage } : {}),
    };

    this.auditEvents.push(event);
    const overflow = this.auditEvents.length - this.maxAuditEvents();
    if (overflow > 0) {
      this.auditEvents.splice(0, overflow);
    }

    try {
      this.options.onAudit?.(event);
    } catch {
      // Audit observers must never break RPC execution.
    }
  }

  private dispatch(method: RpcMethod, params: unknown, context: RpcCallContext): Promise<unknown> {
    switch (method) {
      case 'net.ping':
        return Promise.resolve({ ok: true });
      case 'input.state':
        return this.inputState(context.sessionId, asRecord(params)['events']);
      case 'sys.info':
        return this.sysInfo();
      case 'shell.exec':
        return this.shellExec(params as ShellExecParams);
      case 'fs.list':
        return this.fsList(params as FsListParams);
      case 'fs.read':
        return this.fsRead(params as FsReadParams);
      case 'fs.write':
        return this.fsWrite(params as FsWriteParams);
      case 'fs.mkdir':
        return this.fsMkdir(params as { path: string });
      case 'fs.delete':
        return this.fsDelete(params as { path: string; recursive?: boolean });
      case 'fs.upload_chunk':
        return this.fsUploadChunk(params as FsChunkUploadParams);
      case 'fs.download_chunk':
        return this.fsDownloadChunk(params as FsChunkDownloadParams);
      case 'screen.displays':
        return this.screenDisplays();
      case 'audio.status':
      case 'audio.start':
      case 'audio.read':
      case 'audio.stop': {
        if (!context.audioControllerLabel || !context.grantedScopes?.includes('view_screen')) {
          throw new RpcError('scope_denied', '系统声音需要有效的远程桌面会话和被控端确认');
        }
        if (method === 'audio.status') return this.systemAudio.available().then((available) => ({ available }));
        if (method === 'audio.start') {
          if (!this.options.bridge.startSystemAudio) {
            throw new RpcError('audio_unavailable', '被控端不支持共享系统声音');
          }
          const stream = this.systemAudio.start(context.sessionId, context.audioControllerLabel,
            this.options.mode === 'owned' && context.ownedAudio === true, asRecord(params)['sampleRate'] === 48000);
          if (!stream) throw new RpcError('audio_busy', '被控端正在处理另一个系统声音请求');
          return Promise.resolve(stream);
        }
        const streamId = asRecord(params)['streamId'];
        if (typeof streamId !== 'string' || streamId.length !== 36) {
          throw new RpcError('invalid_params', '无效的音频流标识');
        }
        return Promise.resolve(method === 'audio.read'
          ? this.systemAudio.read(context.sessionId, streamId)
          : { stopped: this.systemAudio.stop(context.sessionId, streamId) });
      }
      case 'video.start':
      case 'video.stop':
      case 'video.keyframe':
        if (!this.options.videoRpc) throw new RpcError('video_unavailable', 'H.264 video is unavailable');
        return this.options.videoRpc(context.sessionId, method, params);
      case 'nativeStream.start':
      case 'nativeStream.stop':
        if (!this.options.nativeStreamRpc) {
          throw new RpcError('native_stream_unavailable', '当前被控端不支持原生直连串流');
        }
        return this.options.nativeStreamRpc(context.sessionId, method, params, context.grantedScopes, context.isAi);
      case 'screen.capture':
        return this.options.bridge.screenshot(params as ScreenCaptureParams);
      case 'ui.windows':
        return this.uiWindows();
      case 'ui.tree':
        return this.uiTree(params as { windowHandle?: string; maxDepth?: number });
      case 'input.click':
        return this.inputClick(params as { x: number; y: number; button?: 'left' | 'right' | 'middle'; doubleClick?: boolean });
      case 'input.move':
        return this.inputMove(params as { x: number; y: number });
      case 'input.scroll':
        return this.inputScroll(params as { deltaY: number; deltaX?: number; x?: number; y?: number });
      case 'input.type':
        return this.inputType(params as { text: string; pressEnter?: boolean });
      case 'input.hotkey':
        return this.inputHotkey(params as { keys: string[] });
      case 'clipboard.get':
        return this.clipboardGet();
      case 'clipboard.set':
        return this.clipboardSet(params as { text: string });
      case 'stream.prepare':
        return this.streamPrepare(asRecord(params));
      case 'stream.status':
        return this.streamStatus();
      case 'stream.bootstrap':
        return this.streamBootstrap(asRecord(params));
      case 'stream.privacy':
        return this.streamPrivacy(asRecord(params));
      case 'stream.pair_pin':
        return this.streamPairPin(params as { pin: string; clientName?: string });
      case 'power.wol':
        return this.wakeOnLan(asRecord(params) as unknown as PowerWolParams);
      case 'net.probe':
        return Promise.resolve(this.netProbe());
      case 'audit.recent':
        return Promise.resolve(this.auditRecent(params as { limit?: number }));
      default:
        return Promise.reject(new RpcError('unknown_method', `未知 RPC 方法: ${method}`));
    }
  }

  private async sysInfo(): Promise<RpcMethodMap['sys.info']['result']> {
    const displays = await this.safeDisplays();
    const cpus = os.cpus();

    let device: DeviceInfo;
    try {
      device = this.options.getDevice?.() ?? this.buildDeviceInfo();
    } catch {
      device = this.buildDeviceInfo();
    }

    return {
      device,
      uptimeSec: Math.round(os.uptime()),
      cpuModel: cpus[0]?.model ?? 'unknown',
      cpuCores: cpus.length,
      totalMemMb: Math.round(os.totalmem() / MB),
      freeMemMb: Math.round(os.freemem() / MB),
      displays,
    };
  }

  private buildDeviceInfo(): DeviceInfo {
    return {
      deviceId: this.options.deviceId,
      name: os.hostname(),
      hostname: os.hostname(),
      platform: normalizePlatform(),
      arch: process.arch,
      osVersion: `${os.type()} ${os.release()}`,
      mode: this.options.mode,
      online: true,
      lastSeenAt: this.now(),
      endpoints: this.options.getEndpoints?.() ?? [],
      stream: this.cachedStream() ?? emptyStreamCapabilities(),
      grantedScopes: this.options.mode === 'owned' ? [...ALL_PERMISSION_SCOPES] : [],
    };
  }

  private cachedStream(): StreamCapabilities | undefined {
    try {
      return this.options.getStream?.();
    } catch {
      return undefined;
    }
  }

  private async safeDisplays(): Promise<DisplayInfo[]> {
    try {
      return await this.options.bridge.displays();
    } catch {
      return [];
    }
  }

  private shellExec(params: ShellExecParams): Promise<ShellExecResult> {
    const command = typeof params.command === 'string' ? params.command : '';
    if (!command.trim()) {
      return Promise.reject(new RpcError('invalid_params', 'command 不能为空'));
    }

    const timeoutMs = integerInRange(params.timeoutMs, DEFAULT_TIMEOUT_MS, 1_000, MAX_TIMEOUT_MS);
    const selection = this.resolveShell(params.shell);
    const startedAt = Date.now();
    const cwd = typeof params.cwd === 'string' && params.cwd.trim() ? params.cwd : undefined;
    const env = { ...process.env, ...(params.env ?? {}) };

    return new Promise<ShellExecResult>((resolve, reject) => {
      let child: ReturnType<typeof spawn>;
      try {
        child = spawn(selection.executable, selection.buildArgs(command), {
          cwd,
          env,
          windowsHide: true,
          stdio: ['ignore', 'pipe', 'pipe'],
        });
      } catch (error) {
        reject(
          new RpcError(
            'spawn_failed',
            `启动 ${selection.shell} 失败：${error instanceof Error ? error.message : String(error)}`,
          ),
        );
        return;
      }

      let stdout = '';
      let stderr = '';
      let outputBytes = 0;
      let truncated = false;
      let timedOut = false;
      let settled = false;

      const append = (current: string, chunk: string): string => {
        const remaining = MAX_OUTPUT_BYTES - outputBytes;
        if (remaining <= 0) {
          truncated = true;
          return current;
        }
        const chunkBuffer = Buffer.from(chunk, 'utf8');
        if (chunkBuffer.length <= remaining) {
          outputBytes += chunkBuffer.length;
          return current + chunk;
        }
        truncated = true;
        const slice = chunkBuffer.subarray(0, remaining);
        outputBytes += slice.length;
        return current + slice.toString('utf8');
      };

      const timer = setTimeout(() => {
        timedOut = true;
        killProcessTree(child);
      }, timeoutMs);
      timer.unref?.();

      const finish = (error: RpcError | undefined, result?: ShellExecResult): void => {
        if (settled) {
          return;
        }
        settled = true;
        clearTimeout(timer);
        if (error) {
          reject(error);
        } else {
          resolve(result as ShellExecResult);
        }
      };

      child.stdout?.setEncoding('utf8');
      child.stdout?.on('data', (chunk: string) => {
        stdout = append(stdout, chunk);
      });
      child.stderr?.setEncoding('utf8');
      child.stderr?.on('data', (chunk: string) => {
        stderr = append(stderr, chunk);
      });

      child.once('error', (error) => {
        finish(
          new RpcError(
            'spawn_failed',
            `启动 ${selection.shell} 失败：${error.message}`,
          ),
        );
      });

      child.once('close', (code) => {
        if (timedOut) {
          finish(new RpcError('timeout', `命令执行超时（${timeoutMs}ms），进程树已被强制终止`));
          return;
        }
        finish(undefined, {
          exitCode: code ?? -1,
          stdout,
          stderr,
          durationMs: Date.now() - startedAt,
          truncated,
          shellUsed: selection.shell,
        });
      });
    });
  }

  private resolveShell(requested?: 'pwsh' | 'powershell' | 'cmd'): ShellSelection {
    const isWindows = process.platform === 'win32';

    if (!isWindows) {
      const pwshAvailable = this.hasExecutable('pwsh');
      if (pwshAvailable && requested !== 'cmd') {
        return {
          shell: 'pwsh',
          executable: 'pwsh',
          buildArgs: (command) => [
            '-NoLogo',
            '-NoProfile',
            '-NonInteractive',
            '-Command',
            command,
          ],
        };
      }
      return {
        shell: 'sh',
        executable: '/bin/sh',
        buildArgs: (command) => ['-c', command],
      };
    }

    const pwsh: ShellSelection = {
      shell: 'pwsh',
      executable: 'pwsh.exe',
      buildArgs: (command) => [
        '-NoLogo',
        '-NoProfile',
        '-NonInteractive',
        '-Command',
        // PowerShell inherits the OEM code page when stdout is redirected;
        // force UTF-8 so Chinese output survives the pipe.
        `[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; $OutputEncoding = [System.Text.Encoding]::UTF8; ${command}`,
      ],
    };
    const powershell: ShellSelection = {
      shell: 'powershell',
      executable: 'powershell.exe',
      buildArgs: (command) => [
        '-NoLogo',
        '-NoProfile',
        '-NonInteractive',
        '-ExecutionPolicy',
        'Bypass',
        '-Command',
        // Windows PowerShell 5.1 defaults to the OEM code page when stdout is
        // redirected; force UTF-8 so Chinese output survives the pipe.
        `[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; $OutputEncoding = [System.Text.Encoding]::UTF8; ${command}`,
      ],
    };
    const cmd: ShellSelection = {
      shell: 'cmd',
      executable: 'cmd.exe',
      buildArgs: (command) => ['/d', '/s', '/c', command],
    };

    if (requested === 'cmd') {
      return cmd;
    }
    if (requested === 'powershell') {
      return this.hasExecutable('powershell') ? powershell : cmd;
    }
    if (requested === 'pwsh') {
      if (this.hasExecutable('pwsh')) {
        return pwsh;
      }
      return this.hasExecutable('powershell') ? powershell : cmd;
    }

    // Default shell: prefer PowerShell 7+, then Windows PowerShell, then cmd.
    if (this.hasExecutable('pwsh')) {
      return pwsh;
    }
    if (this.hasExecutable('powershell')) {
      return powershell;
    }
    return cmd;
  }

  private hasExecutable(name: string): boolean {
    const cached = this.executableCache.get(name);
    if (cached !== undefined) {
      return cached;
    }

    let available = false;
    try {
      const probe = process.platform === 'win32' ? 'where.exe' : 'which';
      const result = spawnSync(probe, [name], {
        windowsHide: true,
        stdio: 'ignore',
        timeout: 5_000,
      });
      available = result.status === 0;
    } catch {
      available = false;
    }

    this.executableCache.set(name, available);
    return available;
  }

  private async fsList(params: FsListParams): Promise<{ path: string; entries: FsEntry[] }> {
    const directory = requirePath(params.path);
    const dirents = await fs.readdir(directory, { withFileTypes: true });
    const entries: FsEntry[] = [];

    for (const dirent of dirents) {
      if (!params.includeHidden && dirent.name.startsWith('.')) {
        continue;
      }
      const fullPath = path.join(directory, dirent.name);
      try {
        const stats = await fs.stat(fullPath);
        entries.push({
          name: dirent.name,
          path: fullPath,
          isDir: stats.isDirectory(),
          size: stats.size,
          mtimeMs: stats.mtimeMs,
        });
      } catch {
        // Skip entries that disappear or are inaccessible mid-listing.
      }
    }

    entries.sort((a, b) => {
      if (a.isDir !== b.isDir) {
        return a.isDir ? -1 : 1;
      }
      return a.name.localeCompare(b.name);
    });

    return { path: directory, entries };
  }

  private async fsRead(params: FsReadParams): Promise<FsReadResult> {
    const file = requirePath(params.path);
    const encoding: 'utf8' | 'base64' = params.encoding === 'base64' ? 'base64' : 'utf8';
    const maxBytes = integerInRange(params.maxBytes, DEFAULT_READ_BYTES, 1, MAX_READ_BYTES);

    const handle = await fs.open(file, 'r');
    try {
      const stats = await handle.stat();
      const bytesToRead = Math.min(stats.size, maxBytes);
      const buffer = Buffer.alloc(bytesToRead);
      const { bytesRead } = await handle.read(buffer, 0, bytesToRead, 0);
      const data = buffer.subarray(0, bytesRead);

      return {
        path: file,
        encoding,
        content: data.toString(encoding),
        size: bytesRead,
        sha256: sha256(data),
        truncated: stats.size > bytesRead,
      };
    } finally {
      await handle.close();
    }
  }

  private async fsWrite(params: FsWriteParams): Promise<FsWriteResult> {
    const file = requirePath(params.path);
    if (typeof params.content !== 'string') {
      throw new RpcError('invalid_params', 'content 必须是字符串');
    }

    const encoding: 'utf8' | 'base64' = params.encoding === 'base64' ? 'base64' : 'utf8';
    const data = Buffer.from(params.content, encoding);

    if (params.createDirs !== false) {
      await fs.mkdir(path.dirname(file), { recursive: true });
    }

    await fs.writeFile(file, data, { flag: params.append ? 'a' : 'w' });

    return {
      path: file,
      bytesWritten: data.length,
      sha256: sha256(data),
    };
  }

  private async fsMkdir(params: { path: string }): Promise<{ path: string; created: boolean }> {
    const directory = requirePath(params.path);
    let created = true;
    try {
      await fs.access(directory);
      created = false;
    } catch {
      created = true;
    }
    await fs.mkdir(directory, { recursive: true });
    return { path: directory, created };
  }

  private async fsDelete(params: { path: string; recursive?: boolean }): Promise<{ path: string; deleted: boolean }> {
    const target = requirePath(params.path);
    const root = path.parse(target).root;
    if (target.toLowerCase() === root.toLowerCase()) {
      throw new RpcError('blocked', '拒绝删除文件系统根目录', 'blocked');
    }

    try {
      await fs.lstat(target);
    } catch (error) {
      if (errorCode(error) === 'ENOENT') {
        return { path: target, deleted: false };
      }
      throw error;
    }

    await fs.rm(target, { recursive: params.recursive === true, force: true });
    return { path: target, deleted: true };
  }

  private async fsUploadChunk(
    params: FsChunkUploadParams,
  ): Promise<{ path: string; bytesWritten: number; completed: boolean; sha256?: string }> {
    const file = requirePath(params.path);
    if (typeof params.dataBase64 !== 'string') {
      throw new RpcError('invalid_params', 'dataBase64 必须是字符串');
    }

    const publishName = params.publishName;
    if (publishName !== undefined && (!/^\.nexdesk-[a-f0-9-]{36}\.part$/i.test(path.basename(file)) ||
        typeof publishName !== 'string' || !publishName || /[\\/:*?"<>|\x00-\x1f]|[. ]$/.test(publishName) ||
        (params.final && !/^[0-9a-f]{64}$/i.test(params.expectedSha256 ?? '')))) {
      throw new RpcError('invalid_params', '无效的临时文件、目标文件名或校验值');
    }
    const offset = nonNegativeInteger(params.offset, 'offset');
    const totalSize = nonNegativeInteger(params.totalSize, 'totalSize');

    const data = Buffer.from(params.dataBase64, 'base64');
    if (offset + data.length > totalSize) {
      throw new RpcError(
        'invalid_params',
        `分片越界：offset ${offset} + ${data.length} 字节 > totalSize ${totalSize}`,
      );
    }

    await fs.mkdir(path.dirname(file), { recursive: true });

    let handle;
    if (offset === 0) {
      // A first chunk restarts the upload and truncates any stale payload.
      handle = await fs.open(file, publishName ? 'wx+' : 'w+');
    } else {
      try {
        handle = await fs.open(file, 'r+');
      } catch (error) {
        if (errorCode(error) === 'ENOENT') {
          throw new RpcError('offset_gap', `目标文件不存在，无法从 offset ${offset} 续传`);
        }
        throw error;
      }
    }

    try {
      const stats = await handle.stat();
      if (offset > stats.size) {
        throw new RpcError(
          'offset_gap',
          `续传偏移不连续：文件当前 ${stats.size} 字节，请求从 ${offset} 开始`,
        );
      }
      if (data.length > 0) {
        await handle.write(data, 0, data.length, offset);
      }
    } finally {
      await handle.close();
    }

    let digest: string | undefined;
    if (params.final) {
      const full = await fs.readFile(file);
      digest = sha256(full);

      if (full.length !== totalSize) {
        throw new RpcError(
          'size_mismatch',
          `上传完成但文件大小不符：期望 ${totalSize} 字节，实际 ${full.length} 字节`,
        );
      }
      if (
        typeof params.expectedSha256 === 'string' &&
        params.expectedSha256.trim() &&
        digest.toLowerCase() !== params.expectedSha256.trim().toLowerCase()
      ) {
        throw new RpcError(
          'sha256_mismatch',
          `SHA-256 校验失败：期望 ${params.expectedSha256}，实际 ${digest}`,
        );
      }
    }

    let published = file;
    if (params.final && publishName) {
      published = path.join(path.dirname(file), publishName);
      try {
        await fs.link(file, published);
      } catch (error) {
        if (errorCode(error) === 'EEXIST') throw new RpcError('file_exists', '目标文件已存在，请改名后重试');
        throw error;
      }
      await fs.unlink(file).catch(() => {});
    }
    return {
      path: published,
      bytesWritten: offset + data.length,
      completed: params.final === true,
      ...(digest ? { sha256: digest } : {}),
    };
  }

  private async fsDownloadChunk(params: FsChunkDownloadParams): Promise<FsChunkDownloadResult> {
    const file = requirePath(params.path);
    const requestedOffset = nonNegativeInteger(params.offset, 'offset');
    const chunkSize = integerInRange(params.chunkSize, DEFAULT_CHUNK_SIZE, 1, MAX_CHUNK_SIZE);

    const handle = await fs.open(file, 'r');
    try {
      const stats = await handle.stat();
      const offset = Math.min(requestedOffset, stats.size);
      const bytesToRead = Math.min(chunkSize, stats.size - offset);
      const buffer = Buffer.alloc(bytesToRead);
      const { bytesRead } = bytesToRead > 0 ? await handle.read(buffer, 0, bytesToRead, offset) : { bytesRead: 0 };
      const data = buffer.subarray(0, bytesRead);

      return {
        path: file,
        offset,
        totalSize: stats.size,
        dataBase64: data.toString('base64'),
        eof: offset + bytesRead >= stats.size,
        sha256: sha256(data),
      };
    } finally {
      await handle.close();
    }
  }

  private async screenDisplays(): Promise<{ displays: DisplayInfo[] }> {
    return { displays: await this.options.bridge.displays() };
  }

  private async uiWindows(): Promise<{ windows: WindowInfo[] }> {
    return { windows: await this.options.bridge.windows() };
  }

  private async uiTree(params: {
    windowHandle?: string;
    maxDepth?: number;
  }): Promise<{ root: UiNode | null }> {
    return { root: await this.options.bridge.uiaTree(params) };
  }

  async releaseSessionInput(sessionId: string): Promise<void> {
    if (this.inputSessions.delete(sessionId)) {
      await this.options.bridge.statefulInput?.(sessionId, [{ kind: 'release' }]);
    }
  }

  private async inputState(sessionId: string, events: unknown): Promise<RpcMethodMap['input.state']['result']> {
    const bridge = this.options.bridge;
    if (!bridge.statefulInput) throw new RpcError('unsupported_input', '旧版输入桥接');
    if (!Array.isArray(events) || !events.length || events.length > 128) {
      throw new RpcError('invalid_params', '输入批次必须包含 1–128 个事件');
    }
    // The native bridge validates each event and owns the idle release lease.
    if (events.some(event => event?.kind === 'key' || event?.kind === 'button')) {
      this.inputSessions.add(sessionId);
    }
    const reply = await bridge.statefulInput(sessionId, events as DesktopInputEvent[]);
    if (events.length === 1 && events[0]?.kind === 'probe' && reply?.capabilities)
      return { ok: true, capabilities: reply.capabilities };
    return { ok: true };
  }

  private async inputClick(params: {
    x: number;
    y: number;
    button?: 'left' | 'right' | 'middle';
    doubleClick?: boolean;
  }): Promise<{ ok: true }> {
    await this.options.bridge.click(params);
    return { ok: true };
  }

  private async inputMove(params: { x: number; y: number }): Promise<{ ok: true }> {
    await this.options.bridge.move(params);
    return { ok: true };
  }

  private async inputScroll(params: {
    deltaY: number;
    deltaX?: number;
    x?: number;
    y?: number;
  }): Promise<{ ok: true }> {
    await this.options.bridge.scroll(params);
    return { ok: true };
  }

  private async inputType(params: { text: string; pressEnter?: boolean }): Promise<{ ok: true }> {
    await this.options.bridge.type(params);
    return { ok: true };
  }

  private async inputHotkey(params: { keys: string[] }): Promise<{ ok: true }> {
    await this.options.bridge.hotkey(params);
    return { ok: true };
  }

  private async clipboardGet(): Promise<{ text: string }> {
    return { text: await this.options.bridge.clipboardGet() };
  }

  private async clipboardSet(params: { text: string }): Promise<{ ok: true }> {
    if (typeof params.text !== 'string') {
      throw new RpcError('invalid_params', 'text 必须是字符串');
    }
    await this.options.bridge.clipboardSet(params.text);
    return { ok: true };
  }

  private async streamPrepare(params: StreamPrepareParams): Promise<Awaited<ReturnType<typeof prepareStream>>> {
    const { stream, endpoints, displays } = await this.streamInventory();
    return prepareStream(params, endpoints, displays, { capabilities: stream });
  }

  private get directPort(): number {
    const port = this.options.directPort;
    return typeof port === 'function' ? port() : port;
  }

  private async streamInventory(): Promise<Pick<
    RpcMethodMap['stream.status']['result'], 'stream' | 'endpoints' | 'displays'
  >> {
    const [detected, displays] = await Promise.all([
      this.cachedStream() ?? detectStreamingCapabilities(),
      this.safeDisplays(),
    ]);
    const endpoints = this.options.getEndpoints?.() ??
      probeNetworkEndpoints(this.directPort, detected.apolloPort).endpoints;
    const easyTierRunning = Boolean(detected.easyTierRunning || endpoints.some((endpoint) => endpoint.kind === 'easytier'));
    return {
      endpoints,
      displays,
      stream: {
        ...detected,
        virtualDisplayAvailable: detected.virtualDisplayAvailable || displays.some((display) => display.isVirtual),
        easyTierInstalled: Boolean(detected.easyTierInstalled || easyTierRunning),
        easyTierRunning,
        privacyScreenActive: this.privacyScreenActive,
      },
    };
  }

  private async streamStatus(): Promise<RpcMethodMap['stream.status']['result']> {
    return getStreamStatus(await this.streamInventory(), this.directPort, this.options.streamFirewall);
  }

  private async streamBootstrap(params: StreamBootstrapParams): Promise<RpcMethodMap['stream.bootstrap']['result']> {
    return bootstrapStream(params, await this.streamInventory(), this.directPort, this.options.streamFirewall);
  }

  private streamPrivacy(params: Record<string, unknown>): Promise<RpcMethodMap['stream.privacy']['result']> {
    const { enabled } = params;
    if (typeof enabled !== 'boolean') {
      throw new RpcError('invalid_params', 'enabled 必须是布尔值');
    }
    const control = this.options.privacyScreenControl ?? setWindowsPrivacyScreen;
    const change = this.privacyChange.then(async () => {
      try {
        const result = await control(enabled);
        return { ...result, enabled };
      } catch (error) {
        throw new RpcError('privacy_screen_failed', error instanceof Error ? error.message : String(error));
      }
    });
    this.privacyChange = change.catch(() => {});
    return change;
  }

  private async wakeOnLan(params: PowerWolParams): Promise<RpcMethodMap['power.wol']['result']> {
    try {
      return await sendWakeOnLan(params);
    } catch (error) {
      if (error instanceof TypeError || error instanceof RangeError) {
        throw new RpcError('invalid_params', error.message);
      }
      throw error;
    }
  }

  private async streamPairPin(params: { pin: string; clientName?: string }): Promise<{ paired: boolean; message: string }> {
    if (typeof params.pin !== 'string' || !params.pin.trim()) {
      throw new RpcError('invalid_params', 'pin 不能为空');
    }
    return pairApolloPin(params.pin, params.clientName ?? 'NexDesk');
  }

  private netProbe(): RpcMethodMap['net.probe']['result'] {
    const probe = probeNetworkEndpoints(
      this.directPort,
      this.options.apolloPort ?? 47_989,
    );
    return {
      endpoints: probe.endpoints,
      hasPublicIpv6: probe.hasPublicIpv6,
      hasEasyTier: probe.hasEasyTier,
      hasTailscale: probe.hasTailscale,
    };
  }

  private auditRecent(params: { limit?: number }): { events: AuditEvent[] } {
    const limit = integerInRange(params.limit, 50, 1, this.maxAuditEvents());
    return { events: this.getRecentAudit(limit) };
  }
}
