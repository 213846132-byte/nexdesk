import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import { createSocket } from 'node:dgram';
import { once } from 'node:events';
import fs from 'node:fs/promises';
import { createServer } from 'node:net';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { setTimeout as delay } from 'node:timers/promises';

import {
  ALL_PERMISSION_SCOPES,
  SYSTEM_AUDIO_MAX_READ_BYTES,
  type DisplayInfo,
  type InputClickParams,
  type InputHotkeyParams,
  type InputMoveParams,
  type InputScrollParams,
  type InputTypeParams,
  type NetworkEndpoint,
  type PermissionScope,
  type ScreenCaptureParams,
  type ScreenCaptureResult,
  type StreamCapabilities,
  type UiNode,
  type WindowInfo,
  type WireMessage,
} from '@nexdesk/protocol';
import WebSocket, { WebSocketServer } from 'ws';

import { NexDeskAgent, type NexDeskAgentConfig } from './agent.js';
import { collectMacAddresses, probeNetworkEndpoints, type NetworkInterfaceMap } from './network.js';
import { RpcError, RpcExecutor, type RpcCallContext, type RpcExecutorOptions } from './rpc.js';
import { prepareStream } from './stream.js';
import { SystemAudioSessions, type SystemAudioProcess, type SystemAudioSink } from './system-audio.js';
import { TrustStore } from './trust-store.js';
import { buildMagicPacket } from './wol.js';
import { videoPacketReader } from './winbridge.js';
import type {
  AssistDialogRequest,
  AssistDialogResult,
  DesktopBridge,
  StatusBarHandle,
} from './winbridge.js';

test('video stdout handles split and coalesced NXV1 packets and rejects corrupt lengths', () => {
  const key = Buffer.from('4e58563101000aa00578563412050000000000000165', 'hex');
  const delta = Buffer.from(key);
  delta[4] = 0;
  delta[21] = 0x41;
  const frames: Buffer[] = [];
  const consume = videoPacketReader((packet) => frames.push(packet));
  consume(key.subarray(0, 8));
  consume(key.subarray(8, 18));
  assert.deepEqual(frames, []);
  consume(Buffer.concat([key.subarray(18), delta, key.subarray(0, 2)]));
  assert.deepEqual(frames, [key, delta]);
  consume(key.subarray(2));
  assert.deepEqual(frames, [key, delta, key]);
  const invalid = Buffer.from(key);
  invalid.writeUInt32LE(0xffffffff, 13);
  assert.throws(() => consume(invalid), /Invalid NXV1 header/);
});

function sha256(data: string | Buffer): string {
  return crypto.createHash('sha256').update(data).digest('hex');
}

function v4(address: string): os.NetworkInterfaceInfo {
  return {
    address,
    netmask: '255.255.255.0',
    family: 'IPv4',
    mac: '00:11:22:33:44:55',
    internal: false,
    cidr: `${address}/24`,
  };
}

function v6(address: string): os.NetworkInterfaceInfo {
  return {
    address,
    netmask: 'ffff:ffff:ffff:ffff::',
    family: 'IPv6',
    mac: '00:11:22:33:44:55',
    internal: false,
    cidr: `${address}/64`,
    scopeid: 0,
  };
}

class MockBridge implements DesktopBridge {
  readonly displayFixtures: DisplayInfo[] = [
    {
      index: 0,
      name: 'Mock Display',
      primary: true,
      x: 0,
      y: 0,
      width: 2560,
      height: 1440,
      refreshRate: 144,
      isVirtual: false,
    },
  ];

  async displays(): Promise<DisplayInfo[]> {
    return this.displayFixtures;
  }

  async screenshot(params: ScreenCaptureParams): Promise<ScreenCaptureResult> {
    return {
      displayIndex: params.displayIndex ?? 0,
      width: 100,
      height: 100,
      mimeType: 'image/png',
      base64: '',
    };
  }

  async windows(): Promise<WindowInfo[]> {
    return [];
  }

  async uiaTree(): Promise<UiNode | null> {
    return null;
  }

  async click(_params: InputClickParams): Promise<void> {}

  async move(_params: InputMoveParams): Promise<void> {}

  async scroll(_params: InputScrollParams): Promise<void> {}

  async type(_params: InputTypeParams): Promise<void> {}

  async hotkey(_params: InputHotkeyParams): Promise<void> {}

  async clipboardGet(): Promise<string> {
    return '';
  }

  async clipboardSet(_text: string): Promise<void> {}

  async showAssistDialog(request: AssistDialogRequest): Promise<AssistDialogResult> {
    const grantedScopes = request.requestedScopes.filter(
      (scope): scope is PermissionScope => (ALL_PERMISSION_SCOPES as readonly string[]).includes(scope),
    );
    return { approved: true, grantedScopes };
  }

  startStatusBar(
    _controllerLabel: string,
    _scopes: PermissionScope[],
    _onRevoke: () => void,
  ): StatusBarHandle {
    return {
      updateActivity: (_text: string): void => {},
      close: (): void => {},
    };
  }
}

function makeExecutor(overrides: Partial<RpcExecutorOptions> = {}): RpcExecutor {
  return new RpcExecutor({
    deviceId: 'dev-test',
    mode: 'assist',
    bridge: new MockBridge(),
    directPort: 18_791,
    apolloPort: 47_989,
    ...overrides,
  });
}

class AudioBridge extends MockBridge {
  sink?: SystemAudioSink;
  finish?: (reason: Awaited<SystemAudioProcess['closed']>) => void;
  stops = 0;
  async supportsSystemAudio() { return true; }

  owned = false;
  startSystemAudio(_label: string, sink: SystemAudioSink, owned = false): SystemAudioProcess {
    this.owned = owned;
    this.sink = sink;
    return {
      closed: new Promise((resolve) => { this.finish = resolve; }),
      stop: () => {
        this.stops++;
        this.finish?.('stopped');
      },
    };
  }
}

test('48 kHz keeps the latest 120 ms of PCM', async () => {
  const bridge = new AudioBridge();
  const executor = makeExecutor({ bridge, mode: 'owned' });
  const session = makeContext({ grantedScopes: ['view_screen'], audioControllerLabel: 'Test' });
  const stream = await executor.execute('audio.start', { sampleRate: 48000 }, session);
  bridge.sink!.ready();
  bridge.sink!.pcm(Buffer.alloc(200, 1));
  bridge.sink!.pcm(Buffer.alloc(11520, 2));
  assert.deepEqual(await executor.execute('audio.read', stream, session),
    { state: 'playing', pcmBase64: Buffer.alloc(11520, 2).toString('base64') });
  await executor.execute('audio.stop', stream, session);
});

test('系统音频独立授权、隔离会话、丢弃旧数据和错误停止令牌', async () => {
  const bridge = new AudioBridge();
  const executor = makeExecutor({ bridge, mode: 'owned' });
  const session = makeContext({ grantedScopes: ['view_screen'], audioControllerLabel: 'Test Host' });
  await assert.rejects(executor.execute('audio.start', {}, makeContext()), { code: 'scope_denied' });
  assert.equal((await executor.execute('audio.status', {}, session)).available, true);
  const stream = await executor.execute('audio.start', {}, session);
  assert.equal(bridge.stops, 0);
  bridge.sink!.pcm(Buffer.from([1, 0]));
  assert.deepEqual(await executor.execute('audio.read', stream, session), { state: 'pending' });
  const other = { ...session, sessionId: 'other-session' };
  await assert.rejects(executor.execute('audio.start', {}, other), { code: 'audio_busy' });
  assert.deepEqual(await executor.execute('audio.read', stream, other), { state: 'ended', reason: 'stopped' });
  assert.deepEqual(await executor.execute('audio.stop', stream, other), { stopped: false });

  bridge.sink!.ready();
  assert.deepEqual(await executor.execute('audio.read', stream, session), { state: 'playing', pcmBase64: '' });
  bridge.sink!.pcm(Buffer.alloc(SYSTEM_AUDIO_MAX_READ_BYTES, 1));
  bridge.sink!.pcm(Buffer.alloc(SYSTEM_AUDIO_MAX_READ_BYTES, 2));
  const chunk = await executor.execute('audio.read', stream, session);
  assert.equal(chunk.state, 'playing');
  if (chunk.state === 'playing') {
    assert.deepEqual(Buffer.from(chunk.pcmBase64, 'base64'), Buffer.alloc(SYSTEM_AUDIO_MAX_READ_BYTES, 2));
  }
  assert.equal(executor.getRecentAudit().some(event => event.method === 'audio.read'), false);

  assert.deepEqual(await executor.execute('audio.stop', stream, session), { stopped: true });
  await executor.systemAudio.waitForClose();
  const next = await executor.execute('audio.start', {}, session);
  assert.deepEqual(await executor.execute('audio.stop', stream, session), { stopped: false });
  bridge.finish?.('denied');
  await Promise.resolve();
  assert.deepEqual(await executor.execute('audio.read', next, session), { state: 'ended', reason: 'denied' });
});

test('系统音频在控制端停止拉取后关闭并清除尚未读取的音频', async () => {
  const bridge = new AudioBridge();
  const audio = new SystemAudioSessions(bridge, 30);
  const stream = audio.start('audio-idle', 'Test Host')!;
  bridge.sink!.ready();
  bridge.sink!.pcm(Buffer.from([1, 0]));
  await delay(60);
  assert.equal(bridge.stops, 1);
  assert.deepEqual(audio.read('audio-idle', stream.streamId), { state: 'ended', reason: 'expired' });
});

function makeContext(overrides: Partial<RpcCallContext> = {}): RpcCallContext {
  return {
    sessionId: 'ses-test',
    actor: 'test-controller',
    grantedScopes: ALL_PERMISSION_SCOPES,
    ...overrides,
  };
}

const TEST_CAPABILITIES: StreamCapabilities = {
  apolloInstalled: true,
  apolloRunning: true,
  apolloPort: 47_989,
  virtualDisplayAvailable: true,
  codecs: ['h264', 'hevc', 'av1'],
  maxFps: 144,
  supports444: true,
  supportsHdr: true,
  moonlightPath: 'C:\\Program Files\\Moonlight\\Moonlight.exe',
  apolloWebUrl: 'https://127.0.0.1:47990',
};

const TEST_ENDPOINTS: NetworkEndpoint[] = [
  { kind: 'tailscale', host: '100.101.102.103', port: 18_791, priority: 65 },
  { kind: 'ipv6', host: '2408:8207:aaaa:bbbb::1', port: 18_791, priority: 100 },
  { kind: 'ipv4_lan', host: '192.168.1.20', port: 18_791, priority: 80 },
];

test('安全护栏拦截 format C: 并拒绝 assist 模式下的 confirm 命令', async () => {
  const executor = makeExecutor();
  const context = makeContext();

  await assert.rejects(
    executor.execute('shell.exec', { command: 'format C: /q' }, context),
    (error: unknown) => {
      assert.ok(error instanceof RpcError);
      assert.equal(error.code, 'command_blocked');
      assert.equal(error.riskLevel, 'blocked');
      return true;
    },
  );

  await assert.rejects(
    // "echo shutdown" matches the confirm rule but is harmless if a guard
    // regression ever lets it through to the shell.
    executor.execute('shell.exec', { command: 'echo shutdown' }, context),
    (error: unknown) => {
      assert.ok(error instanceof RpcError);
      assert.equal(error.code, 'command_requires_confirmation');
      assert.equal(error.riskLevel, 'confirm');
      return true;
    },
  );

  const audit = executor.getRecentAudit(10);
  assert.equal(audit.length, 2);
  assert.equal(audit[0]?.status, 'denied');
  assert.equal(audit[0]?.riskLevel, 'confirm');
  assert.equal(audit[1]?.status, 'denied');
  assert.equal(audit[1]?.riskLevel, 'blocked');
});

test('shell.exec 正常执行并返回 stdout', async () => {
  const executor = makeExecutor();
  const result = await executor.execute(
    'shell.exec',
    { command: 'echo nexdesk-ok', shell: 'cmd', timeoutMs: 15_000 },
    makeContext(),
  );

  assert.equal(result.exitCode, 0);
  assert.match(result.stdout, /nexdesk-ok/);
  assert.equal(result.shellUsed, 'cmd');
  assert.equal(result.truncated, false);
  assert.ok(result.durationMs >= 0);
});

test('fs.write / fs.read 往返一致并校验 SHA-256', async (t) => {
  const executor = makeExecutor();
  const context = makeContext();
  const directory = await fs.mkdtemp(path.join(os.tmpdir(), 'nexdesk-fs-'));
  t.after(async () => {
    await fs.rm(directory, { recursive: true, force: true });
  });

  const file = path.join(directory, 'nested', 'hello.txt');
  const content = 'NexDesk 文件传输 ✅\nline2\n';
  const expectedSha = sha256(content);

  const written = await executor.execute(
    'fs.write',
    { path: file, content, createDirs: true },
    context,
  );
  assert.equal(written.bytesWritten, Buffer.byteLength(content, 'utf8'));
  assert.equal(written.sha256, expectedSha);

  const read = await executor.execute('fs.read', { path: file }, context);
  assert.equal(read.content, content);
  assert.equal(read.sha256, expectedSha);
  assert.equal(read.size, Buffer.byteLength(content, 'utf8'));
  assert.equal(read.truncated, false);
});

test('fs.upload_chunk / fs.download_chunk 支持分片、续传与完整性校验', async (t) => {
  const executor = makeExecutor();
  const context = makeContext();
  const directory = await fs.mkdtemp(path.join(os.tmpdir(), 'nexdesk-chunk-'));
  t.after(async () => {
    await fs.rm(directory, { recursive: true, force: true });
  });

  const payload = crypto.randomBytes(300_000);
  const file = path.join(directory, 'large.bin');
  const chunks = [
    payload.subarray(0, 100_000),
    payload.subarray(100_000, 250_000),
    payload.subarray(250_000),
  ];

  let offset = 0;
  const uploadResults = [];
  for (let index = 0; index < chunks.length; index += 1) {
    const chunk = chunks[index] as Buffer;
    const result = await executor.execute(
      'fs.upload_chunk',
      {
        path: file,
        offset,
        dataBase64: chunk.toString('base64'),
        totalSize: payload.length,
        final: index === chunks.length - 1,
        ...(index === chunks.length - 1 ? { expectedSha256: sha256(payload) } : {}),
      },
      context,
    );
    uploadResults.push(result);
    offset += chunk.length;
  }

  assert.equal(uploadResults[0]?.bytesWritten, 100_000);
  assert.equal(uploadResults[1]?.bytesWritten, 250_000);
  assert.equal(uploadResults[2]?.completed, true);
  assert.equal(uploadResults[2]?.sha256, sha256(payload));

  const downloaded: Buffer[] = [];
  let downloadOffset = 0;
  for (;;) {
    const chunk = await executor.execute(
      'fs.download_chunk',
      { path: file, offset: downloadOffset, chunkSize: 131_072 },
      context,
    );
    assert.equal(chunk.totalSize, payload.length);
    const buffer = Buffer.from(chunk.dataBase64, 'base64');
    assert.equal(chunk.sha256, sha256(buffer));
    downloaded.push(buffer);
    downloadOffset = chunk.offset + buffer.length;
    if (chunk.eof) {
      break;
    }
  }

  const assembled = Buffer.concat(downloaded);
  assert.deepEqual(assembled, payload);
  assert.equal(sha256(assembled), sha256(payload));

  const badFile = path.join(directory, 'bad.bin');
  await assert.rejects(
    executor.execute(
      'fs.upload_chunk',
      {
        path: badFile,
        offset: 0,
        dataBase64: Buffer.from('abc').toString('base64'),
        totalSize: 3,
        final: true,
        expectedSha256: '0'.repeat(64),
      },
      context,
    ),
    (error: unknown) => {
      assert.ok(error instanceof RpcError);
      assert.equal(error.code, 'sha256_mismatch');
      return true;
    },
  );
});

test('net.probe 将 NexDeskMesh 虚拟网卡识别为 EasyTier', () => {
  const result = probeNetworkEndpoints(18_791, 47_989, { NexDeskMesh: [v4('10.126.126.2')] });
  assert.equal(result.hasEasyTier, true);
  assert.equal(result.endpoints[0]?.kind, 'easytier');
  assert.equal(result.apolloEndpoints[0]?.kind, 'easytier');
});

test('net.probe 按 IPv6 > LAN > EasyTier > Tailscale 优先级排序', async () => {
  const interfaces: NetworkInterfaceMap = {
    'Wi-Fi': [v6('2408:8207:aaaa:bbbb::1')],
    Ethernet: [v4('192.168.1.20')],
    EasyTier: [v4('10.144.1.2')],
    Tailscale: [v4('100.101.102.103'), v6('fe80::abcd:1')],
    'Local Area Connection* 9': [v6('fe80::1234:5678:9abc:def0%12')],
  };

  const probe = probeNetworkEndpoints(18_791, 47_989, interfaces);
  assert.deepEqual(
    probe.endpoints.map((endpoint) => endpoint.kind),
    ['ipv6', 'ipv4_lan', 'easytier', 'tailscale'],
  );
  assert.deepEqual(
    probe.endpoints.map((endpoint) => endpoint.priority),
    [100, 80, 70, 65],
  );
  assert.ok(probe.endpoints.every((endpoint) => endpoint.port === 18_791));
  assert.ok(probe.apolloEndpoints.every((endpoint) => endpoint.port === 47_989));
  assert.equal(probe.hasPublicIpv6, true);
  assert.equal(probe.hasEasyTier, true);
  assert.equal(probe.hasTailscale, true);

  const executor = makeExecutor();
  const rpcProbe = await executor.execute('net.probe', undefined, makeContext());
  for (let index = 1; index < rpcProbe.endpoints.length; index += 1) {
    assert.ok(
      rpcProbe.endpoints[index - 1]!.priority >= rpcProbe.endpoints[index]!.priority,
      'net.probe 结果必须按优先级降序排列',
    );
  }
});

test('stream.prepare 选出最优地址并生成 Moonlight 参数', async () => {
  const displays: DisplayInfo[] = [
    {
      index: 0,
      name: 'Primary',
      primary: true,
      x: 0,
      y: 0,
      width: 2560,
      height: 1440,
      refreshRate: 144,
    },
  ];

  const prepared = await prepareStream(
    {
      width: 2560,
      height: 1440,
      fps: 120,
      bitrateKbps: 50_000,
      chroma444: true,
      hdr: true,
      clientName: 'NexDesk Test',
    },
    TEST_ENDPOINTS,
    displays,
    { capabilities: TEST_CAPABILITIES },
  );

  assert.equal(prepared.ready, true);
  assert.equal(prepared.recommendedEndpoint?.kind, 'ipv6');
  assert.equal(prepared.recommendedEndpoint?.host, '2408:8207:aaaa:bbbb::1');
  assert.deepEqual(
    prepared.candidates.map((endpoint) => endpoint.kind),
    ['ipv6', 'ipv4_lan', 'tailscale'],
  );
  assert.ok(prepared.candidates.every((endpoint) => endpoint.port === 47_989));
  assert.equal(
    prepared.directControlUrl,
    'ws://[2408:8207:aaaa:bbbb::1]:18791',
  );

  const args = prepared.moonlightArgs;
  assert.equal(args[0], 'stream');
  assert.equal(args[1], '2408:8207:aaaa:bbbb::1');
  assert.ok(args.includes('--resolution'));
  assert.ok(args.includes('2560x1440'));
  assert.ok(args.includes('--fps'));
  assert.ok(args.includes('120'));
  assert.ok(args.includes('--bitrate'));
  assert.ok(args.includes('50000'));
  assert.ok(args.includes('--hdr'));
  assert.ok(args.includes('--chroma'));
  assert.ok(args.includes('444'));

  const executor = makeExecutor({
    getEndpoints: () => TEST_ENDPOINTS,
    getStream: () => TEST_CAPABILITIES,
  });
  const rpcPrepared = await executor.execute(
    'stream.prepare',
    { width: 1920, height: 1080, fps: 60, bitrateKbps: 20_000, hdr: true },
    makeContext(),
  );

  assert.equal(rpcPrepared.recommendedEndpoint?.kind, 'ipv6');
  assert.equal(rpcPrepared.moonlightArgs[1], '2408:8207:aaaa:bbbb::1');
  assert.ok(rpcPrepared.moonlightArgs.includes('--hdr'));
});

type Frame<T extends WireMessage['type']> = Extract<WireMessage, { type: T }>;

function receive<T extends WireMessage['type']>(socket: WebSocket, type: T): Promise<Frame<T>> {
  return new Promise((resolve, reject) => {
    const onMessage = (data: WebSocket.RawData): void => {
      const message = JSON.parse(data.toString()) as WireMessage;
      if (message.type === type) {
        cleanUp();
        resolve(message as Frame<T>);
      }
    };
    const onClose = (): void => {
      cleanUp();
      reject(new Error(`Socket closed before ${type}`));
    };
    const timer = setTimeout(() => {
      cleanUp();
      reject(new Error(`Timed out waiting for ${type}`));
    }, 2_000);
    const cleanUp = (): void => {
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

async function startTestAgent(t: test.TestContext, options: NexDeskAgentConfig = {}) {
  const signaling = new WebSocketServer({ host: '127.0.0.1', port: 0 });
  t.after(async () => {
    for (const client of signaling.clients) {
      client.terminate();
    }
    await new Promise<void>((resolve) => signaling.close(() => resolve()));
  });
  await once(signaling, 'listening');
  const address = signaling.address();
  assert.ok(address && typeof address === 'object');
  const registered = new Promise<{ socket: WebSocket; frame: Frame<'agent.register'> }>((resolve, reject) => {
    signaling.once('connection', (socket) => {
      void receive(socket, 'agent.register').then((frame) => resolve({ socket, frame }), reject);
    });
  });
  const dataDir = options.dataDir ?? await fs.mkdtemp(path.join(os.tmpdir(), 'nexdesk-agent-test-'));
  const agent = new NexDeskAgent({
    dataDir,
    serverUrl: `ws://127.0.0.1:${address.port}/ws`,
    directPort: 0,
    localApiPort: 0,
    bridge: new MockBridge(),
    ...options,
  });
  t.after(async () => {
    await agent.stop();
    if (!options.dataDir) await fs.rm(dataDir, { recursive: true, force: true });
  });
  await agent.start();
  return { agent, ...await registered };
}

async function openDirect(t: test.TestContext, port: number, host = '127.0.0.1'): Promise<WebSocket> {
  const direct = new WebSocket(`ws://${host}:${port}/direct`);
  t.after(() => direct.terminate());
  await once(direct, 'open', { signal: AbortSignal.timeout(1_500) });
  return direct;
}

async function authenticate(direct: WebSocket, grant: Frame<'session.direct_grant'>, token = grant.directToken) {
  const reply = receive(direct, 'direct.authed');
  send(direct, {
    type: 'direct.auth',
    controllerId: grant.controllerId,
    sessionId: grant.sessionId,
    directToken: token,
  });
  return reply;
}

test('Agent 双栈直连认证、RPC 和会话撤销，stop 关闭控制面及管理接口', { timeout: 6_000 }, async (t) => {
  const { agent, frame: register, socket: signaling } = await startTestAgent(t);
  const status = agent.getStatus();
  assert.ok(status.directPort > 0);
  assert.equal(register.directControlPort, status.directPort);
  assert.ok(register.endpoints.every((endpoint) => endpoint.port === status.directPort));
  assert.deepEqual(register.macAddresses, collectMacAddresses());

  const grant: Frame<'session.direct_grant'> = {
    type: 'session.direct_grant',
    sessionId: 'ses-direct',
    controllerId: 'test-controller',
    controllerLabel: 'Test Controller',
    directToken: crypto.randomBytes(24).toString('hex'),
    expiresAt: Date.now() + 5_000,
    grantedScopes: ['view_screen', 'shell_exec'],
  };
  const approved = receive(signaling, 'assist.decision');
  send(signaling, {
    type: 'assist.request',
    requestId: 'assist',
    sessionId: grant.sessionId,
    controllerId: grant.controllerId,
    controllerLabel: grant.controllerLabel,
    requestedScopes: grant.grantedScopes,
  });
  assert.equal((await approved).approved, true);
  send(signaling, grant);

  const v4 = await openDirect(t, status.directPort);
  const v6 = await openDirect(t, status.directPort, '[::1]');
  assert.equal((await authenticate(v4, grant)).ok, true);
  assert.equal((await authenticate(v6, grant)).ok, true);

  const request: Frame<'rpc.request'> = {
    type: 'rpc.request',
    requestId: 'inspect',
    sessionId: grant.sessionId,
    actor: grant.controllerId,
    method: 'screen.displays',
    params: undefined,
  };
  const reply = receive(v6, 'rpc.response');
  send(v6, request);
  const response = await reply;
  assert.equal(response.requestId, request.requestId);
  assert.equal(response.ok, true);
  assert.deepEqual(response.result, { displays: new MockBridge().displayFixtures });

  const denied = receive(v4, 'rpc.response');
  send(v4, {
    ...request, method: 'clipboard.get',
  });
  assert.equal((await denied).error?.code, 'scope_denied');

  const confirmDenied = receive(v4, 'rpc.response');
  send(v4, {
    ...request, method: 'shell.exec', params: { command: 'echo shutdown', allowConfirmBypass: true },
  });
  assert.equal((await confirmDenied).error?.code, 'command_requires_confirmation');

  const wrongToken = await openDirect(t, status.directPort);
  const wrongTokenClosed = once(wrongToken, 'close');
  assert.equal((await authenticate(wrongToken, grant, 'bad-token')).ok, false);
  assert.equal((await wrongTokenClosed)[0], 1008);

  const bothClosed = Promise.all([once(v4, 'close'), once(v6, 'close')]);
  send(signaling, { type: 'assist.revoke', sessionId: grant.sessionId, reason: 'test' });
  await bothClosed;
  assert.equal(agent.getStatus().activeController, undefined);

  const revoked = await openDirect(t, status.directPort);
  assert.equal((await authenticate(revoked, grant)).ok, false);

  const waitingForAuth = await openDirect(t, status.directPort);
  const stopped = Promise.all([once(waitingForAuth, 'close'), once(signaling, 'close')]);
  const url = `http://127.0.0.1:${status.localApiPort}/api/agent/status`;
  const managementReply = await fetch(url);
  assert.equal(managementReply.status, 200);
  const managementStatus = await managementReply.json() as { directPort: number };
  assert.equal(managementStatus.directPort, status.directPort);
  await Promise.all([agent.stop(), agent.stop()]);
  await stopped;
  await assert.rejects(fetch(url));
});

test('已过期直连令牌和 session.closed 关闭已认证连接', { timeout: 6_000 }, async (t) => {
  const { agent, socket: signaling } = await startTestAgent(t, { mode: 'owned' });
  const grant: Frame<'session.direct_grant'> = {
    type: 'session.direct_grant',
    sessionId: 'owned-session',
    controllerId: 'test-controller',
    controllerLabel: 'Test Controller',
    directToken: 'owned-grant',
    expiresAt: Date.now() - 100,
    grantedScopes: ['view_screen'],
  };
  send(signaling, grant);
  const wrong = await openDirect(t, agent.getStatus().directPort);
  assert.equal((await authenticate(wrong, grant)).ok, false);

  send(signaling, { ...grant, expiresAt: Date.now() + 5_000 });
  const direct = await openDirect(t, agent.getStatus().directPort);
  assert.equal((await authenticate(direct, grant)).ok, true);
  const closed = once(direct, 'close');
  send(signaling, { type: 'session.closed', sessionId: grant.sessionId, reason: 'test' });
  await closed;
});

test('only owned playback survives the sharing deadline, idle cleanup remains active', async () => {
  for (const owned of [false, true]) {
    const bridge = new AudioBridge();
    const audio = new SystemAudioSessions(bridge, 4000, 15);
    const { streamId } = audio.start('session', 'host', owned)!;
    bridge.sink!.ready();
    await delay(40);
    assert.deepEqual(audio.read('session', streamId), owned
      ? { state: 'playing', pcmBase64: '' } : { state: 'ended', reason: 'expired' });
    audio.release('session');
    assert.equal(bridge.stops, 1);
  }
});

test('assist and unmarked sessions cannot request owned audio via RPC parameters', async () => {
  for (const mode of ['owned', 'assist'] as const) {
    const bridge = new AudioBridge();
    const executor = makeExecutor({ bridge, mode });
    const ctx = makeContext({ grantedScopes: ['view_screen'], audioControllerLabel: 'Test' });
    const stream = await executor.execute('audio.start', { ...{ mode: 'owned' }, sampleRate: 48000 }, ctx);
    assert.equal(bridge.owned, false);
    assert.deepEqual(await executor.execute('audio.read', stream, ctx), { state: 'pending' });
    await executor.execute('audio.stop', stream, ctx);
  }
});

test('自有直连免确认，并在会话关闭时释放音频', { timeout: 6_000 }, async t => {
  const bridge = new AudioBridge();
  const { agent, socket: signaling } = await startTestAgent(t, { mode: 'owned', bridge });
  const grant: Frame<'session.direct_grant'> = {
    type: 'session.direct_grant',
    sessionId: 'audio-direct',
    controllerId: 'controller',
    controllerLabel: 'Direct Audio',
    directToken: crypto.randomUUID(),
    expiresAt: Date.now() + 10_000,
    grantedScopes: ['view_screen'],
  };
  send(signaling, grant);
  const direct = await openDirect(t, agent.getStatus().directPort);
  assert.equal((await authenticate(direct, grant)).ok, true);

  async function call(method: 'audio.start' | 'audio.read', params: object) {
    const response = receive(direct, 'rpc.response');
    send(direct, {
      type: 'rpc.request', sessionId: grant.sessionId, requestId: crypto.randomUUID(),
      actor: 'human:test', method, params,
    });
    const reply = await response;
    assert.equal(reply.ok, true, JSON.stringify(reply.error));
    return reply.result;
  }

  const stream = await call('audio.start', {}) as { streamId: string };
  assert.equal(bridge.owned, true);
  assert.deepEqual(await call('audio.read', stream), { state: 'pending' });
  bridge.sink?.ready();
  bridge.sink?.pcm(Buffer.from([0, 128]));
  assert.deepEqual(await call('audio.read', stream), { state: 'playing', pcmBase64: 'AIA=' });

  const directClosed = once(direct, 'close');
  send(signaling, { type: 'session.closed', sessionId: grant.sessionId, reason: 'test' });
  await directClosed;
  assert.equal(bridge.stops, 1);
});

test('并存的 owned 与 trusted 会话分别授权、转发 RPC 和关闭直连', { timeout: 8_000 }, async (t) => {
  const dataDir = await fs.mkdtemp(path.join(os.tmpdir(), 'nexdesk-multi-session-'));
  t.after(() => fs.rm(dataDir, { recursive: true, force: true }));
  const trustStore = new TrustStore(dataDir);
  const controllers = ['trusted-a', 'trusted-b'].map((id) => trustStore.issueGrant(id, id, ['view_screen']));

  let barsOpened = 0;
  let barsClosed = 0;
  class CountingBridge extends MockBridge {
    override startStatusBar(): StatusBarHandle {
      barsOpened += 1;
      return { updateActivity() {}, close() { barsClosed += 1; } };
    }
  }
  const { agent, socket } = await startTestAgent(t, { dataDir, mode: 'owned', bridge: new CountingBridge() });
  const makeGrant = (id: string): Frame<'session.direct_grant'> => ({
    type: 'session.direct_grant',
    sessionId: 'session-' + id,
    controllerId: id,
    controllerLabel: id,
    directToken: crypto.randomBytes(24).toString('hex'),
    expiresAt: Date.now() + 10_000,
    grantedScopes: ['view_screen'],
  });
  const owned = makeGrant('owner');
  send(socket, owned);

  const grants: Frame<'session.direct_grant'>[] = [];
  for (const { record, trustToken } of controllers) {
    const grant = makeGrant(record.controllerId);
    grants.push({ ...grant, trustedRequestId: grant.sessionId });
    const answer = receive(socket, 'trust.verified');
    send(socket, {
      type: 'trust.verify', requestId: grant.sessionId, controllerId: grant.controllerId,
      controllerLabel: grant.controllerLabel, trustToken, requestedScopes: ['view_screen', 'input_control'],
    });
    const result = await answer;
    assert.equal(result.approved, true);
    assert.deepEqual(result.grantedScopes, ['view_screen']);
  }
  for (const grant of [...grants].reverse()) send(socket, grant);

  const directById = new Map<string, WebSocket>();
  const rpc = async (channel: WebSocket, sessionId: string) => {
    const response = receive(channel, 'rpc.response');
    send(channel, {
      type: 'rpc.request', requestId: crypto.randomUUID(), sessionId,
      actor: 'human:test', method: 'screen.displays', params: undefined,
    });
    return response;
  };

  for (const grant of [owned, ...grants]) {
    assert.equal((await rpc(socket, grant.sessionId)).ok, true);
    const direct = await openDirect(t, agent.getStatus().directPort);
    assert.equal((await authenticate(direct, grant)).ok, true);
    directById.set(grant.sessionId, direct);
  }
  assert.equal(barsOpened, 1);

  const close = async (sessionId: string) => {
    const directClosed = once(directById.get(sessionId)!, 'close', { signal: AbortSignal.timeout(1_500) });
    send(socket, { type: 'session.closed', sessionId, reason: 'test' });
    await directClosed;
    assert.equal((await rpc(socket, sessionId)).error?.code, 'no_active_session');
  };
  await close(owned.sessionId);
  await close(grants[1]!.sessionId);
  assert.equal(barsClosed, 0);
  assert.equal(agent.getStatus().activeController?.sessionId, grants[0]!.sessionId);
  assert.equal((await rpc(directById.get(grants[0]!.sessionId)!, grants[0]!.sessionId)).ok, true);

  await close(grants[0]!.sessionId);
  assert.equal(barsClosed, 1);
  assert.equal(agent.getStatus().activeController, undefined);
});

test('直连端口被占用时 Agent 继续注册和提供本地管理接口', { timeout: 6_000 }, async (t) => {
  const listener = createServer();
  listener.listen({ host: '::', port: 0, ipv6Only: false });
  t.after(() => new Promise<void>((resolve) => listener.close(() => resolve())));
  await once(listener, 'listening');
  const address = listener.address();
  assert.ok(address && typeof address === 'object');
  const { agent, frame } = await startTestAgent(t, { directPort: address.port });
  assert.equal(agent.getStatus().directPort, -1);
  assert.equal(frame.directControlPort, undefined);
  assert.ok(frame.endpoints.every((endpoint) => endpoint.port <= 0));
  assert.ok(agent.getStatus().localApiPort > 0);
});

test('power.wol 通过 UDP 发出 102 字节魔术包并校验 MAC', { timeout: 4_000 }, async (t) => {
  const receiver = createSocket('udp4');
  t.after(() => receiver.close());
  receiver.bind(0, '127.0.0.1');
  await once(receiver, 'listening');
  const packet = once(receiver, 'message', { signal: AbortSignal.timeout(2_000) });
  const executor = makeExecutor();
  const result = await executor.execute('power.wol', {
    mac: 'ab-CD-12-34-56-78', broadcast: '127.0.0.1', port: receiver.address().port,
  }, makeContext());
  assert.equal(result.mac, 'ab:cd:12:34:56:78');
  assert.equal(result.sent, true);
  const [bytes] = await packet;
  assert.ok(Buffer.isBuffer(bytes));
  assert.equal(bytes.length, 102);
  assert.equal(bytes.subarray(0, 6).toString('hex'), 'ffffffffffff');
  assert.equal(bytes.subarray(6).toString('hex'), 'abcd12345678'.repeat(16));
  assert.deepEqual(buildMagicPacket('abcd12345678'), bytes);
  assert.throws(() => buildMagicPacket('00:00:00:00:00:00'), TypeError);
  await assert.rejects(
    executor.execute('power.wol', { mac: 'ab:cd-12:34:56:78' }, makeContext()),
    { code: 'invalid_params' },
  );
});

test('stream.status 和 bootstrap 体检，dryRun 不配置防火墙且权限失败返回动作', async () => {
  const calls: Array<[number, boolean]> = [];
  const endpoints: NetworkEndpoint[] = [
    ...TEST_ENDPOINTS,
    { kind: 'easytier', host: '10.144.1.2', port: 18_791, priority: 70 },
  ];
  const executor = makeExecutor({
    getEndpoints: () => endpoints,
    getStream: () => TEST_CAPABILITIES,
    streamFirewall: async (port, configure) => {
      calls.push([port, configure]);
      if (configure) {
        throw new Error('配置防火墙需要管理员权限');
      }
      return false;
    },
  });
  const report = await executor.execute('stream.status', undefined, makeContext());
  assert.equal(report.stream.easyTierInstalled, true);
  assert.equal(report.stream.easyTierRunning, true);
  assert.equal(report.stream.privacyScreenActive, false);
  assert.equal(report.firewallReady, false);
  assert.equal(report.displays.length, 1);
  assert.deepEqual(report.endpoints, endpoints);

  const dry = await executor.execute('stream.bootstrap', { dryRun: true, configureFirewall: true }, makeContext());
  assert.equal(dry.dryRun, true);
  assert.match(dry.setupCommand, /scripts\/setup-streaming\.ps1.*-CheckOnly/);
  assert.equal(dry.actions.find((item) => item.id === 'firewall')?.status, 'missing');
  assert.equal(dry.actions.find((item) => item.id === 'easytier')?.status, 'ok');
  assert.deepEqual(calls, [[18_791, false], [18_791, false]]);

  const attempted = await executor.execute('stream.bootstrap', { dryRun: false, configureFirewall: true }, makeContext());
  assert.equal(attempted.dryRun, false);
  const firewall = attempted.actions.find((item) => item.id === 'firewall');
  assert.equal(firewall?.status, 'error');
  assert.match(firewall?.detail ?? '', /管理员权限/);
  assert.deepEqual(calls.slice(2), [[18_791, false], [18_791, true]]);
});

test('stream.prepare 生成 IPv6 Artemis 连接配置，缺少 IPv6 时选 LAN', async () => {
  const params = { width: 3840, height: 2160, fps: 240, bitrateKbps: 60_000, chroma444: true, hdr: true, useVirtualDisplay: true };
  const report = await prepareStream(params, TEST_ENDPOINTS, [], { capabilities: TEST_CAPABILITIES });
  const profile = report.artemisProfile;
  assert.ok(profile);
  assert.deepEqual(
    { ...profile, deepLink: undefined },
    {
      host: '2408:8207:aaaa:bbbb::1', port: 47_989, endpointKind: 'ipv6',
      width: 3840, height: 2160, fps: 144, bitrateKbps: 60_000,
      chroma444: true, hdr: true, useVirtualDisplay: true, appName: 'Desktop', deepLink: undefined,
    },
  );
  const url = new URL(profile.deepLink);
  assert.equal(url.protocol, 'artemis:');
  assert.equal(url.host, 'connect');
  assert.equal(url.searchParams.get('host'), profile.host);
  assert.equal(url.searchParams.get('port'), String(profile.port));
  const lan = await prepareStream(params, TEST_ENDPOINTS.filter((endpoint) => endpoint.kind !== 'ipv6'), [], {
    capabilities: TEST_CAPABILITIES,
  });
  assert.equal(lan.artemisProfile?.host, '192.168.1.20');
});

test('stream.privacy 只报告请求结果，不保证显示器持续熄屏', async () => {
  const changes: boolean[] = [];
  let fail = false;
  const executor = makeExecutor({
    getStream: () => TEST_CAPABILITIES,
    streamFirewall: async () => true,
    privacyScreenControl: async (enabled) => {
      if (fail) {
        throw new Error('display unavailable');
      }
      changes.push(enabled);
      return { method: 'mock-monitor', message: 'mocked' };
    },
  });
  assert.deepEqual(
    await executor.execute('stream.privacy', { enabled: true }, makeContext()),
    { enabled: true, method: 'mock-monitor', message: 'mocked' },
  );
  fail = true;
  await assert.rejects(
    executor.execute('stream.privacy', { enabled: false }, makeContext()),
    { code: 'privacy_screen_failed' },
  );
  assert.equal((await executor.execute('stream.status', undefined, makeContext())).stream.privacyScreenActive, false);
  fail = false;
  await executor.execute('stream.privacy', { enabled: false }, makeContext());
  assert.equal((await executor.execute('stream.status', undefined, makeContext())).stream.privacyScreenActive, false);
  assert.deepEqual(changes, [true, false]);
});

test('collectMacAddresses 规范化、去重并跳过回环和无效 MAC', () => {
  const interfaces: NetworkInterfaceMap = {
    Ethernet: [v4('192.168.0.11'), { ...v6('2408::1'), mac: '00-11-22-33-44-55' }],
    WiFi: [{ ...v4('192.168.0.12'), mac: 'ABCDEF123456' }],
    Loopback: [{ ...v4('127.0.0.1'), mac: '01:22:33:44:55:66' }],
    Virtual: [
      { ...v4('10.0.0.2'), mac: '00:00:00:00:00:00' },
      { ...v4('10.0.0.3'), mac: 'bad-mac' },
      { ...v4('10.0.0.4'), mac: '02:22:33:44:55:66', internal: true },
    ],
  };
  assert.deepEqual(collectMacAddresses(interfaces), ['00:11:22:33:44:55', 'ab:cd:ef:12:34:56']);
});

test('Agent 固定协助和当前会话，重启后免码验证并可撤销', { timeout: 12_000 }, async (t) => {
  const dataDir = await fs.mkdtemp(path.join(os.tmpdir(), 'nexdesk-agent-trust-'));
  t.after(() => fs.rm(dataDir, { recursive: true, force: true }));
  let dialogs = 0;
  let statusBars = 0;
  class TrustBridge extends MockBridge {
    override async showAssistDialog(): Promise<AssistDialogResult> {
      dialogs += 1;
      return { approved: true, grantedScopes: ['view_screen'], trustController: true };
    }

    override startStatusBar(label: string, scopes: PermissionScope[], onRevoke: () => void): StatusBarHandle {
      statusBars += 1;
      return super.startStatusBar(label, scopes, onRevoke);
    }
  }
  const bridge = new TrustBridge();
  const host = await startTestAgent(t, { dataDir, bridge, directPort: -1 });
  const registered = receive(host.socket, 'agent.heartbeat');
  send(host.socket, { type: 'agent.registered', deviceId: host.frame.deviceId, serverTime: Date.now() });
  await registered;
  const assist = receive(host.socket, 'assist.decision');
  send(host.socket, {
    type: 'assist.request',
    sessionId: 'sess-first',
    requestId: 'request-first',
    controllerId: 'ctrl-first',
    controllerLabel: 'Workstation',
    requestedScopes: ['view_screen', 'shell_exec'],
  });
  const decision = await assist;
  assert.equal(decision.trustController, true);
  assert.deepEqual(decision.grantedScopes, ['view_screen']);
  assert.ok(decision.trustGrant);

  const api = 'http://127.0.0.1:' + host.agent.getStatus().localApiPort + '/api/agent';
  const startPin = receive(host.socket, 'trust.grant_active');
  const pinReply = await fetch(api + '/trust/current', { method: 'POST' });
  assert.equal(pinReply.status, 200);
  const { trustGrant } = await startPin;
  assert.notEqual(trustGrant.trustToken, decision.trustGrant.trustToken);
  assert.equal(host.agent.getStatus().activeSessionPinned, true);
  const stored = await fs.readFile(path.join(dataDir, 'trusted-controllers.json'), 'utf8');
  assert.ok(stored.includes(sha256(trustGrant.trustToken)));
  assert.ok(!stored.includes(trustGrant.trustToken));

  const inviteUpdated = receive(host.socket, 'assist.refresh');
  const pinUpdate = fetch(api + '/assist/pin', {
    method: 'POST',
    body: JSON.stringify({ pin: '012345' }),
  });
  const refresh = await inviteUpdated;
  assert.equal(refresh.pin, '012345');
  send(host.socket, {
    type: 'assist.invite',
    requestId: refresh.requestId,
    invite: { deviceId: host.frame.deviceId, assistCode: '482-910-374', pin: '012345', expiresAt: Date.now() + 10_000 },
  });
  const pinStatus = await (await pinUpdate).json() as { pin: string };
  assert.equal(pinStatus.pin, '012345');
  await host.agent.stop();

  const restarted = await startTestAgent(t, { dataDir, bridge, directPort: -1 });
  assert.equal(restarted.frame.deviceId, host.frame.deviceId);
  assert.deepEqual(restarted.frame.trustedIds, [trustGrant.trustId]);
  const verify = receive(restarted.socket, 'trust.verified');
  send(restarted.socket, {
    type: 'trust.verify',
    requestId: 'sess-trusted',
    controllerId: 'ctrl-first',
    controllerLabel: 'Unverified label',
    trustToken: trustGrant.trustToken,
    requestedScopes: ['view_screen', 'shell_exec'],
  });
  const verified = await verify;
  assert.equal(verified.approved, true);
  assert.deepEqual(verified.grantedScopes, ['view_screen']);
  send(restarted.socket, {
    type: 'session.direct_grant',
    sessionId: 'sess-trusted',
    trustedRequestId: 'sess-trusted',
    controllerId: 'ctrl-first',
    controllerLabel: 'Unverified label',
    directToken: crypto.randomBytes(24).toString('hex'),
    expiresAt: Date.now() + 5_000,
    grantedScopes: ['view_screen', 'shell_exec'],
  });
  const rpc = receive(restarted.socket, 'rpc.response');
  send(restarted.socket, {
    type: 'rpc.request',
    sessionId: 'sess-trusted',
    requestId: 'display',
    actor: 'human:test',
    method: 'screen.displays',
    params: undefined,
  });
  assert.equal((await rpc).ok, true);
  assert.equal(dialogs, 1);
  assert.equal(statusBars, 2);
  assert.equal(restarted.agent.getStatus().activeController?.label, 'Workstation');
  assert.ok(restarted.agent.getStatus().trustedControllers[0]?.lastUsedAt);

  const revoke = receive(restarted.socket, 'trust.revoked');
  const apiAfterRestart = 'http://127.0.0.1:' + restarted.agent.getStatus().localApiPort + '/api/agent';
  const revoked = await fetch(apiAfterRestart + '/trust/revoke', {
    method: 'POST',
    body: JSON.stringify({ trustId: trustGrant.trustId }),
  });
  assert.deepEqual(await revoked.json(), { ok: true, revoked: true });
  assert.equal((await revoke).controllerId, 'ctrl-first');
  assert.equal(restarted.agent.getStatus().activeController, undefined);
  assert.deepEqual(await (await fetch(apiAfterRestart + '/trusted')).json(), { trustedControllers: [] });

  const bad = receive(restarted.socket, 'trust.verified');
  send(restarted.socket, {
    type: 'trust.verify',
    requestId: 'sess-revoked',
    controllerId: 'ctrl-first',
    controllerLabel: 'Workstation',
    trustToken: trustGrant.trustToken,
    requestedScopes: ['view_screen'],
  });
  assert.equal((await bad).approved, false);
});

test('收到 4002 (device replaced) 时 Agent 停止自动重连，避免双实例互踢报错风暴', { timeout: 8_000 }, async (t) => {
  const dataDir = await fs.mkdtemp(path.join(os.tmpdir(), 'nexdesk-agent-dup-'));
  t.after(() => fs.rm(dataDir, { recursive: true, force: true }));
  let connections = 0;
  const wss = new WebSocketServer({ host: '127.0.0.1', port: 0 });
  t.after(() => new Promise<void>((resolve) => wss.close(() => resolve())));
  await once(wss, 'listening');
  const address = wss.address() as { port: number };

  wss.on('connection', (socket) => {
    connections += 1;
    socket.once('message', () => {
      socket.close(4002, 'device replaced');
    });
  });

  const agent = new NexDeskAgent({
    mode: 'assist',
    serverUrl: `ws://127.0.0.1:${address.port}/ws`,
    localApiPort: 0,
    directPort: -1,
    dataDir,
    bridge: new MockBridge(),
  });
  t.after(() => agent.stop());
  await agent.start();

  await new Promise((resolve) => setTimeout(resolve, 1_500));
  assert.equal(connections, 1, 'Agent should not reconnect after 4002 device replaced');
  const response = await fetch(`http://127.0.0.1:${agent.getStatus().localApiPort}/api/agent/status`);
  assert.equal(response.status, 200);
  const status = await response.json() as ReturnType<NexDeskAgent['getStatus']>;
  assert.equal(status.online, false);
  assert.equal(status.lastCloseCode, 4002);
  assert.equal(status.lastError, 'device replaced');
  assert.equal(status.serverUrl, `ws://127.0.0.1:${address.port}/ws`);
});


test('Agent reconfigure persists account binding and refreshes assist codes in owned mode', { timeout: 10_000 }, async (t) => {
  const directory = await fs.mkdtemp(path.join(os.tmpdir(), 'nexdesk-agent-config-'));
  const previous = process.env.NEXDESK_CONFIG_DIR;
  process.env.NEXDESK_CONFIG_DIR = directory;
  t.after(async () => {
    if (previous === undefined) delete process.env.NEXDESK_CONFIG_DIR;
    else process.env.NEXDESK_CONFIG_DIR = previous;
    await fs.rm(directory, { recursive: true, force: true });
  });
  const initial = await startTestAgent(t);
  assert.equal(initial.frame.mode, 'assist');
  const nextServer = new WebSocketServer({ host: '127.0.0.1', port: 0 });
  t.after(async () => {
    for (const socket of nextServer.clients) socket.terminate();
    await new Promise<void>((resolve) => nextServer.close(() => resolve()));
  });
  await once(nextServer, 'listening');
  const address = nextServer.address();
  assert.ok(address && typeof address === 'object');
  const serverUrl = 'ws://127.0.0.1:' + address.port + '/ws';
  const localApi = 'http://127.0.0.1:' + initial.agent.getStatus().localApiPort + '/api/agent/';
  const ownerToken = 'nxa_' + crypto.randomBytes(32).toString('hex');
  const account = { userId: crypto.randomUUID(), username: crypto.randomUUID(), displayName: 'Test account' };
  await fs.writeFile(path.join(directory, 'config.json'), JSON.stringify({ serverUrl, ownerToken, account }));
  const reconfigure = (body: object, origin?: string) => fetch(localApi + 'reconfigure', {
    method: 'POST',
    headers: { 'content-type': 'application/json', ...(origin ? { origin } : {}) },
    body: JSON.stringify(body),
  });
  assert.equal((await reconfigure({ mode: 'owned', ownerToken: null })).status, 400);
  assert.equal((await reconfigure({ serverUrl: 'https://example.invalid/ws' })).status, 400);
  assert.equal((await reconfigure({ mode: 'owned', ownerToken, serverUrl }, 'https://example.invalid')).status, 403);
  const registerNext = () => new Promise<{ socket: WebSocket; frame: Frame<'agent.register'> }>((resolve, reject) => {
    nextServer.once('connection', (socket) => {
      void receive(socket, 'agent.register').then((frame) => resolve({ socket, frame }), reject);
    });
  });

  const initialClosed = once(initial.socket, 'close');
  const ownedRegistration = registerNext();
  assert.equal((await reconfigure({ mode: 'owned', serverUrl, ownerToken })).status, 200);
  const owned = await ownedRegistration;
  await initialClosed;
  assert.equal(owned.frame.deviceId, initial.frame.deviceId);
  assert.equal(owned.frame.ownerToken, ownerToken);
  assert.equal(owned.frame.mode, 'owned');
  assert.equal(owned.frame.allowAssistCode, true);
  const invite = { deviceId: owned.frame.deviceId, assistCode: '123-456-789', pin: '654321', expiresAt: Date.now() + 60_000 };
  const registered = receive(owned.socket, 'agent.heartbeat');
  send(owned.socket, { type: 'agent.registered', deviceId: invite.deviceId, serverTime: Date.now(), assistInvite: invite });
  await registered;
  assert.equal(initial.agent.getStatus().assistCode, invite.assistCode);

  const refresh = receive(owned.socket, 'assist.refresh');
  const refreshing = fetch(localApi + 'assist/refresh', { method: 'POST' });
  const request = await refresh;
  const newInvite = { ...invite, assistCode: '987-654-321' };
  send(owned.socket, { type: 'assist.invite', requestId: request.requestId, invite: newInvite });
  const refreshed = await (await refreshing).json() as { assistCode: string };
  assert.equal(refreshed.assistCode, newInvite.assistCode);
  assert.deepEqual(JSON.parse(await fs.readFile(path.join(directory, 'config.json'), 'utf8')).account, account);

  const ownedClosed = once(owned.socket, 'close');
  owned.socket.close(4001, 'unauthorized');
  await ownedClosed;
  for (let retry = 0; initial.agent.getStatus().online && retry < 50; retry++) await delay(20);
  assert.equal(initial.agent.getStatus().lastCloseCode, 4001);
  assert.equal(initial.agent.getStatus().lastError, 'unauthorized');

  const guestRegistration = registerNext();
  assert.equal((await reconfigure({ mode: 'assist', ownerToken: null })).status, 200);
  const guest = await guestRegistration;
  assert.equal(guest.frame.mode, 'assist');
  assert.equal(guest.frame.ownerToken, undefined);
  assert.equal(initial.agent.getStatus().online, false);
  assert.equal(initial.agent.getStatus().lastCloseCode, 4001);
  const guestRegistered = receive(guest.socket, 'agent.heartbeat');
  send(guest.socket, { type: 'agent.registered', deviceId: guest.frame.deviceId, serverTime: Date.now() });
  await guestRegistered;
  assert.equal(initial.agent.getStatus().online, true);
  assert.equal(initial.agent.getStatus().lastCloseCode, null);
  assert.equal(initial.agent.getStatus().lastError, null);
  assert.deepEqual(JSON.parse(await fs.readFile(path.join(directory, 'config.json'), 'utf8')), {
    mode: 'assist', ownerToken: null, serverUrl,
  });

  const httpOnlyUrl = 'ws://127.0.0.1:' + initial.agent.getStatus().localApiPort + '/ws';
  assert.equal((await reconfigure({ serverUrl: httpOnlyUrl })).status, 200);
  for (let retry = 0; initial.agent.getStatus().lastCloseCode === null && retry < 50; retry++) await delay(20);
  const failed = await (await fetch(localApi + 'status')).json() as ReturnType<NexDeskAgent['getStatus']>;
  assert.equal(failed.online, false);
  assert.equal(failed.lastCloseCode, 1006);
  assert.match(failed.lastError ?? '', /Unexpected server response: 404/);
});

test('owned sessions start, replace and close only their own video', { timeout: 8000 }, async t => {
  const stopped: string[] = [];
  class VideoBridge extends MockBridge {
    startVideo({streamId}: {streamId: string}) {
      let finish!: () => void;
      return {
        ready: Promise.resolve({ok: true, streamId, codec: 'h264' as const, encoder: 'mock', width: 640, height: 480, fps: 30}),
        closed: new Promise<void>(resolve => { finish = resolve; }),
        keyframe: () => !stopped.includes(streamId),
        stop() { stopped.push(streamId); finish(); },
      };
    }
  }
  const {socket} = await startTestAgent(t, {mode: 'owned', ownerToken: 'local-test', bridge: new VideoBridge()});
  for (const id of ['A', 'B']) {
    send(socket, {type: 'session.direct_grant', sessionId: id, controllerId: id, controllerLabel: id,
      directToken: crypto.randomUUID(), expiresAt: Date.now() + 10000, grantedScopes: ['view_screen']});
  }
  async function run(sessionId: string, streamId: string, method: 'video.start' | 'video.keyframe' | 'video.stop') {
    const reply = receive(socket, 'rpc.response');
    send(socket, {type: 'rpc.request', requestId: crypto.randomUUID(), sessionId, actor: sessionId, method, params: { streamId }});
    const result = await reply;
    assert.equal(result.ok, true, JSON.stringify(result.error));
    assert.equal((result.result as {ok: boolean}).ok, true);
  }
  await run('A', 'a1', 'video.start');
  await run('B', 'b1', 'video.start');
  assert.deepEqual(stopped, []);
  await run('A', 'a2', 'video.start');
  await run('A', 'a1', 'video.stop');
  assert.deepEqual(stopped, ['a1']);
  send(socket, { type: 'session.closed', sessionId: 'A', reason: 'test' });
  await run('B', 'b1', 'video.keyframe');
  assert.deepEqual(stopped, ['a1', 'a2']);
  await run('B', 'b1', 'video.stop');
  assert.deepEqual(stopped, ['a1', 'a2', 'b1']);
});

test('verified publish does not overwrite an existing file, including zero byte payloads', async t => {
  const directory = await fs.mkdtemp(path.join(os.tmpdir(), 'nexdesk-publish-'));
  t.after(() => fs.rm(directory, {recursive: true, force: true}));
  const executor = makeExecutor();
  const params = {
    path: path.join(directory, '.nexdesk-' + crypto.randomUUID() + '.part'),
    publishName: 'target.bin', offset: 0, totalSize: 0, dataBase64: '', final: true,
    expectedSha256: sha256(Buffer.alloc(0)),
  };
  const result = await executor.execute('fs.upload_chunk', params, makeContext());
  assert.equal(result.path, path.join(directory, 'target.bin'));
  assert.equal((await fs.stat(result.path)).size, 0);
  await assert.rejects(fs.stat(params.path), {code: 'ENOENT'});
  await fs.writeFile(result.path, 'keep');
  await assert.rejects(executor.execute('fs.upload_chunk', params, makeContext()), {code: 'file_exists'});
  assert.equal(await fs.readFile(result.path, 'utf8'), 'keep');
  await assert.rejects(executor.execute('fs.upload_chunk', {...params, publishName: '../other'}, makeContext()),
    {code: 'invalid_params'});
});

test('stream preparation respects virtual monitor frequency and excludes unsupported HDR', async () => {
  const display = {index: 0, name: 'main', primary: true, x: 0, y: 0, width: 1920, height: 1080, refreshRate: 60};
  const virtual = {...display, index: 1, primary: false, isVirtual: true, refreshRate: 120};
  const result = await prepareStream({fps: 144, useVirtualDisplay: true, hdr: true}, TEST_ENDPOINTS, [display, virtual],
    {capabilities: {...TEST_CAPABILITIES, supportsHdr: false}});
  assert.equal(result.artemisProfile?.fps, 120);
  assert.equal(result.artemisProfile?.hdr, false);
  assert.ok(!result.moonlightArgs.includes('--hdr'));
  assert.match(result.reason ?? '', /120 fps/);
});

test('assist status excludes stale codes and renews only after server confirmation, never after lockout', {timeout: 9000}, async t => {
  const {agent, socket, frame} = await startTestAgent(t, {directPort:-1});
  assert.equal(agent.getStatus().assistState, 'offline');
  assert.equal(agent.getStatus().pin, undefined);
  const deviceId = frame.deviceId;
  const active = receive(socket, 'agent.heartbeat');
  const renewal = receive(socket, 'assist.refresh');
  send(socket, {type:'agent.registered', deviceId, serverTime:Date.now(),
    assistInvite:{deviceId,assistCode:'321-654-987',pin:'102030',expiresAt: Date.now()+500}});
  await active;
  assert.equal(agent.getStatus().assistState,'ready');
  const request = await renewal;
  assert.equal(agent.getStatus().assistState,'waiting');
  assert.equal(agent.getStatus().assistCode,undefined);
  let more = 0;
  socket.on('message',raw => {if(JSON.parse(raw.toString()).type === 'assist.refresh') more++;});
  send(socket,{type:'assist.invite',requestId:request.requestId,
    invite:{deviceId,assistCode:'222-444-666',pin:'898980',expiresAt:Date.now()+500}});
  for (let i=0; i<30 && agent.getStatus().assistState !== 'ready'; i++) await delay(10);
  assert.equal(agent.getStatus().assistCode,'222-444-666');
  send(socket,{type:'error',code:'ASSIST_CODE_LOCKED',message:'locked'});
  await delay(750);
  assert.equal(agent.getStatus().assistState,'locked');
  assert.equal(agent.getStatus().pin,undefined);
  assert.equal(more,0);
  const next = receive(socket,'assist.refresh');
  const manual = fetch('http://127.0.0.1:'+agent.getStatus().localApiPort+'/api/agent/assist/refresh',{method:'POST'});
  send(socket,{type:'assist.invite',requestId:(await next).requestId,
    invite:{deviceId,assistCode:'555-777-888',pin:'161616',expiresAt:Date.now()+5000}});
  assert.equal((await manual).status,200);
  assert.equal(agent.getStatus().assistState,'ready');
  assert.equal(agent.getStatus().assistCode,'555-777-888');
});
