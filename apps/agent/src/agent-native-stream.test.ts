import assert from 'node:assert/strict';
import type { ChildProcess } from 'node:child_process';
import crypto from 'node:crypto';
import { EventEmitter, once } from 'node:events';
import fs from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { PassThrough } from 'node:stream';
import test from 'node:test';
import { setTimeout as delay } from 'node:timers/promises';

import type {
  NativeStreamStartResult,
  NetworkEndpoint,
  PermissionScope,
  WireMessage,
} from '@nexdesk/protocol';
import WebSocket, { WebSocketServer } from 'ws';

import { NexDeskAgent, type NexDeskAgentConfig } from './agent.js';
import { NativeStreamManager, type NativeStreamSpawn } from './native-stream.js';
import type { DesktopBridge } from './winbridge.js';

type Frame<T extends WireMessage['type']> = Extract<WireMessage, { type: T }>;

function receive<T extends WireMessage['type']>(socket: WebSocket, type: T): Promise<Frame<T>> {
  return new Promise((resolve, reject) => {
    const onMessage = (data: WebSocket.RawData): void => {
      const message = JSON.parse(data.toString()) as WireMessage;
      if (message.type === type) {
        cleanup();
        resolve(message as Frame<T>);
      }
    };
    const onClose = (): void => {
      cleanup();
      reject(new Error(`Socket closed before ${type}`));
    };
    const timer = setTimeout(() => {
      cleanup();
      reject(new Error(`Timed out waiting for ${type}`));
    }, 3_000);
    const cleanup = (): void => {
      clearTimeout(timer);
      socket.off('message', onMessage);
      socket.off('close', onClose);
    };
    socket.on('message', onMessage);
    socket.on('close', onClose);
  });
}

function send(socket: WebSocket, frame: WireMessage): void {
  socket.send(JSON.stringify(frame));
}

class FakeHost extends EventEmitter {
  pid = 0; // 0 skips taskkill in forced teardown paths during tests.
  exitCode: number | null = null;
  signalCode: NodeJS.Signals | null = null;
  killed = false;
  stdout = new PassThrough();
  stderr = new PassThrough();
  stdin = new PassThrough();
  written = '';

  constructor() {
    super();
    this.stdin.on('data', (chunk: Buffer) => {
      this.written += chunk.toString('utf8');
      if (this.written.includes('stop')) queueMicrotask(() => this.finish(0));
    });
    this.stdin.on('error', () => undefined);
    this.stdout.on('error', () => undefined);
    this.stderr.on('error', () => undefined);
  }

  kill(): boolean {
    this.killed = true;
    this.finish(null, 'SIGTERM');
    return true;
  }

  finish(code: number | null, signal: NodeJS.Signals | null = null): void {
    if (this.exitCode !== null || this.signalCode !== null) return;
    this.exitCode = code;
    this.signalCode = signal;
    this.emit('exit', code, signal);
    this.emit('close', code, signal);
  }
}

const bridge: DesktopBridge = {
  async displays() { return []; },
  async screenshot() { return { displayIndex: 0, width: 0, height: 0, mimeType: 'image/png', base64: '' }; },
  async windows() { return []; },
  async uiaTree() { return null; },
  async click() {},
  async move() {},
  async scroll() {},
  async type() {},
  async hotkey() {},
  async clipboardGet() { return ''; },
  async clipboardSet() {},
  async showAssistDialog() { return { approved: true, grantedScopes: [] }; },
  startStatusBar() { return { updateActivity() {}, close() {} }; },
};

function argOf(args: string[], flag: string): string | undefined {
  const index = args.indexOf(flag);
  return index >= 0 ? args[index + 1] : undefined;
}

test('Agent nativeStream RPC: one-time key via env only, scope-gated input, audited without secrets, stopped on stop/revoke', { timeout: 10_000 }, async (t) => {
  const signaling = new WebSocketServer({ host: '127.0.0.1', port: 0 });
  await once(signaling, 'listening');
  t.after(async () => {
    for (const client of signaling.clients) client.terminate();
    await new Promise<void>((resolve) => signaling.close(() => resolve()));
  });
  const address = signaling.address();
  assert.ok(address && typeof address === 'object');

  const spawnCalls: Array<{ args: string[]; env: NodeJS.ProcessEnv }> = [];
  const hosts: FakeHost[] = [];
  const spawnProcess: NativeStreamSpawn = (_command, args, options) => {
    const call = { args: [...args], env: { ...options.env } };
    spawnCalls.push(call);
    const child = new FakeHost();
    hosts.push(child);
    queueMicrotask(() => {
      child.emit('spawn');
      child.stdout.write(JSON.stringify({
        ok: true,
        port: 43000 + spawnCalls.length,
        sessionId: Number(argOf(call.args, '--session-id')),
        codec: 'hevc',
        audio: argOf(call.args, '--audio') ?? 'pcm16',
        encryption: argOf(call.args, '--encryption') ?? 'gcm',
        allowInput: argOf(call.args, '--allow-input') === 'true',
      }) + '\n');
    });
    return child as unknown as ChildProcess;
  };
  const endpoints: NetworkEndpoint[] = [
    { kind: 'ipv4_lan', host: '192.168.1.32', port: 18791, priority: 80, interfaceName: '以太网' },
    { kind: 'ipv4_lan', host: '172.25.0.1', port: 18791, priority: 80, interfaceName: 'vEthernet (WSL)' },
  ];
  const manager = new NativeStreamManager({
    resolveExecutable: () => 'C:\\fake\\NexDesk.Stream.Host.exe',
    spawnProcess,
    env: {},
    getEndpoints: () => endpoints,
  });

  const dataDir = await fs.mkdtemp(path.join(os.tmpdir(), 'nexdesk-agent-native-'));
  t.after(() => fs.rm(dataDir, { recursive: true, force: true }));
  const registered = new Promise<{ socket: WebSocket; frame: Frame<'agent.register'> }>((resolve, reject) => {
    signaling.once('connection', (socket) => {
      void receive(socket, 'agent.register').then((frame) => resolve({ socket, frame }), reject);
    });
  });
  const config: NexDeskAgentConfig = {
    mode: 'assist',
    dataDir,
    serverUrl: `ws://127.0.0.1:${address.port}/ws`,
    directPort: 0,
    localApiPort: 0,
    bridge,
    autoApprove: true,
    nativeStreamManager: manager,
  };
  const agent = new NexDeskAgent(config);
  t.after(async () => {
    await agent.stop();
    await manager.stopAll();
  });
  await agent.start();
  const { socket: signalingSocket } = await registered;

  // Approve a view-only assist session (no input_control) and grant the direct endpoint.
  const decision = receive(signalingSocket, 'assist.decision');
  send(signalingSocket, {
    type: 'assist.request',
    requestId: 'assist-native',
    sessionId: 'sess-native',
    controllerId: 'ctrl-native',
    controllerLabel: 'Native Test Controller',
    requestedScopes: ['view_screen'],
  });
  const approved = await decision;
  assert.equal(approved.approved, true);
  const grant: Frame<'session.direct_grant'> = {
    type: 'session.direct_grant',
    sessionId: 'sess-native',
    controllerId: 'ctrl-native',
    controllerLabel: 'Native Test Controller',
    grantedScopes: ['view_screen'] as PermissionScope[],
    directToken: crypto.randomBytes(24).toString('hex'),
    expiresAt: Date.now() + 30_000,
  };
  send(signalingSocket, grant);
  await delay(50); // let the agent apply the direct grant

  const direct = new WebSocket(`ws://127.0.0.1:${agent.getStatus().directPort}/direct`);
  t.after(() => direct.terminate());
  await once(direct, 'open', { signal: AbortSignal.timeout(2_000) });
  const authed = receive(direct, 'direct.authed');
  send(direct, {
    type: 'direct.auth',
    controllerId: grant.controllerId,
    sessionId: grant.sessionId,
    directToken: grant.directToken,
  });
  assert.equal((await authed).ok, true);

  const rpc = async (requestId: string, method: 'nativeStream.start' | 'nativeStream.stop', params: Record<string, unknown>) => {
    const reply = receive(direct, 'rpc.response');
    send(direct, {
      type: 'rpc.request',
      requestId,
      sessionId: grant.sessionId,
      actor: 'ctrl-native',
      method,
      params,
    } as unknown as Frame<'rpc.request'>);
    const response = await reply;
    assert.equal(response.requestId, requestId);
    return response;
  };

  // 1. Start: key generated by the agent is returned to the controller, passed to the host via env only.
  const firstReply = await rpc('start-1', 'nativeStream.start', { fps: 90 });
  assert.equal(firstReply.ok, true, firstReply.error?.message);
  const first = firstReply.result as NativeStreamStartResult;
  assert.equal(first.ok, true);
  assert.match(first.sessionKeyHex, /^[0-9a-f]{64}$/);
  assert.equal(first.udpPort, 43001);
  assert.equal(first.codec, 'hevc');
  assert.equal(first.encryption, 'gcm');
  assert.equal(first.audio, 'pcm16');
  assert.equal(first.allowInput, false); // view_screen-only session cannot inject input
  assert.deepEqual(first.endpoints, [
    { kind: 'ipv4_lan', host: '192.168.1.32', port: 43001, priority: 80, interfaceName: '以太网' },
  ]);
  assert.equal(spawnCalls.length, 1);
  assert.equal(argOf(spawnCalls[0]!.args, '--fps'), '90');
  assert.equal(argOf(spawnCalls[0]!.args, '--allow-input'), 'false');
  assert.equal(argOf(spawnCalls[0]!.args, '--session-key-env'), 'NEXDESK_NATIVE_STREAM_KEY');
  assert.ok(!spawnCalls[0]!.args.join(' ').includes(first.sessionKeyHex));
  assert.equal(spawnCalls[0]!.env.NEXDESK_NATIVE_STREAM_KEY, first.sessionKeyHex);
  assert.equal(manager.activeStreamIds().get(grant.sessionId), first.streamId);

  // 2. Audit trail and status snapshots never contain key material.
  const status = agent.getStatus();
  const audit = status.audit.find((event) => event.method === 'nativeStream.start');
  assert.ok(audit, 'expected a nativeStream.start audit event');
  assert.match(audit!.summary, /原生直连串流/);
  assert.match(audit!.summary, /90fps/);
  const serializedStatus = JSON.stringify(status);
  assert.ok(!serializedStatus.includes(first.sessionKeyHex));
  assert.ok(!serializedStatus.includes('sessionKeyHex'));
  for (const call of spawnCalls) {
    assert.ok(!call.args.join(' ').includes(first.sessionKeyHex));
  }

  // 3. A second start replaces the previous host with a fresh one-time key.
  const secondReply = await rpc('start-2', 'nativeStream.start', { fps: 60, codec: 'h264' });
  assert.equal(secondReply.ok, true, secondReply.error?.message);
  const second = secondReply.result as NativeStreamStartResult;
  assert.notEqual(second.sessionKeyHex, first.sessionKeyHex);
  assert.equal(second.udpPort, 43002);
  assert.equal(spawnCalls.length, 2);
  assert.equal(hosts[0]!.written, 'stop\n');
  assert.equal(hosts[0]!.exitCode, 0);
  assert.equal(hosts[1]!.written, '');

  // 4. nativeStream.stop stops the current host and returns { ok: true }.
  const stopReply = await rpc('stop-1', 'nativeStream.stop', { streamId: second.streamId });
  assert.equal(stopReply.ok, true, stopReply.error?.message);
  assert.deepEqual(stopReply.result, { ok: true });
  assert.equal(hosts[1]!.written, 'stop\n');
  assert.equal(hosts[1]!.exitCode, 0);
  assert.equal(manager.activeStreamIds().size, 0);

  // 5. Starting again, then revoking the session (clearSession) stops the host process too.
  const thirdReply = await rpc('start-3', 'nativeStream.start', {});
  assert.equal(thirdReply.ok, true, thirdReply.error?.message);
  assert.equal(spawnCalls.length, 3);
  assert.equal(manager.activeStreamIds().size, 1);
  send(signalingSocket, { type: 'assist.revoke', sessionId: grant.sessionId, reason: 'test revoke' });
  const deadline = Date.now() + 3_000;
  while (hosts[2]!.written !== 'stop\n' && Date.now() < deadline) await delay(10);
  assert.equal(hosts[2]!.written, 'stop\n');
  assert.equal(hosts[2]!.exitCode, 0);
  assert.equal(manager.activeStreamIds().size, 0);

  // The audit trail still holds no key material after all three starts.
  const finalStatus = JSON.stringify(agent.getStatus());
  for (const key of [first.sessionKeyHex, second.sessionKeyHex, (thirdReply.result as NativeStreamStartResult).sessionKeyHex]) {
    assert.ok(!finalStatus.includes(key));
  }
});

test('Agent nativeStream RPC enforces ai_automation for AI actors (--allow-input false without it, true with it)', { timeout: 10_000 }, async (t) => {
  const signaling = new WebSocketServer({ host: '127.0.0.1', port: 0 });
  await once(signaling, 'listening');
  t.after(async () => {
    for (const client of signaling.clients) client.terminate();
    await new Promise<void>((resolve) => signaling.close(() => resolve()));
  });
  const address = signaling.address();
  assert.ok(address && typeof address === 'object');

  const spawnCalls: Array<{ args: string[]; env: NodeJS.ProcessEnv }> = [];
  const hosts: FakeHost[] = [];
  const spawnProcess: NativeStreamSpawn = (_command, args, options) => {
    const call = { args: [...args], env: { ...options.env } };
    spawnCalls.push(call);
    const child = new FakeHost();
    hosts.push(child);
    queueMicrotask(() => {
      child.emit('spawn');
      child.stdout.write(JSON.stringify({
        ok: true,
        port: 44000 + spawnCalls.length,
        sessionId: Number(argOf(call.args, '--session-id')),
        codec: 'hevc',
        audio: argOf(call.args, '--audio') ?? 'pcm16',
        encryption: argOf(call.args, '--encryption') ?? 'gcm',
        allowInput: argOf(call.args, '--allow-input') === 'true',
      }) + '\n');
    });
    return child as unknown as ChildProcess;
  };
  const manager = new NativeStreamManager({
    resolveExecutable: () => 'C:\\fake\\NexDesk.Stream.Host.exe',
    spawnProcess,
    env: {},
    getEndpoints: () => [{ kind: 'ipv4_lan', host: '192.168.1.32', port: 18791, priority: 80, interfaceName: '以太网' }],
  });
  const dataDir = await fs.mkdtemp(path.join(os.tmpdir(), 'nexdesk-agent-native-ai-'));
  t.after(() => fs.rm(dataDir, { recursive: true, force: true }));
  const registered = new Promise<{ socket: WebSocket; frame: Frame<'agent.register'> }>((resolve, reject) => {
    signaling.once('connection', (socket) => {
      void receive(socket, 'agent.register').then((frame) => resolve({ socket, frame }), reject);
    });
  });
  const agent = new NexDeskAgent({
    mode: 'assist',
    dataDir,
    serverUrl: `ws://127.0.0.1:${address.port}/ws`,
    directPort: 0,
    localApiPort: 0,
    bridge,
    autoApprove: true,
    nativeStreamManager: manager,
  });
  t.after(async () => {
    await agent.stop();
    await manager.stopAll();
  });
  await agent.start();
  const { socket: signalingSocket } = await registered;

  async function openSession(sessionId: string, scopes: PermissionScope[]) {
    const decision = receive(signalingSocket, 'assist.decision');
    send(signalingSocket, {
      type: 'assist.request',
      requestId: 'req-' + sessionId,
      sessionId,
      controllerId: 'ctrl-' + sessionId,
      controllerLabel: 'AI Controller',
      requestedScopes: scopes,
    });
    const approved = await decision;
    assert.equal(approved.approved, true);
    const grant: Frame<'session.direct_grant'> = {
      type: 'session.direct_grant',
      sessionId,
      controllerId: 'ctrl-' + sessionId,
      controllerLabel: 'AI Controller',
      grantedScopes: scopes,
      directToken: crypto.randomBytes(24).toString('hex'),
      expiresAt: Date.now() + 30_000,
    };
    send(signalingSocket, grant);
    await delay(50);
    const direct = new WebSocket(`ws://127.0.0.1:${agent.getStatus().directPort}/direct`);
    await once(direct, 'open', { signal: AbortSignal.timeout(2_000) });
    const authed = receive(direct, 'direct.authed');
    send(direct, {
      type: 'direct.auth',
      controllerId: grant.controllerId,
      sessionId: grant.sessionId,
      directToken: grant.directToken,
    });
    assert.equal((await authed).ok, true);
    const rpc = async (
      requestId: string,
      actor: string,
      method: 'nativeStream.start' | 'nativeStream.stop',
      params: Record<string, unknown>,
    ) => {
      const reply = receive(direct, 'rpc.response');
      send(direct, {
        type: 'rpc.request', requestId, sessionId, actor, method, params,
      } as unknown as Frame<'rpc.request'>);
      const response = await reply;
      assert.equal(response.requestId, requestId);
      return response;
    };
    return { direct, rpc };
  }

  // 1. AI actor has view_screen + input_control but lacks ai_automation: forced read-only.
  const first = await openSession('sess-ai-no-gate', ['view_screen', 'input_control']);
  t.after(() => first.direct.terminate());
  const deniedInput = await first.rpc('start-ai-1', 'ai:codex', 'nativeStream.start', { fps: 60 });
  assert.equal(deniedInput.ok, true, deniedInput.error?.message);
  const readOnlyTicket = deniedInput.result as NativeStreamStartResult;
  assert.equal(readOnlyTicket.allowInput, false);
  assert.equal(argOf(spawnCalls[0]!.args, '--allow-input'), 'false');
  const firstStop = await first.rpc('stop-ai-1', 'ai:codex', 'nativeStream.stop', {});
  assert.equal(firstStop.ok, true, firstStop.error?.message);
  send(signalingSocket, { type: 'assist.revoke', sessionId: 'sess-ai-no-gate', reason: 'test' });
  await delay(80);

  // 2. AI actor with ai_automation gets the input-capable host.
  const second = await openSession('sess-ai-gated', ['view_screen', 'input_control', 'ai_automation']);
  t.after(() => second.direct.terminate());
  const allowedInput = await second.rpc('start-ai-2', 'ai:codex', 'nativeStream.start', { fps: 60 });
  assert.equal(allowedInput.ok, true, allowedInput.error?.message);
  const inputTicket = allowedInput.result as NativeStreamStartResult;
  assert.equal(inputTicket.allowInput, true);
  assert.equal(argOf(spawnCalls[1]!.args, '--allow-input'), 'true');
  const secondStop = await second.rpc('stop-ai-2', 'ai:codex', 'nativeStream.stop', {});
  assert.equal(secondStop.ok, true, secondStop.error?.message);
  assert.ok(hosts.every((host) => host.exitCode === 0));
});
