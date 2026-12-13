import { spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { createInterface } from 'node:readline';

import {
  SYSTEM_AUDIO_MAX_READ_BYTES,
  type SystemAudioReadResult,
  type SystemAudioStreamParams,
} from '@nexdesk/protocol';

import type { DesktopBridge } from './winbridge.js';

type EndReason = Extract<SystemAudioReadResult, { state: 'ended' }>['reason'];
const IDLE_MS = 4_000;
const APPROVAL_MS = 22_000;
const SHARE_MS = 5 * 60_000;
const MAX_QUEUE_BYTES = SYSTEM_AUDIO_MAX_READ_BYTES * 2;

export interface SystemAudioProcess {
  closed: Promise<EndReason>;
  stop(): void;
}

export interface SystemAudioSink {
  ready(): void;
  pcm(bytes: Buffer): void;
}

export function spawnSystemAudio(executable: string, controller: string, sink: SystemAudioSink): SystemAudioProcess {
  const child = spawn(executable, ['audio-loopback', '--controller', controller], {
    windowsHide: true,
    stdio: ['pipe', 'pipe', 'ignore'],
  });
  let reason: EndReason = 'unavailable';
  let killTimer: NodeJS.Timeout | undefined;
  let stopping = false;
  const lines = createInterface({ input: child.stdout });
  lines.on('line', (line) => {
    if (stopping || line.length > SYSTEM_AUDIO_MAX_READ_BYTES * 2) return;
    try {
      const payload = JSON.parse(line);
      if (payload.event === 'ready') {
        sink.ready();
      } else if (payload.event === 'pcm' && typeof payload.data === 'string') {
        sink.pcm(Buffer.from(payload.data, 'base64'));
      } else if (payload.event === 'ended' &&
                 ['denied', 'stopped', 'expired', 'unavailable'].includes(payload.reason)) {
        reason = payload.reason;
      }
    } catch {
      // An older WinBridge or a malformed line cannot activate audio.
    }
  });
  child.on('error', () => {});
  child.stdin.on('error', () => {});
  const closed = new Promise<EndReason>((resolve) => child.once('close', () => {
    clearTimeout(killTimer);
    lines.close();
    resolve(reason);
  }));
  return {
    closed,
    stop() {
      if (stopping) return;
      stopping = true;
      lines.close();
      child.stdout.resume();
      child.stdin.end();
      killTimer = setTimeout(() => child.kill(), 750);
      killTimer.unref();
    },
  };
}

interface Lease {
  sessionId: string;
  streamId: string;
  process?: SystemAudioProcess;
  idle?: NodeJS.Timeout;
  deadline?: NodeJS.Timeout;
  playing: boolean;
  pcm: Buffer;
}

export class SystemAudioSessions {
  private lease?: Lease;
  private closing?: Promise<EndReason>;
  private readonly ended = new Map<string, { streamId: string; reason: EndReason }>();

  constructor(private readonly bridge: DesktopBridge, private readonly idleMs = IDLE_MS) {}

  async available(): Promise<boolean> {
    return Boolean(this.bridge.startSystemAudio &&
      await this.bridge.supportsSystemAudio?.().catch(() => false));
  }

  start(sessionId: string, controller: string): SystemAudioStreamParams | undefined {
    if (this.lease || this.closing || !this.bridge.startSystemAudio) return undefined;
    const lease: Lease = { sessionId, streamId: randomUUID(), playing: false, pcm: Buffer.alloc(0) };
    this.ended.delete(sessionId);
    this.lease = lease;
    this.setDeadline(lease, APPROVAL_MS);
    try {
      lease.process = this.bridge.startSystemAudio(controller, {
        ready: () => {
          if (this.lease !== lease || lease.playing) return;
          lease.playing = true;
          this.setDeadline(lease, SHARE_MS);
        },
        pcm: (bytes) => {
          if (this.lease !== lease || !lease.playing || bytes.length % 2 ||
              !bytes.length || bytes.length > SYSTEM_AUDIO_MAX_READ_BYTES) return;
          const tail = lease.pcm.subarray(Math.max(0, lease.pcm.length + bytes.length - MAX_QUEUE_BYTES));
          lease.pcm = Buffer.concat([tail, bytes]);
        },
      });
      void lease.process.closed.then((reason) => this.finish(lease, reason));
    } catch {
      this.finish(lease, 'unavailable');
    }
    if (this.lease === lease) this.refreshIdle(lease);
    return { streamId: lease.streamId };
  }

  read(sessionId: string, streamId: string): SystemAudioReadResult {
    const lease = this.lease;
    if (!lease || lease.sessionId !== sessionId || lease.streamId !== streamId) {
      const last = this.ended.get(sessionId);
      return { state: 'ended', reason: last?.streamId === streamId ? last.reason : 'stopped' };
    }
    this.refreshIdle(lease);
    if (!lease.playing) return { state: 'pending' };
    // Prefer recent playback when a congested route falls behind.
    const pcmBase64 = lease.pcm.subarray(-SYSTEM_AUDIO_MAX_READ_BYTES).toString('base64');
    lease.pcm = Buffer.alloc(0);
    return { state: 'playing', pcmBase64 };
  }

  stop(sessionId: string, streamId?: string): boolean {
    const lease = this.lease;
    if (!lease || lease.sessionId !== sessionId || (streamId !== undefined && lease.streamId !== streamId)) {
      return false;
    }
    this.finish(lease, 'stopped', true);
    return true;
  }

  release(sessionId: string): void {
    this.stop(sessionId);
    this.ended.delete(sessionId);
  }

  async waitForClose(): Promise<void> {
    await this.closing;
  }

  private refreshIdle(lease: Lease): void {
    clearTimeout(lease.idle);
    lease.idle = setTimeout(() => this.finish(lease, 'expired', true), this.idleMs);
    lease.idle.unref();
  }

  private setDeadline(lease: Lease, timeout: number): void {
    clearTimeout(lease.deadline);
    lease.deadline = setTimeout(() => this.finish(lease, 'expired', true), timeout);
    lease.deadline.unref();
  }

  private finish(lease: Lease, reason: EndReason, close = false): void {
    if (this.lease !== lease) return;
    this.lease = undefined;
    clearTimeout(lease.idle);
    clearTimeout(lease.deadline);
    lease.pcm = Buffer.alloc(0);
    this.ended.set(lease.sessionId, { streamId: lease.streamId, reason });
    const process = lease.process;
    if (close && process) {
      this.closing = process.closed;
      void process.closed.then(() => { this.closing = undefined; });
      process.stop();
    }
  }
}
