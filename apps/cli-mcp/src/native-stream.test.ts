import assert from 'node:assert/strict';
import type { ChildProcess } from 'node:child_process';
import crypto from 'node:crypto';
import { EventEmitter, once } from 'node:events';
import fs from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import test, { type TestContext } from 'node:test';
import WebSocket, { WebSocketServer } from 'ws';

import type { NetworkEndpoint, PermissionScope } from '@nexdesk/protocol';

import { createLocalGateway } from './gateway.js';
import {
  collectLocalIpv4Interfaces,
  extractDirectEndpointHost,
  resolveNativeViewerExecutable,
  sameIpv4Subnet,
  selectNativeStreamTarget,
  type LocalIpv4Interface,
} from './native-stream.js';

const ALL_SCOPES: PermissionScope[] = ['view_screen', 'input_control', 'file_transfer', 'shell_exec', 'ai_automation'];
const KEY_HEX = 'ab'.repeat(32);
const DEVICE_FIXTURE = {
  deviceId: 'dev-native',
  name: 'Unit Test PC',
  hostname: 'unit-test-pc',
  platform: 'win32' as const,
  arch: 'x64',
  osVersion: '10.0.26100',
  mode: 'owned' as const,
  online: true,
  lastSeenAt: Date.now(),
  endpoints: [] as NetworkEndpoint[],
  stream: {
    apolloInstalled: false,
    apolloRunning: false,
    apolloPort: 47989,
    virtualDisplayAvailable: false,
    codecs: ['hevc', 'h264'],
    maxFps: 144,
    supports444: false,
    supportsHdr: false,
  },
  grantedScopes: ALL_SCOPES as PermissionScope[],
};

function baseTicket(overrides: Record<string, unknown> = {}): Record<string, unknown> {
  return {
    ok: true,
    streamId: 'stream-1',
    udpPort: 47890,
    udpSessionId: 0x12345678,
    sessionKeyHex: KEY_HEX,
    encryption: 'gcm',
    codec: 'hevc',
    audio: 'pcm16',
    allowInput: true,
    endpoints: [
      { kind: 'ipv4_lan', host: '192.168.1.99', port: 47890, priority: 80, interfaceName: 'vEthernet (WSL (Hyper-V firewall))' },
      { kind: 'easytier', host: '10.126.126.2', port: 47890, priority: 70, interfaceName: 'NexDeskMesh' },
      { kind: 'ipv4_lan', host: '192.168.1.32', port: 47890, priority: 80, interfaceName: '以太网' },
    ] as NetworkEndpoint[],
    ...overrides,
  };
}

test('selectNativeStreamTarget prefers verified directEndpoint then same-subnet LAN, mesh, public IPv6', () => {
  const localIpv4: LocalIpv4Interface[] = [{ address: '192.168.1.20', netmask: '255.255.255.0', interfaceName: 'Wi-Fi' }];

  // 1. Already-connected direct endpoint (LAN, IPv6 and hostname forms).
  assert.deepEqual(
    selectNativeStreamTarget({
      directEndpoint: 'ws://192.168.1.32:18791/direct',
      endpoints: [{ kind: 'ipv6', host: '2408:8207:aaaa:bbbb::1', port: 18791, priority: 100 }],
      localIpv4,
    }),
    { host: '192.168.1.32', kind: 'direct', sameSubnet: true },
  );
  assert.equal(extractDirectEndpointHost('ws://[2408:8207:aaaa:bbbb::1]:18791/direct'), '2408:8207:aaaa:bbbb::1');
  assert.deepEqual(
    selectNativeStreamTarget({ directEndpoint: 'ws://[2408:8207:aaaa:bbbb::1]:18791/direct', localIpv4 }),
    { host: '2408:8207:aaaa:bbbb::1', kind: 'direct' },
  );
  assert.equal(extractDirectEndpointHost('ws://my-host.local:18791/direct'), 'my-host.local');
  assert.equal(extractDirectEndpointHost(''), undefined);

  // Bare IPv6 literals are validated with net.isIP before URL parsing; fe80::/10 is fully filtered.
  assert.equal(extractDirectEndpointHost('2408:8207:aaaa:bbbb::1'), '2408:8207:aaaa:bbbb::1');
  assert.equal(extractDirectEndpointHost('[2408:8207:aaaa:bbbb::1]'), '2408:8207:aaaa:bbbb::1');
  for (const linkLocal of [
    'fe80::1', 'fe80::abcd', 'fe8f::1', 'fe90::1', 'fea0::1', 'feb0:1234::1', 'febf::1',
    '[fe80::1]', 'ws://[fe80::1]:18791/direct', 'ws://[febf::abcd]:18791/direct', 'FE80::1',
  ]) {
    assert.equal(extractDirectEndpointHost(linkLocal), undefined, linkLocal);
    assert.equal(selectNativeStreamTarget({ directEndpoint: linkLocal, localIpv4: [] }), undefined, linkLocal);
  }

  // 2. Same-subnet ipv4_lan beats public IPv6, mesh and virtual adapters.
  const endpoints: NetworkEndpoint[] = [
    { kind: 'ipv6', host: '2408:8207:aaaa:bbbb::1', port: 18791, priority: 100 },
    { kind: 'ipv4_lan', host: '192.168.1.99', port: 18791, priority: 80, interfaceName: 'vEthernet (Default Switch)' },
    { kind: 'easytier', host: '10.126.126.2', port: 18791, priority: 70 },
    { kind: 'ipv4_lan', host: '10.0.0.8', port: 18791, priority: 80, interfaceName: '以太网 2' },
    { kind: 'ipv4_lan', host: '192.168.1.32', port: 18791, priority: 80, interfaceName: '以太网' },
    { kind: 'ipv6', host: 'fe90::1', port: 18791, priority: 100 },
    { kind: 'ipv6', host: 'febf::1', port: 18791, priority: 100 },
  ];
  assert.deepEqual(selectNativeStreamTarget({ endpoints, localIpv4 }), {
    host: '192.168.1.32',
    kind: 'ipv4_lan',
    interfaceName: '以太网',
    sameSubnet: true,
    priority: 80,
  });

  // Without a same-subnet LAN address, EasyTier wins over Tailscale and public IPv6.
  const withoutSameSubnet = endpoints.filter((item) => item.host !== '192.168.1.32' && item.host !== '192.168.1.99');
  assert.equal(
    selectNativeStreamTarget({ endpoints: withoutSameSubnet, localIpv4 })?.kind,
    'easytier',
  );
  assert.equal(
    selectNativeStreamTarget({
      endpoints: [
        { kind: 'ipv6', host: '2408:8207:aaaa:bbbb::1', port: 18791, priority: 100 },
        { kind: 'tailscale', host: '100.101.102.103', port: 18791, priority: 65 },
      ],
      localIpv4,
    })?.kind,
    'tailscale',
  );
  // Public IPv6 is the last direct fallback; ULA IPv6 is ignored.
  assert.deepEqual(
    selectNativeStreamTarget({
      endpoints: [
        { kind: 'ipv6', host: 'fd7a:115c:a1e0::5', port: 18791, priority: 100 },
        { kind: 'ipv6', host: '2408:8207:aaaa:bbbb::1', port: 18791, priority: 100 },
      ],
      localIpv4,
    }),
    { host: '2408:8207:aaaa:bbbb::1', kind: 'ipv6', priority: 100 },
  );
});

test('selectNativeStreamTarget filters Hyper-V/WSL/Teredo/virtual adapters and relay-only sessions', () => {
  const junk: NetworkEndpoint[] = [
    { kind: 'relay', host: 'relay.example.com', port: 443, priority: 10 },
    { kind: 'ipv4_lan', host: '172.25.0.1', port: 18791, priority: 80, interfaceName: 'vEthernet (WSL (Hyper-V firewall))' },
    { kind: 'ipv4_lan', host: '172.26.0.1', port: 18791, priority: 80, interfaceName: 'Hyper-V Virtual Ethernet Adapter' },
    { kind: 'ipv4_lan', host: '192.168.56.1', port: 18791, priority: 80, interfaceName: 'VirtualBox Host-Only Network' },
    { kind: 'ipv4_lan', host: '192.168.137.1', port: 18791, priority: 80, interfaceName: 'VMware Network Adapter VMnet8' },
    { kind: 'ipv6', host: '2001:0:4136:e378:8000:63bf:3fff:fdd2', port: 18791, priority: 100, interfaceName: 'Teredo Tunneling Pseudo-Interface' },
    { kind: 'ipv4_lan', host: '169.254.1.1', port: 18791, priority: 50 },
    { kind: 'ipv4_lan', host: '127.0.0.1', port: 18791, priority: 50 },
    { kind: 'ipv6', host: 'fe80::1', port: 18791, priority: 100 },
    { kind: 'ipv4_lan', host: '10.0.0.5', port: 18791, priority: 80, interfaceName: '蓝牙网络连接' },
  ];
  assert.equal(selectNativeStreamTarget({ endpoints: junk, localIpv4: [] }), undefined);
  assert.equal(selectNativeStreamTarget({ endpoints: [], localIpv4: [] }), undefined);

  assert.equal(sameIpv4Subnet('192.168.1.32', '192.168.1.20', '255.255.255.0'), true);
  assert.equal(sameIpv4Subnet('192.168.2.32', '192.168.1.20', '255.255.255.0'), false);
  assert.equal(sameIpv4Subnet('10.1.2.3', '10.1.9.9', '255.255.0.0'), true);
  assert.equal(sameIpv4Subnet('10.1.2.3', '10.1.9.9', '255.0.255.0'), false);
  assert.equal(sameIpv4Subnet('not-an-ip', '10.1.9.9', '255.255.255.0'), false);
  assert.ok(collectLocalIpv4Interfaces({}).length === 0);
  const fakeInterfaces = {
    Ethernet: [{ address: '192.168.1.20', netmask: '255.255.255.0', family: 'IPv4', internal: false }],
    Loopback: [{ address: '127.0.0.1', netmask: '255.0.0.0', family: 'IPv4', internal: true }],
  } as unknown as NodeJS.Dict<os.NetworkInterfaceInfo[]>;
  assert.deepEqual(collectLocalIpv4Interfaces(fakeInterfaces), [
    { address: '192.168.1.20', netmask: '255.255.255.0', interfaceName: 'Ethernet' },
  ]);
});

test('resolveNativeViewerExecutable follows env -> WinBridge sibling -> repo Release -> repo Debug', async () => {
  const root = await fs.mkdtemp(path.join(os.tmpdir(), 'nexdesk-viewer-resolve-'));
  try {
    const envDir = path.join(root, 'env');
    const bridgeDir = path.join(root, 'bridge');
    const repoRoot = path.join(root, 'repo');
    const releaseDir = path.join(repoRoot, 'native', 'NexDesk.Stream.Viewer', 'bin', 'Release', 'net6.0-windows');
    const debugDir = path.join(repoRoot, 'native', 'NexDesk.Stream.Viewer', 'bin', 'Debug', 'net6.0-windows');
    for (const directory of [envDir, bridgeDir, releaseDir, debugDir]) {
      await fs.mkdir(directory, { recursive: true });
    }
    const envExe = path.join(envDir, 'NexDesk.Stream.Viewer.exe');
    const siblingExe = path.join(bridgeDir, 'NexDesk.Stream.Viewer.exe');
    const bridgeExe = path.join(bridgeDir, 'NexDesk.WinBridge.exe');
    const releaseExe = path.join(releaseDir, 'NexDesk.Stream.Viewer.exe');
    const debugExe = path.join(debugDir, 'NexDesk.Stream.Viewer.exe');
    for (const file of [envExe, siblingExe, bridgeExe, releaseExe, debugExe]) {
      await fs.writeFile(file, '');
    }

    assert.equal(
      resolveNativeViewerExecutable({ env: { NEXDESK_STREAM_VIEWER_PATH: envExe }, repoRoot, bridgeExecutablePath: bridgeExe }),
      envExe,
    );
    assert.equal(
      resolveNativeViewerExecutable({ env: {}, repoRoot, bridgeExecutablePath: bridgeExe }),
      siblingExe,
    );
    assert.equal(
      resolveNativeViewerExecutable({
        env: { NEXDESK_STREAM_VIEWER_PATH: path.join(root, 'missing.exe') },
        repoRoot,
        bridgeExecutablePath: bridgeExe,
      }),
      siblingExe,
    );
    await fs.rm(siblingExe);
    assert.equal(
      resolveNativeViewerExecutable({ env: {}, repoRoot, bridgeExecutablePath: bridgeExe }),
      releaseExe,
    );
    await fs.rm(releaseExe);
    assert.equal(
      resolveNativeViewerExecutable({ env: {}, repoRoot, bridgeExecutablePath: bridgeExe }),
      debugExe,
    );
    await fs.rm(debugExe);
    assert.equal(
      resolveNativeViewerExecutable({ env: {}, repoRoot, bridgeExecutablePath: bridgeExe }),
      undefined,
    );
  } finally {
    await fs.rm(root, { recursive: true, force: true });
  }
});

class FakeViewer extends EventEmitter {
  pid = 5150;
  exitCode: number | null = null;
  signalCode: NodeJS.Signals | null = null;
  killed = false;

  kill(): boolean {
    this.killed = true;
    queueMicrotask(() => this.exit(0, 'SIGTERM'));
    return true;
  }

  exit(code: number | null = 0, signal: NodeJS.Signals | null = null): void {
    if (this.exitCode !== null || this.signalCode !== null) return;
    this.exitCode = code;
    this.signalCode = signal;
    this.emit('exit', code, signal);
    this.emit('close', code, signal);
  }
}

interface ViewerCall {
  executable: string;
  args: string[];
  env: NodeJS.ProcessEnv;
  child: FakeViewer;
}

interface RpcRequestRecord {
  method: string;
  params: Record<string, unknown>;
  sessionId: string;
  actor: string;
}

async function gatewayFixture(t: TestContext, options: {
  viewerAvailable?: boolean;
  ticket?: () => Record<string, unknown> | Promise<Record<string, unknown>>;
} = {}) {
  process.env.NEXDESK_CONFIG_DIR = path.join(os.tmpdir(), 'native-stream-gateway-' + crypto.randomUUID());
  delete process.env.NEXDESK_SERVER;
  delete process.env.NEXDESK_OWNER_TOKEN;
  delete process.env.NEXDESK_STREAM_VIEWER_PATH;

  const relay = new WebSocketServer({ host: '127.0.0.1', port: 0 });
  await once(relay, 'listening');
  const address = relay.address();
  assert.ok(address && typeof address !== 'string');
  const rpcRequests: RpcRequestRecord[] = [];
  const viewerCalls: ViewerCall[] = [];
  let viewerAvailable = options.viewerAvailable !== false;
  const ticketFactory = options.ticket ?? (() => baseTicket());

  relay.on('connection', (socket) => {
    socket.on('message', (raw: Buffer) => {
      const frame = JSON.parse(raw.toString()) as Record<string, any>;
      const reply = (payload: unknown): void => {
        if (socket.readyState === WebSocket.OPEN) socket.send(JSON.stringify(payload));
      };
      if (frame.type === 'controller.hello') {
        reply({ type: 'controller.authed', controllerId: frame.controllerId, hasOwnerAccess: true, serverTime: Date.now() });
        return;
      }
      if (frame.type === 'session.connect_owned') {
        reply({
          type: 'session.ready',
          requestId: frame.requestId,
          sessionId: 'sess-native',
          device: DEVICE_FIXTURE,
          grantedScopes: frame.requestedScopes ?? [...ALL_SCOPES],
        });
        return;
      }
      if (frame.type === 'session.close') {
        reply({ type: 'session.closed', sessionId: frame.sessionId, reason: frame.reason ?? 'closed' });
        return;
      }
      if (frame.type !== 'rpc.request') return;
      rpcRequests.push({
        method: String(frame.method),
        params: (frame.params ?? {}) as Record<string, unknown>,
        sessionId: String(frame.sessionId),
        actor: String(frame.actor),
      });
      const ok = (result: unknown) => reply({
        type: 'rpc.response', requestId: frame.requestId, sessionId: frame.sessionId, ok: true, result, durationMs: 1,
      });
      if (frame.method === 'nativeStream.start') {
        Promise.resolve(ticketFactory()).then(ok, (error: unknown) => {
          reply({
            type: 'rpc.response', requestId: frame.requestId, sessionId: frame.sessionId, ok: false,
            error: { code: 'INTERNAL', message: String(error) }, durationMs: 1,
          });
        });
      } else if (frame.method === 'nativeStream.stop') {
        ok({ ok: true });
      } else {
        reply({
          type: 'rpc.response', requestId: frame.requestId, sessionId: frame.sessionId, ok: false,
          error: { code: 'UNKNOWN_METHOD', message: 'mock does not implement ' + String(frame.method) }, durationMs: 1,
        });
      }
    });
  });

  const gateway = await createLocalGateway({
    port: 0,
    host: '127.0.0.1',
    autoConnect: false,
    config: { serverUrl: 'ws://127.0.0.1:' + address.port + '/ws', controllerId: 'native-test' },
    logger: () => undefined,
    nativeStream: {
      resolveViewerExecutable: () => (viewerAvailable ? 'C:\\fake\\NexDesk.Stream.Viewer.exe' : undefined),
      spawnViewer: (executable, args, spawnOptions) => {
        const child = new FakeViewer();
        viewerCalls.push({ executable, args: [...args], env: { ...spawnOptions.env }, child });
        queueMicrotask(() => child.emit('spawn'));
        return child as unknown as ChildProcess;
      },
      localIpv4: () => [{ address: '192.168.1.20', netmask: '255.255.255.0', interfaceName: 'Wi-Fi' }],
    },
  });
  t.after(async () => {
    await gateway.close();
    for (const socket of relay.clients) socket.terminate();
    relay.close();
  });
  await gateway.client.connect();

  async function connect(scopes?: PermissionScope[]): Promise<string> {
    const response = await fetch(gateway.url + '/api/connect/owned', {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify({ deviceId: DEVICE_FIXTURE.deviceId, ...(scopes ? { scopes } : {}) }),
    });
    assert.equal(response.status, 200);
    const data = await response.json() as { sessionId: string };
    return data.sessionId;
  }

  async function getStatus(): Promise<{
    available: boolean;
    viewerPath?: string;
    activeSessions: Array<Record<string, unknown>>;
  }> {
    const response = await fetch(gateway.url + '/api/native-stream/status');
    assert.equal(response.status, 200);
    return response.json() as Promise<{ available: boolean; viewerPath?: string; activeSessions: Array<Record<string, unknown>> }>;
  }

  async function launch(body: Record<string, unknown>): Promise<{ status: number; text: string; json: Record<string, any> }> {
    const response = await fetch(gateway.url + '/api/native-stream/launch', {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify(body),
    });
    const text = await response.text();
    let json: Record<string, any> = {};
    try { json = JSON.parse(text) as Record<string, any>; } catch { /* keep raw text */ }
    return { status: response.status, text, json };
  }

  return {
    gateway,
    relay,
    rpcRequests,
    viewerCalls,
    setViewerAvailable: (value: boolean) => { viewerAvailable = value; },
    connect,
    getStatus,
    launch,
    async stop(sessionId: string): Promise<{ status: number; json: Record<string, unknown> }> {
      const response = await fetch(gateway.url + '/api/native-stream/stop', {
        method: 'POST',
        headers: { 'content-type': 'application/json' },
        body: JSON.stringify({ sessionId }),
      });
      return { status: response.status, json: await response.json() as Record<string, unknown> };
    },
  };
}

async function waitUntil(condition: () => boolean, message = 'condition', timeoutMs = 3_000): Promise<void> {
  const deadline = Date.now() + timeoutMs;
  while (!condition()) {
    if (Date.now() > deadline) assert.fail(`timed out waiting for ${message}`);
    await delay(10);
  }
}

test('gateway /api/native-stream/launch orchestrates ticket, fastest target, env-only key and auto-stop on viewer exit', { timeout: 15_000 }, async (t) => {
  const fx = await gatewayFixture(t);
  const sessionId = await fx.connect(['view_screen', 'input_control']);

  const initial = await fx.getStatus();
  assert.deepEqual(initial, {
    available: true,
    viewerPath: 'C:\\fake\\NexDesk.Stream.Viewer.exe',
    activeSessions: [],
  });

  const launched = await fx.launch({
    sessionId,
    displayIndex: 1,
    fps: 120,
    bitrateKbps: 20_000,
    codec: 'hevc',
    audio: 'pcm16',
    fullscreen: true,
  });
  assert.equal(launched.status, 200, launched.text);
  // Exact response contract: the one-time key must never be returned to the frontend.
  assert.deepEqual(Object.keys(launched.json).sort(), [
    'allowInput', 'audio', 'codec', 'encryption', 'host', 'ok', 'port', 'streamId',
  ]);
  assert.deepEqual(launched.json, {
    ok: true,
    streamId: 'stream-1',
    host: '192.168.1.32',
    port: 47890,
    codec: 'hevc',
    encryption: 'gcm',
    audio: 'pcm16',
    allowInput: true,
  });
  assert.ok(!launched.text.includes(KEY_HEX));
  assert.ok(!launched.text.includes('sessionKeyHex'));

  // The agent received the negotiated start params and never the key.
  const startRpc = fx.rpcRequests.find((request) => request.method === 'nativeStream.start');
  assert.ok(startRpc);
  assert.equal(startRpc!.sessionId, 'sess-native');
  assert.equal(startRpc!.actor, 'human:desktop');
  assert.deepEqual(startRpc!.params, {
    displayIndex: 1,
    fps: 120,
    bitrateKbps: 20_000,
    codec: 'hevc',
    audio: 'pcm16',
    encryption: 'gcm',
  });
  assert.ok(!JSON.stringify(fx.rpcRequests).includes(KEY_HEX));

  // Viewer launched with the verified same-subnet LAN IP, never with the key in argv.
  assert.equal(fx.viewerCalls.length, 1);
  const viewer = fx.viewerCalls[0]!;
  assert.equal(viewer.executable, 'C:\\fake\\NexDesk.Stream.Viewer.exe');
  const argv = viewer.args.join(' ');
  const valueOf = (flag: string): string | undefined => {
    const index = viewer.args.indexOf(flag);
    return index >= 0 ? viewer.args[index + 1] : undefined;
  };
  assert.equal(valueOf('--host'), '192.168.1.32');
  assert.equal(valueOf('--port'), '47890');
  assert.equal(valueOf('--session-id'), String(0x12345678));
  assert.equal(valueOf('--session-key-env'), 'NEXDESK_NATIVE_STREAM_KEY');
  assert.equal(valueOf('--encryption'), 'gcm');
  assert.equal(valueOf('--codec'), 'hevc');
  assert.equal(valueOf('--fps'), '120');
  assert.equal(valueOf('--bitrate-kbps'), '20000');
  assert.equal(valueOf('--audio'), 'on');
  assert.equal(valueOf('--allow-input'), 'true');
  assert.equal(valueOf('--title'), 'NexDesk 原生直连 · Unit Test PC');
  assert.ok(viewer.args.includes('--fullscreen'));
  assert.ok(!viewer.args.includes('--session-key'));
  assert.ok(!argv.includes(KEY_HEX));
  assert.ok(!/[0-9a-f]{64}/i.test(argv));
  assert.equal(viewer.env.NEXDESK_NATIVE_STREAM_KEY, KEY_HEX);

  // Status reports active session metadata only — never any key material.
  const active = await fx.getStatus();
  assert.equal(active.activeSessions.length, 1);
  assert.deepEqual(
    { ...active.activeSessions[0], startedAt: 0 },
    {
      sessionId: 'sess-native',
      streamId: 'stream-1',
      host: '192.168.1.32',
      port: 47890,
      codec: 'hevc',
      encryption: 'gcm',
      startedAt: 0,
    },
  );
  assert.ok(!JSON.stringify(active).includes(KEY_HEX));
  assert.ok(!JSON.stringify(active).toLowerCase().includes('sessionkey'));

  // Closing the viewer window automatically sends nativeStream.stop for the same streamId.
  viewer.child.exit(0, null);
  await waitUntil(
    () => fx.rpcRequests.some((request) => request.method === 'nativeStream.stop' && request.params.streamId === 'stream-1'),
    'automatic nativeStream.stop after viewer exit',
  );
  assert.equal((await fx.getStatus()).activeSessions.length, 0);

  // A second launch replaces the state, and the explicit stop endpoint closes the viewer + host.
  const second = await fx.launch({ sessionId, fps: 60, bitrateKbps: 12_000 });
  assert.equal(second.status, 200, second.text);
  assert.equal(fx.viewerCalls.length, 2);
  assert.ok(!fx.viewerCalls[1]!.args.includes('--fullscreen'));
  assert.equal(argOf(fx.viewerCalls[1]!.args, '--host'), '192.168.1.32');
  const stopBefore = fx.rpcRequests.filter((request) => request.method === 'nativeStream.stop').length;
  const stopped = await fx.stop(sessionId);
  assert.equal(stopped.status, 200);
  assert.deepEqual(stopped.json, { ok: true });
  assert.equal(fx.viewerCalls[1]!.child.killed, true);
  assert.ok(fx.rpcRequests.slice(stopBefore).some((request) => request.method === 'nativeStream.stop' && request.params.streamId === 'stream-1'));
  assert.equal((await fx.getStatus()).activeSessions.length, 0);
});

function argOf(args: string[], flag: string): string | undefined {
  const index = args.indexOf(flag);
  return index >= 0 ? args[index + 1] : undefined;
}

test('gateway native stream launch rejects missing scope, missing viewer, relay-only hosts and invalid params', { timeout: 15_000 }, async (t) => {
  // 1. Session without view_screen cannot launch.
  const fx = await gatewayFixture(t);
  const readOnlySession = await fx.connect(['input_control']);
  const denied = await fx.launch({ sessionId: readOnlySession });
  assert.equal(denied.status, 403);
  assert.match(String(denied.json.error), /view_screen/);
  assert.equal(fx.rpcRequests.length, 0);
  assert.equal(fx.viewerCalls.length, 0);

  // 2. Invalid params are rejected before any RPC or spawn.
  const sessionId = await fx.connect(['view_screen', 'input_control']);
  for (const bad of [
    { fps: 0 },
    { fps: 145 },
    { bitrateKbps: 100 },
    { displayIndex: 64 },
    { codec: 'av1' },
    { audio: 'mp3' },
    { fullscreen: 'yes' },
  ]) {
    const response = await fx.launch({ sessionId, ...bad });
    assert.equal(response.status, 400, JSON.stringify(bad));
  }
  assert.equal(fx.rpcRequests.length, 0);
  assert.equal(fx.viewerCalls.length, 0);

  // 3. Unknown session returns 404.
  const unknown = await fx.launch({ sessionId: 'missing-session' });
  assert.equal(unknown.status, 404);

  // 4. Missing viewer executable returns 503 and does not negotiate a ticket.
  fx.setViewerAvailable(false);
  const unavailable = await fx.getStatus();
  assert.equal(unavailable.available, false);
  assert.equal(unavailable.viewerPath, undefined);
  const noViewer = await fx.launch({ sessionId });
  assert.equal(noViewer.status, 503);
  assert.equal(noViewer.json.code, 'NATIVE_VIEWER_UNAVAILABLE');
  assert.equal(fx.rpcRequests.length, 0);
  fx.setViewerAvailable(true);

  // 5. Relay-only host: no direct endpoint => graceful nativeStream.stop cleanup + Chinese hint.
  const relayOnly = await gatewayFixture(t, {
    ticket: () => baseTicket({
      streamId: 'stream-relay',
      endpoints: [
        { kind: 'relay', host: 'relay.example.com', port: 443, priority: 10 },
        { kind: 'ipv4_lan', host: '172.25.0.1', port: 47890, priority: 80, interfaceName: 'vEthernet (WSL)' },
      ],
    }),
  });
  const relaySession = await relayOnly.connect(['view_screen']);
  const relayResult = await relayOnly.launch({ sessionId: relaySession });
  assert.equal(relayResult.status, 409);
  assert.equal(relayResult.json.code, 'NATIVE_DIRECT_UNAVAILABLE');
  assert.match(String(relayResult.json.error), /中继/);
  assert.match(String(relayResult.json.error), /原生直连/);
  assert.match(String(relayResult.json.error), /局域网/);
  assert.equal(relayOnly.viewerCalls.length, 0);
  assert.ok(relayOnly.rpcRequests.some(
    (request) => request.method === 'nativeStream.stop' && request.params.streamId === 'stream-relay',
  ));
  assert.equal((await relayOnly.getStatus()).activeSessions.length, 0);

  // 6. Invalid ticket shape from an older/buggy agent is rejected and cleaned up remotely.
  const badTicket = await gatewayFixture(t, {
    ticket: () => baseTicket({ sessionKeyHex: 'too-short', streamId: 'stream-bad' }),
  });
  const badSession = await badTicket.connect(['view_screen']);
  const invalidTicket = await badTicket.launch({ sessionId: badSession });
  assert.equal(invalidTicket.status, 502);
  assert.equal(invalidTicket.json.code, 'NATIVE_STREAM_TICKET_INVALID');
  assert.equal(badTicket.viewerCalls.length, 0);
  assert.ok(badTicket.rpcRequests.some(
    (request) => request.method === 'nativeStream.stop' && request.params.streamId === 'stream-bad',
  ));
  assert.ok(!invalidTicket.text.includes(KEY_HEX));
});

test('gateway passes --allow-input false for read-only tickets (never hijacks local input)', { timeout: 15_000 }, async (t) => {
  const fx = await gatewayFixture(t, { ticket: () => baseTicket({ allowInput: false }) });
  const sessionId = await fx.connect(['view_screen']);
  const launched = await fx.launch({ sessionId });
  assert.equal(launched.status, 200, launched.text);
  assert.equal(launched.json.allowInput, false);
  assert.equal(fx.viewerCalls.length, 1);
  assert.equal(argOf(fx.viewerCalls[0]!.args, '--allow-input'), 'false');
  await fx.stop(sessionId);
  assert.equal(fx.viewerCalls[0]!.child.killed, true);
});

test('gateway serializes concurrent launches: stale launch aborts before spawn and stops its exact streamId', { timeout: 15_000 }, async (t) => {
  let releaseFirst!: (value: Record<string, unknown>) => void;
  let startCount = 0;
  const tickets = [baseTicket({ streamId: 'stream-1' }), baseTicket({ streamId: 'stream-2' })];
  const fx = await gatewayFixture(t, {
    ticket: () => {
      const index = startCount++;
      if (index === 0) {
        return new Promise<Record<string, unknown>>((resolve) => { releaseFirst = resolve; });
      }
      return tickets[index]!;
    },
  });
  const sessionId = await fx.connect(['view_screen', 'input_control']);

  const firstPromise = fx.launch({ sessionId });
  await waitUntil(() => fx.rpcRequests.some((request) => request.method === 'nativeStream.start'), 'first nativeStream.start RPC');
  // Second launch arrives while the first is still negotiating its ticket: it supersedes launch #1.
  const secondPromise = fx.launch({ sessionId });
  await delay(30);
  assert.equal(fx.rpcRequests.filter((request) => request.method === 'nativeStream.start').length, 1);
  assert.equal(fx.viewerCalls.length, 0);

  releaseFirst(tickets[0]!);
  const [first, second] = await Promise.all([firstPromise, secondPromise]);
  assert.equal(first.status, 409, first.text);
  assert.equal(first.json.code, 'NATIVE_STREAM_SUPERSEDED');
  assert.equal(second.status, 200, second.text);
  assert.equal(second.json.streamId, 'stream-2');

  // Only the winning launch spawned a viewer; the stale ticket's host was released with its exact streamId.
  assert.equal(fx.viewerCalls.length, 1);
  assert.equal(argOf(fx.viewerCalls[0]!.args, '--allow-input'), 'true');
  const stopIds = fx.rpcRequests
    .filter((request) => request.method === 'nativeStream.stop')
    .map((request) => request.params.streamId);
  assert.ok(stopIds.includes('stream-1'));
  assert.ok(!stopIds.includes('stream-2'));
  const status = await fx.getStatus();
  assert.equal(status.activeSessions.length, 1);
  assert.equal(status.activeSessions[0]!.streamId, 'stream-2');
});

test('gateway serializes concurrent launch + stop without killing a brand-new host or leaking viewers', { timeout: 15_000 }, async (t) => {
  let releaseTicket!: (value: Record<string, unknown>) => void;
  const fx = await gatewayFixture(t, {
    ticket: () => new Promise<Record<string, unknown>>((resolve) => { releaseTicket = resolve; }),
  });
  const sessionId = await fx.connect(['view_screen']);

  const launchPromise = fx.launch({ sessionId });
  await waitUntil(() => fx.rpcRequests.some((request) => request.method === 'nativeStream.start'), 'in-flight start RPC');
  // Stop arrives while the launch is mid-negotiation: it must queue, not run ownerless cleanup concurrently.
  const stopPromise = fx.stop(sessionId);
  await delay(30);
  assert.equal(fx.viewerCalls.length, 0);
  assert.equal(fx.rpcRequests.filter((request) => request.method === 'nativeStream.stop').length, 0);

  releaseTicket(baseTicket({ streamId: 'stream-stale' }));
  const [launched, stopped] = await Promise.all([launchPromise, stopPromise]);
  assert.equal(launched.status, 409, launched.text);
  assert.equal(launched.json.code, 'NATIVE_STREAM_SUPERSEDED');
  assert.equal(stopped.status, 200);
  assert.equal(fx.viewerCalls.length, 0);
  const stops = fx.rpcRequests.filter((request) => request.method === 'nativeStream.stop').map((request) => request.params);
  assert.deepEqual(stops[0], { streamId: 'stream-stale' });
  assert.deepEqual(stops[1], {});
  assert.equal((await fx.getStatus()).activeSessions.length, 0);
});

test('gateway replaces a running viewer, terminates the old process and stays consistent under a launch/stop race', { timeout: 15_000 }, async (t) => {
  let sequence = 0;
  const fx = await gatewayFixture(t, { ticket: () => baseTicket({ streamId: 'stream-' + (++sequence) }) });
  const sessionId = await fx.connect(['view_screen', 'input_control']);

  const first = await fx.launch({ sessionId });
  assert.equal(first.status, 200, first.text);
  const second = await fx.launch({ sessionId });
  assert.equal(second.status, 200, second.text);
  assert.equal(second.json.streamId, 'stream-2');
  assert.equal(fx.viewerCalls.length, 2);
  assert.equal(fx.viewerCalls[0]!.child.killed, true);
  assert.equal(fx.viewerCalls[1]!.child.killed, false);
  // The old viewer and its host (exact streamId) were torn down before the replacement launched.
  assert.ok(fx.rpcRequests.some((request) => request.method === 'nativeStream.stop' && request.params.streamId === 'stream-1'));
  const afterReplace = await fx.getStatus();
  assert.equal(afterReplace.activeSessions.length, 1);
  assert.equal(afterReplace.activeSessions[0]!.streamId, 'stream-2');

  // Simultaneous launch #3 and stop: whichever enqueues first, state must stay strictly consistent.
  const [third, racedStop] = await Promise.all([fx.launch({ sessionId }), fx.stop(sessionId)]);
  assert.equal(racedStop.status, 200);
  assert.equal(fx.viewerCalls[1]!.child.killed, true); // previous generation is always terminated
  if (third.status === 409) {
    // Stop enqueued while launch #3 was negotiating: the stale launch aborted before spawning and
    // released its exact streamId; no third viewer ever existed.
    assert.equal(third.json.code, 'NATIVE_STREAM_SUPERSEDED');
    assert.equal(fx.viewerCalls.length, 2);
    assert.ok(fx.viewerCalls.every((call) => call.child.killed));
    const startRpcCount = fx.rpcRequests.filter((request) => request.method === 'nativeStream.start').length;
    const stoppedThirdHost = fx.rpcRequests.some(
      (request) => request.method === 'nativeStream.stop' && request.params.streamId === 'stream-3',
    );
    // Either it was superseded before requesting a ticket (no host existed) or while negotiating
    // one (then the exact streamId must be released remotely).
    assert.equal(stoppedThirdHost, startRpcCount >= 3);
    assert.equal((await fx.getStatus()).activeSessions.length, 0);
  } else {
    assert.equal(third.status, 200, third.text);
    assert.equal(fx.viewerCalls.length, 3);
    const finalStatus = await fx.getStatus();
    if (finalStatus.activeSessions.length === 1) {
      // Stop enqueued before launch #3 started: the new viewer is alive and it is the only active stream.
      assert.equal(finalStatus.activeSessions[0]!.streamId, 'stream-3');
      assert.equal(fx.viewerCalls[2]!.child.killed, false);
      assert.equal(fx.viewerCalls.filter((call) => !call.child.killed).length, 1);
    } else {
      // Launch #3 finished before the stop ran: the queued stop terminated it and released stream-3 remotely.
      assert.equal(finalStatus.activeSessions.length, 0);
      assert.equal(fx.viewerCalls[2]!.child.killed, true);
      assert.ok(fx.rpcRequests.some((request) => request.method === 'nativeStream.stop' && request.params.streamId === 'stream-3'));
      assert.ok(fx.viewerCalls.every((call) => call.child.killed));
    }
  }
});

test('gateway close() and sessionClosed tear down every managed viewer and release remote hosts', { timeout: 15_000 }, async (t) => {
  // 1. Explicit gateway.close() kills viewers and sends nativeStream.stop before dropping the client.
  const fx = await gatewayFixture(t);
  const sessionId = await fx.connect(['view_screen']);
  const launched = await fx.launch({ sessionId });
  assert.equal(launched.status, 200, launched.text);
  assert.equal(fx.viewerCalls.length, 1);
  await fx.gateway.close();
  assert.equal(fx.viewerCalls[0]!.child.killed, true);
  assert.ok(fx.rpcRequests.some(
    (request) => request.method === 'nativeStream.stop' && request.params.streamId === 'stream-1',
  ));

  // 2. When the remote session closes, the local viewer is terminated (and nothing leaks).
  const second = await gatewayFixture(t);
  const secondSession = await second.connect(['view_screen']);
  const secondLaunch = await second.launch({ sessionId: secondSession });
  assert.equal(secondLaunch.status, 200, secondLaunch.text);
  assert.equal(second.viewerCalls.length, 1);
  await second.gateway.client.disconnect(secondSession, 'test closed');
  await waitUntil(() => second.viewerCalls[0]!.child.killed, 'viewer killed after session close');
  assert.equal((await second.getStatus()).activeSessions.length, 0);
});
