import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import fs from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';

import {
  ALL_PERMISSION_SCOPES,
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
} from '@nexdesk/protocol';

import { probeNetworkEndpoints, type NetworkInterfaceMap } from './network.js';
import { RpcError, RpcExecutor, type RpcCallContext, type RpcExecutorOptions } from './rpc.js';
import { prepareStream } from './stream.js';
import type {
  AssistDialogRequest,
  AssistDialogResult,
  DesktopBridge,
  StatusBarHandle,
} from './winbridge.js';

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
