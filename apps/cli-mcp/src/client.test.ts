import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import fs from 'node:fs';
import { createServer } from 'node:http';
import os from 'node:os';
import path from 'node:path';
import { once } from 'node:events';
import test from 'node:test';
import type { AddressInfo } from 'node:net';
import WebSocket, { WebSocketServer } from 'ws';
import { Client } from '@modelcontextprotocol/sdk/client/index.js';
import { StdioClientTransport } from '@modelcontextprotocol/sdk/client/stdio.js';
import { CallToolResultSchema, type CallToolResult } from '@modelcontextprotocol/sdk/types.js';
import { fileURLToPath } from 'node:url';
import type { AuditEvent, DeviceInfo, SavedHostRecord, TrustGrantPayload } from '@nexdesk/protocol';
import {
  DEFAULT_OWNER_TOKEN,
  listSavedHosts, upsertSavedHost, removeSavedHost,
  DEFAULT_SERVER_URL,
  loadConfig,
  saveConfig,
} from './config.js';
import { routeBatch, routeCost } from './route-quality.js';
import { FILE_CHUNK_SIZE, NexDeskClient, parseQuickConnectInput } from './client.js';
import { createLocalGateway } from './gateway.js';
import { CliUsageError, parseCliArgs } from './cli.js';
import { getMeshStatus, parseEasyTierPeers, type MeshLocalStatus } from './mesh.js';

const ALL_SCOPES = [
  'view_screen',
  'input_control',
  'file_transfer',
  'shell_exec',
  'ai_automation',
] as const;

const DEVICE_FIXTURE: DeviceInfo = {
  deviceId: 'dev-1',
  name: 'Unit Test PC',
  hostname: 'unit-test-pc',
  platform: 'win32',
  arch: 'x64',
  osVersion: '10.0.26100',
  mode: 'owned',
  online: true,
  lastSeenAt: Date.now(),
  endpoints: [{ kind: 'ipv4_lan', host: '127.0.0.1', port: 18790, priority: 1 }],
  stream: {
    apolloInstalled: true,
    apolloRunning: false,
    apolloPort: 47989,
    virtualDisplayAvailable: true,
    codecs: ['hevc', 'h264'],
    maxFps: 144,
    supports444: true,
    supportsHdr: true,
  },
  grantedScopes: [...ALL_SCOPES],
};

const AUDIT_FIXTURE: AuditEvent = {
  id: 'audit-1',
  timestamp: Date.now(),
  deviceId: 'dev-1',
  sessionId: 'sess-1',
  actor: 'human:test',
  method: 'sys.info',
  summary: 'unit test audit event',
  riskLevel: 'safe',
  status: 'ok',
};

interface MockUpload {
  chunks: Buffer[];
  totalSize: number;
  expectedSha256?: string;
}

interface MockServer {
  port: number;
  messages: Array<Record<string, unknown>>;
  uploads: Map<string, MockUpload>;
  downloads: Map<string, Buffer>;
  close(): Promise<void>;
}

async function startMockServer(trustGrant?: TrustGrantPayload): Promise<MockServer> {
  const wss = new WebSocketServer({ host: '127.0.0.1', port: 0 });
  await once(wss, 'listening');
  const address = wss.address() as AddressInfo;
  const messages: Array<Record<string, unknown>> = [];
  const uploads = new Map<string, MockUpload>();
  const downloads = new Map<string, Buffer>();

  wss.on('connection', (socket) => {
    socket.on('message', (raw: Buffer) => {
      const message = JSON.parse(raw.toString()) as Record<string, any>;
      messages.push(message);

      const reply = (payload: unknown): void => {
        socket.send(JSON.stringify(payload));
      };
      const rpcOk = (result: unknown): void => {
        reply({
          type: 'rpc.response',
          requestId: message.requestId,
          sessionId: message.sessionId,
          ok: true,
          result,
          durationMs: 1,
        });
      };
      const rpcError = (code: string, text: string): void => {
        reply({
          type: 'rpc.response',
          requestId: message.requestId,
          sessionId: message.sessionId,
          ok: false,
          error: { code, message: text },
          durationMs: 1,
        });
      };

      switch (message.type) {
        case 'controller.hello': {
          reply({
            type: 'controller.authed',
            controllerId: message.controllerId,
            hasOwnerAccess: true,
            serverTime: Date.now(),
          });
          return;
        }
        case 'devices.list': {
          reply({
            type: 'devices.list.result',
            requestId: message.requestId,
            devices: [DEVICE_FIXTURE],
          });
          return;
        }
        case 'session.connect_owned': {
          reply({
            type: 'session.ready',
            requestId: message.requestId,
            sessionId: 'sess-1',
            device: DEVICE_FIXTURE,
            grantedScopes: message.requestedScopes ?? [...ALL_SCOPES],
            directControlUrl: 'ws://127.0.0.1:18791/control',
          });
          reply({ type: 'audit.push', event: AUDIT_FIXTURE });
          return;
        }
        case 'session.connect_assist': {
          reply({
            type: 'session.established',
            requestId: message.requestId,
            sessionId: 'sess-assist',
            device: DEVICE_FIXTURE,
            grantedScopes: message.requestedScopes ?? [...ALL_SCOPES],
            ...(trustGrant ? { trustGrant, trusted: true } : {}),
          });
          return;
        }
        case 'session.connect_trusted': {
          reply({
            type: 'session.established',
            requestId: message.requestId,
            sessionId: 'sess-trusted',
            device: DEVICE_FIXTURE,
            grantedScopes: message.requestedScopes ?? trustGrant?.scopes ?? [],
            trusted: true,
          });
          if (trustGrant) {
            reply({ type: 'trust.granted', sessionId: 'sess-trusted', trustGrant });
          }
          return;
        }
        case 'devices.query_trusted': {
          const matches = message.credentials.some((entry: { deviceId: string; trustToken: string }) =>
            entry.deviceId === trustGrant?.deviceId && entry.trustToken === trustGrant?.trustToken);
          reply({ type: 'devices.trusted_result', requestId: message.requestId, devices: matches ? [DEVICE_FIXTURE] : [] });
          return;
        }
        case 'session.close': {
          reply({
            type: 'session.closed',
            sessionId: message.sessionId,
            reason: message.reason ?? 'closed',
          });
          return;
        }
        case 'rpc.request': {
          const params = message.params as Record<string, any>;
          switch (message.method) {
            case 'net.probe': {
              rpcOk({endpoints:[{host:'private-test-value'}], hasPublicIpv6:false, hasEasyTier:false, hasTailscale:false});
              return;
            }
            case 'video.start': {
              rpcOk({ ok: true, streamId: params.streamId, codec: 'h264', encoder: 'mock H.264', width: 2560, height: 1440, fps: params.fps });
              return;
            }
            case 'video.keyframe': {
              rpcOk({ ok: true });
              reply({ type: 'video.frame', sessionId: message.sessionId, seq: 0, keyFrame: true,
                width: 2560, height: 1440, timestampMs: 0x12345678, dataBase64: 'AAAAAWU=' });
              return;
            }
            case 'video.stop': {
              rpcOk({ ok: true });
              return;
            }
            case 'screen.capture': {
              rpcOk({ format: 'jpeg', width: 2, height: 2, dataBase64: 'aW1hZ2U=' });
              return;
            }
            case 'shell.exec': {
              rpcOk({
                exitCode: 0,
                stdout: 'mock stdout\n',
                stderr: '',
                durationMs: 1,
                truncated: false,
                shellUsed: 'pwsh',
              });
              return;
            }
            case 'stream.status': {
              rpcOk({ apolloRunning: true, endpoints: [], displays: [], firewallReady: true, recommendations: [] });
              return;
            }
            case 'power.wol': {
              rpcOk({ sent: true, mac: params.mac, broadcast: params.broadcast ?? '255.255.255.255', port: params.port ?? 9 });
              return;
            }
            case 'fs.upload_chunk': {
              const existing: MockUpload = uploads.get(params.path) ?? {
                chunks: [] as Buffer[],
                totalSize: params.totalSize,
              };
              existing.chunks.push(Buffer.from(params.dataBase64, 'base64'));
              existing.totalSize = params.totalSize;
              if (params.expectedSha256) {
                existing.expectedSha256 = params.expectedSha256;
              }
              uploads.set(params.path, existing);
              const bytesWritten = existing.chunks.reduce((sum, item) => sum + item.length, 0);
              if (params.final) {
                const sha256 = crypto
                  .createHash('sha256')
                  .update(Buffer.concat(existing.chunks))
                  .digest('hex');
                rpcOk({ path: params.path, bytesWritten, completed: true, sha256 });
              } else {
                rpcOk({ path: params.path, bytesWritten, completed: false });
              }
              return;
            }
            case 'fs.download_chunk': {
              const data = downloads.get(params.path);
              if (!data) {
                rpcError('ENOENT', `mock file not found: ${params.path}`);
                return;
              }
              const offset = Number(params.offset);
              const chunkSize = Number(params.chunkSize ?? FILE_CHUNK_SIZE);
              const chunk = data.subarray(offset, offset + chunkSize);
              const eof = offset + chunk.length >= data.length;
              rpcOk({
                path: params.path,
                offset,
                totalSize: data.length,
                dataBase64: chunk.toString('base64'),
                eof,
                // 与真实 Agent 行为一致：返回当前分片的 SHA-256。
                sha256: crypto.createHash('sha256').update(chunk).digest('hex'),
              });
              return;
            }
            default: {
              rpcError('UNKNOWN_METHOD', `mock does not implement ${String(message.method)}`);
              return;
            }
          }
        }
        default:
          return;
      }
    });
  });

  return {
    port: address.port,
    messages,
    uploads,
    downloads,
    close: async () => {
      for (const socket of wss.clients) {
        socket.terminate();
      }
      await new Promise<void>((resolve) => {
        wss.close(() => resolve());
      });
    },
  };
}

test('loadConfig merges defaults, config file and environment with correct precedence', async () => {
  const directory = await fs.promises.mkdtemp(path.join(os.tmpdir(), 'nexdesk-config-'));
  const keys = [
    'NEXDESK_CONFIG_DIR',
    'NEXDESK_SERVER',
    'NEXDESK_OWNER_TOKEN',
    'NEXDESK_CONTROLLER_LABEL',
    'NEXDESK_HOSTED_SERVER',
  ] as const;
  const original = new Map(keys.map((key) => [key, process.env[key]]));

  process.env.NEXDESK_CONFIG_DIR = directory;
  delete process.env.NEXDESK_SERVER;
  delete process.env.NEXDESK_OWNER_TOKEN;
  delete process.env.NEXDESK_CONTROLLER_LABEL;
  delete process.env.NEXDESK_HOSTED_SERVER;

  try {
    const defaults = loadConfig();
    assert.equal(defaults.serverUrl, DEFAULT_SERVER_URL);
    assert.equal(defaults.ownerToken, DEFAULT_OWNER_TOKEN);
    assert.equal(defaults.controllerLabel, os.hostname());
    assert.equal(defaults.serverUrl, 'ws://127.0.0.1:18790/ws');
    assert.equal(defaults.ownerToken, '');
    const hosted = 'wss://signaling.example.com/ws';
    process.env.NEXDESK_HOSTED_SERVER = hosted;
    assert.equal(loadConfig().serverUrl, hosted);
    saveConfig({ ownerToken: 'legacy-local' });
    assert.equal(loadConfig().serverUrl, 'ws://127.0.0.1:18790/ws');
    assert.equal(loadConfig({ serverUrl: hosted }).ownerToken, '');

    saveConfig({
      serverUrl: 'ws://file.test:18790/ws',
      ownerToken: 'file-token',
      controllerLabel: 'file-label',
    });

    const stored = JSON.parse(
      await fs.promises.readFile(path.join(directory, 'config.json'), 'utf8'),
    ) as Record<string, unknown>;
    assert.deepEqual(stored, {
      controllerId: defaults.controllerId,
      savedHosts: [],
      serverUrl: 'ws://file.test:18790/ws',
      ownerToken: 'file-token',
      controllerLabel: 'file-label',
    });

    const fromFile = loadConfig();
    assert.equal(fromFile.serverUrl, 'ws://file.test:18790/ws');
    assert.equal(fromFile.ownerToken, 'file-token');
    assert.equal(fromFile.controllerLabel, 'file-label');

    process.env.NEXDESK_SERVER = 'ws://env.test/ws';
    process.env.NEXDESK_OWNER_TOKEN = 'env-token';
    const fromEnv = loadConfig();
    assert.equal(fromEnv.serverUrl, 'ws://env.test/ws');
    assert.equal(fromEnv.ownerToken, 'env-token');
    assert.equal(fromEnv.controllerLabel, 'file-label');

    const overridden = loadConfig({
      serverUrl: 'wss://override.test/ws',
      controllerLabel: 'override-label',
    });
    assert.equal(overridden.serverUrl, 'wss://override.test/ws');
    assert.equal(overridden.ownerToken, '', 'another server must not inherit an environment token');
    assert.equal(overridden.controllerLabel, 'override-label');
    assert.equal(overridden.controllerId, defaults.controllerId);
    delete process.env.NEXDESK_OWNER_TOKEN;
    delete process.env.NEXDESK_SERVER;
    const host: SavedHostRecord = {deviceId:'first', trustId:'t1', name:'test', hostname:'test', trustToken:'test-fixture', scopes:['view_screen'], pinnedAt:1};
    const writeLegacy = (data: object) => fs.writeFileSync(path.join(directory, 'config.json'), JSON.stringify(data));
    writeLegacy({savedHosts: [host]});
    const local = 'ws://127.0.0.1:18790/ws';
    assert.equal(loadConfig().serverUrl, local);
    saveConfig({serverUrl:hosted});
    assert.equal(listSavedHosts(hosted).length, 0);
    upsertSavedHost({...host, serverUrl: hosted});
    assert.equal(listSavedHosts().length, 2);
    removeSavedHost('first', hosted);
    assert.equal(listSavedHosts(local).length, 1);
    writeLegacy({});
    upsertSavedHost({...host, serverUrl: hosted});
    assert.equal(loadConfig().serverUrl, hosted);
    assert.equal(loadConfig().savedHosts.length, 1);
  } finally {
    for (const key of keys) {
      const value = original.get(key);
      if (value === undefined) {
        delete process.env[key];
      } else {
        process.env[key] = value;
      }
    }
    await fs.promises.rm(directory, { recursive: true, force: true });
  }
});


async function openMcp(directory: string, serverUrl: string, gatewayUrl: string): Promise<Client> {
  const client = new Client({ name: 'nexdesk-mcp-test', version: '0.1.0' });
  await client.connect(new StdioClientTransport({
    command: process.execPath,
    args: [fileURLToPath(new URL('./mcp.js', import.meta.url))],
    env: {
      NEXDESK_CONFIG_DIR: directory,
      NEXDESK_SERVER: serverUrl,
      NEXDESK_OWNER_TOKEN: 'mcp-test-owner',
      NEXDESK_GATEWAY_URL: gatewayUrl,
      NEXDESK_MCP_NO_GATEWAY: '0',
    },
  }));
  return client;
}

async function mcpJson<T>(client: Client, name: string, args: Record<string, unknown> = {}): Promise<T> {
  const result: CallToolResult = CallToolResultSchema.parse(await client.callTool({ name, arguments: args }));
  const text = result.content.find((item) => item.type === 'text')?.text;
  assert.ok(!result.isError && text, text ?? 'MCP returned no result');
  return JSON.parse(text) as T;
}

type McpSession = { reused?: boolean; session: { sessionId: string } };
type McpSavedHosts = { hosts: Array<Omit<SavedHostRecord, 'trustToken'> & { online: boolean }> };

test('MCP uses an existing Gateway session for RPC and leaves it connected on exit', { timeout: 12_000 }, async () => {
  const directory = await fs.promises.mkdtemp(path.join(os.tmpdir(), 'nexdesk-mcp-shared-'));
  const backend = await startMockServer();
  const serverUrl = 'ws://127.0.0.1:' + backend.port + '/ws';
  const gateway = await createLocalGateway({
    port: 0, autoConnect: false, config: { serverUrl, controllerId: 'desktop-test' },
  });
  let client: Client | undefined;
  try {
    const desktop = await fetch(gateway.url + '/api/connect/owned', {
      method: 'POST', body: JSON.stringify({ deviceId: DEVICE_FIXTURE.deviceId }),
    });
    assert.equal(desktop.status, 200);
    const { sessionId } = await desktop.json() as { sessionId: string };
    client = await openMcp(directory, serverUrl, gateway.url);

    assert.equal((await mcpJson<{ sessionId: string }>(client, 'nexdesk_transport_info')).sessionId, sessionId);
    const devices = await mcpJson<{ devices: DeviceInfo[] }>(client, 'nexdesk_list_devices');
    assert.equal(devices.devices[0]?.deviceId, DEVICE_FIXTURE.deviceId);
    for (const kind of ['owned', 'trusted']) {
      const connection: McpSession = await mcpJson(client, 'nexdesk_connect_' + kind, {
        deviceId: DEVICE_FIXTURE.deviceId, scopes: ['view_screen'],
      });
      assert.equal(connection.reused, true);
      assert.equal(connection.session.sessionId, sessionId);
    }

    const screenshot = CallToolResultSchema.parse(await client.callTool({ name: 'nexdesk_screenshot' }));
    assert.deepEqual(screenshot.content[0], { type: 'image', mimeType: 'image/jpeg', data: 'aW1hZ2U=' });
    const content = Buffer.alloc(FILE_CHUNK_SIZE + 19, 0x5a);
    const source = path.join(directory, 'source.bin');
    const target = path.join(directory, 'target.bin');
    await fs.promises.writeFile(source, content);
    const args = { localPath: source, remotePath: 'shared.bin' };
    assert.equal((await mcpJson<{ chunks: number }>(client, 'nexdesk_fs_push', args)).chunks, 2);
    const uploaded = Buffer.concat(backend.uploads.get(args.remotePath)!.chunks);
    assert.deepEqual(uploaded, content);
    backend.downloads.set(args.remotePath, uploaded);
    const pulled = await mcpJson<{ checksumVerified: boolean }>(
      client, 'nexdesk_fs_pull', { ...args, localPath: target });
    assert.equal(pulled.checksumVerified, true);
    assert.deepEqual(await fs.promises.readFile(target), content);
    const rpc = backend.messages.filter((frame) => frame.type === 'rpc.request');
    assert.equal(rpc.length, 5);
    assert.ok(rpc.every((frame) => frame.actor === 'ai:mcp' && frame.sessionId === sessionId));

    await client.close();
    assert.ok(gateway.client.getSession(sessionId));
    assert.equal(backend.messages.filter((frame) => frame.type === 'controller.hello').length, 1);
    assert.equal(backend.messages.filter((frame) => frame.type === 'session.connect_owned').length, 1);
    assert.ok(!backend.messages.some((frame) => frame.type === 'session.close'));
  } finally {
    await client?.close();
    await gateway.close();
    await backend.close();
    await fs.promises.rm(directory, { recursive: true, force: true });
  }
});

test('MCP skips mismatched Gateway and persists standalone trust across restarts', { timeout: 12_000 }, async () => {
  const directory = await fs.promises.mkdtemp(path.join(os.tmpdir(), 'nexdesk-mcp-standalone-'));
  const grant: TrustGrantPayload = {
    trustId: 'trust-mcp', trustToken: 'a'.repeat(64), deviceId: DEVICE_FIXTURE.deviceId,
    deviceName: DEVICE_FIXTURE.name, hostname: DEVICE_FIXTURE.hostname, scopes: ['view_screen'], grantedAt: Date.now(),
  };
  const backend = await startMockServer(grant);
  const serverUrl = 'ws://127.0.0.1:' + backend.port + '/ws';
  const otherGateway = await createLocalGateway({
    port: 0, autoConnect: false, config: { serverUrl: 'ws://127.0.0.1:1/ws', controllerId: 'other-gateway' },
  });
  let client: Client | undefined;
  try {
    client = await openMcp(directory, serverUrl, otherGateway.url);
    await mcpJson(client, 'nexdesk_connect_assist', { assistCode: '123-456-789', pin: '123456' });
    await client.close();

    client = await openMcp(directory, serverUrl, otherGateway.url);
    const { hosts } = await mcpJson<McpSavedHosts>(client, 'nexdesk_saved_hosts');
    assert.equal(hosts.length, 1);
    assert.equal(hosts[0]?.deviceId, grant.deviceId);
    assert.equal(hosts[0]?.online, true);
    assert.ok(hosts[0] && !('trustToken' in hosts[0]));
    const args = { deviceId: grant.deviceId, scopes: ['view_screen'] };
    const first = await mcpJson<McpSession>(client, 'nexdesk_connect_trusted', args);
    const again = await mcpJson<McpSession>(client, 'nexdesk_connect_trusted', args);
    assert.equal(first.session.sessionId, 'sess-trusted');
    assert.equal(again.session.sessionId, first.session.sessionId);
    assert.equal(again.reused, true);
    const attempts = backend.messages.filter((frame) => frame.type === 'session.connect_trusted');
    assert.equal(attempts.length, 1);
    assert.ok(attempts[0]?.trustToken === grant.trustToken, 'Expected persisted trust credential');
    assert.equal(otherGateway.client.connected, false);
    await mcpJson(client, 'nexdesk_disconnect');
    assert.ok(backend.messages.some((frame) => frame.type === 'session.close' && frame.sessionId === first.session.sessionId));
  } finally {
    await client?.close();
    await otherGateway.close();
    await backend.close();
    await fs.promises.rm(directory, { recursive: true, force: true });
  }
});

const meshPeerRows = [
  {
    id: '121', ipv4: '10.126.126.1/24', hostname: '本机', cost: 'Local',
    lat_ms: '-', loss_rate: '-', rx_bytes: '-', tx_bytes: '-', tunnel_proto: '-', nat_type: 'FullCone',
  },
  {
    id: 122, cidr: '10.126.126.2/24', hostname: '玩家二', cost: 'p2p',
    lat_ms: '12.25', loss_rate: '0.0%', rx_bytes: '2 kB', tx_bytes: '3 kB', tunnel_proto: 'udp', nat_type: 'Restricted',
  },
];

test('parseEasyTierPeers normalizes CIDR, numeric values and local latency', () => {
  assert.deepEqual(parseEasyTierPeers(JSON.stringify(meshPeerRows)), [
    {
      id: '121', ipv4: '10.126.126.1', hostname: '本机', cost: 'Local',
      isLocal: true, isP2P: false, latencyMs: null, lossRate: '-',
      rxBytes: '-', txBytes: '-', tunnel: '-', natType: 'FullCone',
    },
    {
      id: '122', ipv4: '10.126.126.2', hostname: '玩家二', cost: 'p2p',
      isLocal: false, isP2P: true, latencyMs: 12.25, lossRate: '0.0%',
      rxBytes: '2 kB', txBytes: '3 kB', tunnel: 'udp', natType: 'Restricted',
    },
  ]);
});

test('getMeshStatus skips CLI queries when state is missing or the PID is stale', async (t) => {
  const directory = await fs.promises.mkdtemp(path.join(os.tmpdir(), 'nexdesk-mesh-status-'));
  t.after(() => fs.promises.rm(directory, { recursive: true, force: true }));
  const stateFilePath = path.join(directory, 'state.json');
  const runCli = async (): Promise<string> => assert.fail('stopped Mesh should not run EasyTier CLI');
  const missing = await getMeshStatus({ stateFilePath, runCli });
  assert.equal(missing.running, false);
  assert.deepEqual(missing.peers, []);

  await fs.promises.writeFile(stateFilePath, JSON.stringify({ pid: 1234, roomTitle: '旧房间' }));
  const stale = await getMeshStatus({
    stateFilePath,
    runCli,
    isPidAlive: (pid) => {
      assert.equal(pid, 1234);
      return false;
    },
  });
  assert.deepEqual(stale, missing);
});

test('getMeshStatus reads active room and normalizes EasyTier CLI output', async (t) => {
  const directory = await fs.promises.mkdtemp(path.join(os.tmpdir(), 'nexdesk-mesh-status-'));
  t.after(() => fs.promises.rm(directory, { recursive: true, force: true }));
  const stateFilePath = path.join(directory, 'state.json');
  const cliPath = path.join(directory, 'easytier-cli.exe');
  const corePath = path.join(directory, 'easytier-core.exe');
  await fs.promises.writeFile(corePath, '');
  const state = {
    pid: 1234,
    guiPid: 5678,
    rpcPortal: '127.0.0.1:15890',
    cliPath,
    corePath,
    deviceName: 'NexDeskMesh',
    roomTitle: '测试联机',
    networkName: 'nexdesk-test',
    startedAt: '2026-12-07T10:00:00.000Z',
  };
  await fs.promises.writeFile(stateFilePath, JSON.stringify(state));

  const requests: string[][] = [];
  const status = await getMeshStatus({
    stateFilePath,
    isPidAlive: (pid) => pid === state.pid,
    runCli: async (executable, args, timeoutMs) => {
      assert.equal(executable, cliPath);
      assert.equal(timeoutMs, 3_000);
      requests.push(args);
      return JSON.stringify(args[4] === 'peer' ? meshPeerRows : {
        ipv4_addr: '10.126.126.1/24',
        stun_info: { udp_nat_type: 3 },
      });
    },
  });
  assert.deepEqual(requests, [
    ['-p', state.rpcPortal, '-o', 'json', 'peer', 'list'],
    ['-p', state.rpcPortal, '-o', 'json', 'node', 'info'],
  ]);
  assert.equal(status.running, true);
  assert.equal(status.pid, state.pid);
  assert.equal(status.roomTitle, state.roomTitle);
  assert.equal(status.networkName, state.networkName);
  assert.equal(status.deviceName, state.deviceName);
  assert.equal(status.rpcPortal, state.rpcPortal);
  assert.equal(status.startedAt, state.startedAt);
  assert.equal(status.easyTierPath, corePath);
  assert.equal(status.virtualIpv4, '10.126.126.1');
  assert.equal(status.natType, 'FullCone');
  assert.equal(status.error, undefined);
  assert.deepEqual(status.peers, parseEasyTierPeers(JSON.stringify(meshPeerRows)));

  const partial = await getMeshStatus({
    stateFilePath,
    isPidAlive: () => true,
    runCli: async (_executable, args) => {
      if (args[4] === 'node') throw new Error('timed out');
      return JSON.stringify(meshPeerRows);
    },
  });
  assert.equal(partial.running, true);
  assert.equal(partial.virtualIpv4, '10.126.126.1');
  assert.equal(partial.natType, 'FullCone');
  assert.deepEqual(partial.peers, status.peers);
  assert.match(partial.error ?? '', /node info.*timed out/);
});

test('parseCliArgs parses Mesh status and UI commands', () => {
  assert.deepEqual(parseCliArgs(['mesh', 'status', '--json']), { kind: 'mesh-status', json: true });
  assert.deepEqual(parseCliArgs(['mesh', 'ui']), { kind: 'mesh-ui' });
});

test('local gateway exposes MCP config, status and CORS preflight', async () => {
  const gateway = await createLocalGateway({
    port: 0,
    autoConnect: false,
    config: {
      serverUrl: 'ws://127.0.0.1:9/ws',
      ownerToken: 'gateway-token',
      controllerLabel: 'gateway-test',
    },
    logger: () => undefined,
  });

  try {
    const configResponse = await fetch(`${gateway.url}/api/mcp-config`);
    assert.equal(configResponse.status, 200);
    assert.equal(configResponse.headers.get('access-control-allow-origin'), '*');
    const mcpConfig = (await configResponse.json()) as {
      mcpServers: {
        nexdesk: { command: string; args: string[]; env: Record<string, string> };
      };
    };
    assert.ok(mcpConfig.mcpServers.nexdesk);
    assert.ok(mcpConfig.mcpServers.nexdesk.command.length > 0);
    assert.ok(mcpConfig.mcpServers.nexdesk.args[0]?.endsWith(path.join('dist', 'mcp.js')));
    assert.equal(mcpConfig.mcpServers.nexdesk.env.NEXDESK_SERVER, 'ws://127.0.0.1:9/ws');
    assert.equal(mcpConfig.mcpServers.nexdesk.env.NEXDESK_OWNER_TOKEN, 'gateway-token');
    assert.equal(mcpConfig.mcpServers.nexdesk.env.NEXDESK_CONTROLLER_LABEL, 'gateway-test');

    const statusResponse = await fetch(`${gateway.url}/api/status`);
    assert.equal(statusResponse.status, 200);
    const status = (await statusResponse.json()) as {
      connectedToSignaling: boolean;
      serverUrl: string;
      hasOwnerAccess: boolean;
      activeSessions: unknown[];
    };
    assert.equal(status.connectedToSignaling, false);
    assert.equal(status.serverUrl, 'ws://127.0.0.1:9/ws');
    assert.equal(status.hasOwnerAccess, false);
    assert.deepEqual(status.activeSessions, []);

    const meshResponse = await fetch(`${gateway.url}/api/mesh/status`);
    assert.equal(meshResponse.status, 200);
    const mesh = (await meshResponse.json()) as MeshLocalStatus;
    assert.equal(typeof mesh.running, 'boolean');
    assert.ok(Array.isArray(mesh.peers));

    const preflight = await fetch(`${gateway.url}/api/config`, { method: 'OPTIONS' });
    assert.equal(preflight.status, 204);
    assert.equal(preflight.headers.get('access-control-allow-methods'), 'GET,POST,DELETE,OPTIONS');
    assert.equal(preflight.headers.get('access-control-allow-origin'), '*');

    const badRequest = await fetch(`${gateway.url}/api/disconnect`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({}),
    });
    assert.equal(badRequest.status, 400);
    const errorBody = (await badRequest.json()) as { error: string; code: string };
    assert.equal(typeof errorBody.error, 'string');
    assert.equal(errorBody.code, 'BAD_REQUEST');
  } finally {
    await gateway.close();
  }
});

test('gateway checks video origin and PIN, sends ready before relay NXV1, and stops by stream ID', { timeout: 5000 }, async () => {
  const backend = await startMockServer();
  const gateway = await createLocalGateway({
    host: '127.0.0.1', port: 0, mobileAccess: true, accessPin: '124680',
    config: { serverUrl: 'ws://127.0.0.1:' + backend.port + '/ws' }, autoConnect: false,
  });
  try {
    await gateway.client.connect();
    const session = await gateway.client.connectOwned('dev-1');
    const url = gateway.url.replace('http:', 'ws:') + '/api/sessions/' + session.sessionId + '/video';
    for (const [query, origin, reason] of [
      ['', gateway.url, /401/],
      ['?pin=124680', 'http://example.invalid', /403/],
    ] as const) {
      const denied = new WebSocket(url + query, { origin });
      const [error] = await once(denied, 'error');
      assert.match(String(error), reason);
    }
    const socket = new WebSocket(url + '?pin=124680', { origin: gateway.url });
    const frames = new Promise<Array<{ data: Buffer; binary: boolean }>>((resolve, reject) => {
      const received: Array<{ data: Buffer; binary: boolean }> = [];
      socket.on('message', (data: Buffer, binary) => {
        received.push({ data, binary });
        if (received.length === 2) resolve(received);
      });
      socket.once('error', reject);
    });
    const [ready, packet] = await frames;
    assert.equal(ready!.binary, false);
    assert.deepEqual(JSON.parse(ready!.data.toString()), {
      type: 'video.ready', codec: 'h264', encoder: 'mock H.264', width: 2560, height: 1440, fps: 60,
    });
    assert.equal(packet!.binary, true);
    assert.equal(packet!.data.toString('hex'), '4e58563101000aa00578563412050000000000000165');
    const closed = once(socket, 'close');
    socket.close();
    await closed;
    const rpc = (method: string) => backend.messages.find((message) => message.method === method)?.params;
    const deadline = Date.now() + 1000;
    while (!rpc('video.stop') && Date.now() < deadline) await new Promise((resolve) => setTimeout(resolve, 10));
    const start = rpc('video.start') as { streamId: string };
    assert.deepEqual(start, { streamId: start.streamId, fps: 60, bitrateKbps: 6000, maxWidth: 0 });
    assert.deepEqual(rpc('video.keyframe'), { streamId: start.streamId });
    assert.deepEqual(rpc('video.stop'), { streamId: start.streamId });
  } finally {
    await gateway.close();
    await backend.close();
  }
});

test('gateway proxies RPC and exposes full session/device views to the desktop UI', async () => {
  const server = await startMockServer();
  const gateway = await createLocalGateway({
    port: 0,
    autoConnect: true,
    config: {
      serverUrl: `ws://127.0.0.1:${server.port}/ws`,
      ownerToken: 'gateway-owner',
      controllerLabel: 'gateway-e2e',
    },
    logger: () => undefined,
    reconnectDelayMs: 200,
  });

  const waitFor = async <T>(fn: () => Promise<T | undefined>, label: string): Promise<T> => {
    const deadline = Date.now() + 5_000;
    for (;;) {
      const value = await fn();
      if (value !== undefined) {
        return value;
      }
      if (Date.now() > deadline) {
        throw new Error(`timed out waiting for ${label}`);
      }
      await new Promise((resolve) => setTimeout(resolve, 50));
    }
  };

  try {
    await waitFor(async () => {
      const status = (await (await fetch(`${gateway.url}/api/status`)).json()) as {
        connectedToSignaling: boolean;
      };
      return status.connectedToSignaling ? status : undefined;
    }, 'gateway signaling connection');

    const connectResponse = await fetch(`${gateway.url}/api/connect/owned`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ deviceId: 'dev-1', scopes: [...ALL_SCOPES] }),
    });
    assert.equal(connectResponse.status, 200);
    const session = (await connectResponse.json()) as {
      sessionId: string;
      mode: string;
      device: { deviceId: string; name: string };
      grantedScopes: string[];
    };
    assert.equal(session.sessionId, 'sess-1');
    assert.equal(session.mode, 'owned');
    assert.equal(session.device.deviceId, 'dev-1');
    assert.equal(session.device.name, 'Unit Test PC');

    const rpcResponse = await fetch(`${gateway.url}/api/rpc`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        sessionId: session.sessionId,
        method: 'shell.exec',
        params: { command: 'echo gateway' },
        actor: 'human:desktop',
      }),
    });
    assert.equal(rpcResponse.status, 200);
    const rpcResult = (await rpcResponse.json()) as {
      exitCode: number;
      stdout: string;
    };
    assert.equal(rpcResult.exitCode, 0);
    assert.equal(rpcResult.stdout, 'mock stdout\n');

    const status = (await (await fetch(`${gateway.url}/api/status`)).json()) as {
      activeSessions: Array<{ sessionId: string; device: { deviceId: string } }>;
    };
    assert.equal(status.activeSessions.length, 1);
    assert.equal(status.activeSessions[0]?.sessionId, 'sess-1');
    assert.equal(status.activeSessions[0]?.device.deviceId, 'dev-1');

    const connectInfoResponse = await fetch(`${gateway.url}/api/mobile/connect-info`);
    const connectInfo = (await connectInfoResponse.json()) as Record<string, unknown>;
    assert.equal(connectInfoResponse.status, 200);
    assert.equal(connectInfo.serverUrl, `ws://127.0.0.1:${server.port}/ws`);
    assert.ok(Array.isArray(connectInfo.gatewayUrls));
    assert.ok(Array.isArray(connectInfo.ipv6Hosts));
    assert.ok(Array.isArray(connectInfo.lanHosts));
    assert.equal(typeof connectInfo.artemisHint, 'string');
    assert.ok(Array.isArray(connectInfo.devices));
    assert.equal('ownerToken' in connectInfo, false);

    const streamStatusResponse = await fetch(`${gateway.url}/api/stream/status`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ sessionId: session.sessionId }) });
    assert.equal(streamStatusResponse.status, 200);
    assert.equal((await streamStatusResponse.json() as { apolloRunning: boolean }).apolloRunning, true);
    const wolResponse = await fetch(`${gateway.url}/api/wol`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ sessionId: session.sessionId, mac: '00:11:22:33:44:55' }) });
    assert.equal(wolResponse.status, 200);
    assert.equal((await wolResponse.json() as { sent: boolean }).sent, true);

    const mcpConfig = (await (await fetch(`${gateway.url}/api/mcp-config`)).json()) as {
      mcpServers: Record<string, unknown>;
      cliHint: string;
    };
    assert.equal(typeof mcpConfig.cliHint, 'string');
    assert.ok(mcpConfig.cliHint.includes('mcp.js'));

    const abort = new AbortController();
    const sseResponse = await fetch(`${gateway.url}/api/events`, { signal: abort.signal });
    assert.equal(sseResponse.headers.get('content-type'), 'text/event-stream; charset=utf-8');
    assert.equal(sseResponse.headers.get('access-control-allow-origin'), '*');
    const reader = sseResponse.body?.getReader();
    assert.ok(reader);
    const firstChunk = await reader.read();
    const sseText = new TextDecoder().decode(firstChunk.value);
    assert.ok(sseText.includes('"type":"status"'));
    abort.abort();
    await reader.cancel().catch(() => undefined);
  } finally {
    await gateway.close();
    await server.close();
  }
});

test('parseCliArgs parses all core subcommands and rejects invalid flags', () => {
  assert.deepEqual(parseCliArgs([]), { kind: 'help' });
  assert.deepEqual(parseCliArgs(['devices', '--json']), { kind: 'devices', json: true });

  assert.deepEqual(parseCliArgs(['config', 'show', '--json']), {
    kind: 'config-show',
    json: true,
  });
  assert.deepEqual(parseCliArgs(['config', 'set', '--server', 'ws://x/ws', '--token', 'tok']), {
    kind: 'config-set',
    serverUrl: 'ws://x/ws',
    ownerToken: 'tok',
  });

  const execCommand = parseCliArgs([
    'exec',
    'dev-1',
    'Get-Date',
    '--pin',
    '123456',
    '--shell',
    'pwsh',
    '--cwd',
    'C:\\work',
  ]);
  assert.equal(execCommand.kind, 'exec');
  if (execCommand.kind === 'exec') {
    assert.equal(execCommand.target, 'dev-1');
    assert.equal(execCommand.command, 'Get-Date');
    assert.equal(execCommand.pin, '123456');
    assert.equal(execCommand.shell, 'pwsh');
    assert.equal(execCommand.cwd, 'C:\\work');
  }

  const fsPush = parseCliArgs([
    'fs',
    'push',
    'dev-1',
    'C:\\local\\a.txt',
    'C:\\remote\\a.txt',
    '--pin',
    '111111',
  ]);
  assert.equal(fsPush.kind, 'fs-push');
  if (fsPush.kind === 'fs-push') {
    assert.equal(fsPush.localPath, 'C:\\local\\a.txt');
    assert.equal(fsPush.remotePath, 'C:\\remote\\a.txt');
    assert.equal(fsPush.pin, '111111');
  }

  const fsList = parseCliArgs(['fs', 'ls', 'dev-1', 'C:\\work', '--hidden', '--json']);
  assert.equal(fsList.kind, 'fs-ls');
  if (fsList.kind === 'fs-ls') {
    assert.equal(fsList.remotePath, 'C:\\work');
    assert.equal(fsList.includeHidden, true);
    assert.equal(fsList.json, true);
  }

  const screen = parseCliArgs([
    'screen',
    'dev-1',
    '--out',
    'shot.jpg',
    '--format',
    'jpeg',
    '--display',
    '1',
  ]);
  assert.equal(screen.kind, 'screen');
  if (screen.kind === 'screen') {
    assert.equal(screen.out, 'shot.jpg');
    assert.equal(screen.format, 'jpeg');
    assert.equal(screen.displayIndex, 1);
  }

  const hotkey = parseCliArgs(['input', 'hotkey', 'dev-1', 'ctrl+shift+s']);
  assert.equal(hotkey.kind, 'input-hotkey');
  if (hotkey.kind === 'input-hotkey') {
    assert.deepEqual(hotkey.keys, ['ctrl', 'shift', 's']);
  }

  const stream = parseCliArgs([
    'stream',
    'prepare',
    'dev-1',
    '--fps',
    '120',
    '--444',
    '--hdr',
    '--virtual',
  ]);
  assert.equal(stream.kind, 'stream-prepare');
  if (stream.kind === 'stream-prepare') {
    assert.equal(stream.fps, 120);
    assert.equal(stream.chroma444, true);
    assert.equal(stream.hdr, true);
    assert.equal(stream.virtualDisplay, true);
    assert.equal(stream.privacyScreen, false);
  }

  const gateway = parseCliArgs(['gateway', '--port', '19000']);
  assert.deepEqual(gateway, { kind: 'gateway', port: 19000, host: '127.0.0.1', mobileAccess: false });

  assert.deepEqual(parseCliArgs(['doctor']), { kind: 'doctor' });
  assert.deepEqual(parseCliArgs(['wol', '00:11:22:33:44:55', '--via', 'online-1']), { kind: 'wol', target: '00:11:22:33:44:55', via: 'online-1' });
  assert.deepEqual(parseCliArgs(['stream', 'status', 'dev-1']), { kind: 'stream-control', action: 'status', target: 'dev-1', apply: false, json: false });
  assert.deepEqual(parseCliArgs(['stream', 'privacy', 'dev-1', '--off']), { kind: 'stream-control', action: 'privacy', target: 'dev-1', apply: false, enabled: false, json: false });

  assert.throws(() => parseCliArgs(['devices', '--bogus']), CliUsageError);
  assert.throws(() => parseCliArgs(['fs', 'push', 'dev-1']), CliUsageError);
  assert.throws(() => parseCliArgs(['exec', 'dev-1']), CliUsageError);
});

test('NexDeskClient authenticates, runs RPC and transfers files via mock signaling server', async () => {
  const server = await startMockServer();
  const directory = await fs.promises.mkdtemp(path.join(os.tmpdir(), 'nexdesk-client-'));
  const client = new NexDeskClient({
    serverUrl: `ws://127.0.0.1:${server.port}/ws`,
    ownerToken: 'owner-secret',
    controllerLabel: 'unit-test-controller',
    controllerId: 'ctl_unit_test',
    requestTimeoutMs: 5_000,
  });

  try {
    const auditPromise = new Promise<AuditEvent>((resolve) => {
      client.on('audit', resolve);
    });

    await client.connect();
    assert.equal(client.connected, true);
    assert.equal(client.hasOwnerAccess, true);
    assert.equal(client.controllerId, 'ctl_unit_test');

    const devices = await client.listDevices();
    assert.equal(devices.length, 1);
    assert.equal(devices[0]?.deviceId, 'dev-1');

    const session = await client.connectOwned('dev-1', ['shell_exec', 'file_transfer']);
    assert.equal(session.sessionId, 'sess-1');
    assert.equal(session.mode, 'owned');
    assert.equal(session.device.name, 'Unit Test PC');
    assert.equal(client.activeSessions.length, 1);

    const auditEvent = await auditPromise;
    assert.equal(auditEvent.id, 'audit-1');
    assert.equal(auditEvent.method, 'sys.info');

    const execResult = await client.rpc(
      'sess-1',
      'shell.exec',
      { command: 'echo hi' },
      'ai:mcp',
    );
    assert.equal(execResult.exitCode, 0);
    assert.equal(execResult.stdout, 'mock stdout\n');

    const execFrame = server.messages.find(
      (message) => message.type === 'rpc.request' && message.method === 'shell.exec',
    );
    assert.ok(execFrame);
    assert.equal(execFrame.actor, 'ai:mcp');

    const localUpload = path.join(directory, 'upload.bin');
    const uploadData = crypto.randomBytes(FILE_CHUNK_SIZE + 777);
    await fs.promises.writeFile(localUpload, uploadData);

    const pushResult = await client.pushFile(
      'sess-1',
      localUpload,
      'C:\\remote\\upload.bin',
      'ai:mcp',
    );
    assert.equal(pushResult.bytes, uploadData.length);
    assert.equal(pushResult.chunks, 2);
    assert.equal(
      pushResult.sha256,
      crypto.createHash('sha256').update(uploadData).digest('hex'),
    );

    const uploaded = server.uploads.get('C:\\remote\\upload.bin');
    assert.ok(uploaded);
    assert.equal(uploaded.chunks.length, 2);
    assert.deepEqual(Buffer.concat(uploaded.chunks), uploadData);
    assert.equal(uploaded.expectedSha256, pushResult.sha256);

    const remoteData = Buffer.concat([
      Buffer.from('nexdesk pull file content — 你好\n', 'utf8'),
      crypto.randomBytes(FILE_CHUNK_SIZE * 2 + 123),
    ]);
    server.downloads.set('C:\\remote\\download.txt', remoteData);
    const localDownload = path.join(directory, 'nested', 'download.txt');
    const pullResult = await client.pullFile(
      'sess-1',
      'C:\\remote\\download.txt',
      localDownload,
      'ai:mcp',
    );
    assert.equal(pullResult.bytes, remoteData.length);
    assert.equal(pullResult.checksumVerified, true);
    assert.deepEqual(await fs.promises.readFile(localDownload), remoteData);

    await client.disconnect('sess-1', 'test finished');
    assert.equal(client.activeSessions.length, 0);
  } finally {
    await client.close();
    await server.close();
    await fs.promises.rm(directory, { recursive: true, force: true });
  }
});

test('NexDeskClient upgrades to direct transport, routes RPC directly and falls back on disconnect', { timeout: 5000 }, async () => {
  const directServer = new WebSocketServer({ host: '127.0.0.1', port: 0 });
  await once(directServer, 'listening');
  const directPort = (directServer.address() as AddressInfo).port;
  let directPeer: import('ws').WebSocket | undefined;
  const directRequests: Array<Record<string, unknown>> = [];
  directServer.on('connection', (socket) => {
    directPeer = socket;
    socket.on('message', (raw: Buffer) => {
      const message = JSON.parse(raw.toString()) as Record<string, any>;
      directRequests.push(message);
      if (message.type === 'rpc.request' && message.method === 'input.type') {
        // Host has acted, but its acknowledgment was lost.
        socket.close();
        return;
      }
      if (message.type === 'direct.auth') socket.send(JSON.stringify({ type: 'direct.authed', sessionId: message.sessionId, ok: true }));
      if (message.type === 'rpc.request') socket.send(JSON.stringify({ type: 'rpc.response', requestId: message.requestId, sessionId: message.sessionId, ok: true, result: { direct: true }, durationMs: 1 }));
    });
  });

  const signaling = new WebSocketServer({ host: '127.0.0.1', port: 0 });
  await once(signaling, 'listening');
  const signalingPort = (signaling.address() as AddressInfo).port;
  const relayRequests: Array<Record<string, unknown>> = [];
  signaling.on('connection', (socket) => socket.on('message', (raw: Buffer) => {
    const message = JSON.parse(raw.toString()) as Record<string, any>;
    relayRequests.push(message);
    if (message.type === 'controller.hello') socket.send(JSON.stringify({ type: 'controller.authed', controllerId: message.controllerId, hasOwnerAccess: true, serverTime: Date.now() }));
    if (message.type === 'session.connect_owned') socket.send(JSON.stringify({ type: 'session.ready', requestId: message.requestId, sessionId: 'direct-session', device: DEVICE_FIXTURE, grantedScopes: [...ALL_SCOPES], directToken: 'one-time-direct-token', directEndpoints: [{ kind: 'ipv4_lan', host: '127.0.0.1', port: directPort, priority: 1 }] }));
    if (message.type === 'rpc.request') socket.send(JSON.stringify({ type: 'rpc.response', requestId: message.requestId, sessionId: message.sessionId, ok: true, result: { direct: false }, durationMs: 1 }));
  }));
  const client = new NexDeskClient({ serverUrl: `ws://127.0.0.1:${signalingPort}/ws`, connectTimeoutMs: 1_000, requestTimeoutMs: 1_000 });
  const transportChanges: string[] = [];
  client.on('transportChanged', (event) => transportChanges.push(event.transport));
  try {
    await client.connect();
    const session = await client.connectOwned('dev-1');
    const deadline = Date.now() + 2_000;
    while (client.getSession(session.sessionId)?.transport === 'relay' && Date.now() < deadline) await new Promise((resolve) => setTimeout(resolve, 10));
    assert.equal(client.getSession(session.sessionId)?.transport, 'direct-lan');
    assert.equal(client.getSession(session.sessionId)?.directEndpoint, `ws://127.0.0.1:${directPort}/direct`);
    assert.ok(typeof client.getSession(session.sessionId)?.directRttMs === 'number');
    const directResult = await client.rpc(session.sessionId, 'stream.status', {}, 'human:test');
    assert.equal((directResult as unknown as { direct: boolean }).direct, true);
    assert.equal(directRequests.some((message) => message.type === 'rpc.request'), true);
    assert.equal(relayRequests.some((message) => message.type === 'rpc.request'), false);
    const packet = Buffer.from('4e58563101000aa00578563412050000000000000165', 'hex');
    const binaryVideo = new Promise<[string, Buffer]>((resolve) => {
      const off = client.on('videoFrame', (...frame) => { off(); resolve(frame); });
    });
    directPeer!.send(packet);
    assert.deepEqual(await binaryVideo, [session.sessionId, packet]);
    await assert.rejects(client.rpc(session.sessionId, 'input.type', {text:'once'}, 'human:test'), {code: 'DIRECT_LOST'});
    assert.equal(relayRequests.filter(request => request.method === 'input.type').length, 0);
    const fallbackDeadline = Date.now() + 1_000;
    while (client.getSession(session.sessionId)?.transport !== 'relay' && Date.now() < fallbackDeadline) await new Promise((resolve) => setTimeout(resolve, 10));
    assert.equal(client.getSession(session.sessionId)?.transport, 'relay');
    assert.deepEqual(transportChanges, ['direct-lan', 'relay']);
    const restored = new Promise<void>(resolve => {
      const off = client.on('transportChanged', event => {
        if (event.transport === 'direct-lan') { off(); resolve(); }
      });
    });
    await restored;
    assert.equal(directRequests.filter(m => m.type === 'direct.auth').length, 2);
    assert.equal(client.getSession(session.sessionId)?.transport, 'direct-lan');
  } finally {
    await client.close();
    for (const socket of signaling.clients) socket.terminate();
    for (const socket of directServer.clients) socket.terminate();
    await Promise.all([
      new Promise<void>((resolve) => signaling.close(() => resolve())),
      new Promise<void>((resolve) => directServer.close(() => resolve())),
    ]);
  }
});

test('parseQuickConnectInput accepts formatted, compact and pasted Chinese invites', () => {
  const expected = { assistCode: '482-910-374', pin: '012345' };
  for (const input of [
    '482-910-374 012345',
    '482910374 / 012345',
    'NexDesk 识别码：482-910-374\n验证码：012345',
    'ＮｅｘＤｅｓｋ 识别码：４８２－９１０－３７４　验证码：０１２３４５',
    '验证码：012345，识别码：482 910 374',
  ]) {
    assert.deepEqual(parseQuickConnectInput(input), expected);
  }
  for (const input of ['482-910-374', '482910374012345', '482-910-374 0123457', '482-910-374 012345 123456']) {
    assert.equal(parseQuickConnectInput(input), null);
  }
});

test('gateway saves assist grants, lists and connects saved hosts, and removes local credentials', { timeout: 10_000 }, async () => {
  const directory = await fs.promises.mkdtemp(path.join(os.tmpdir(), 'nexdesk-gateway-trust-'));
  const previousDirectory = process.env.NEXDESK_CONFIG_DIR;
  process.env.NEXDESK_CONFIG_DIR = directory;
  const trustGrant = {
    trustId: 'trust-saved',
    trustToken: 'test-persistent-token',
    deviceId: DEVICE_FIXTURE.deviceId,
    deviceName: DEVICE_FIXTURE.name,
    hostname: DEVICE_FIXTURE.hostname,
    scopes: ['view_screen'],
    grantedAt: Date.now(),
  } satisfies TrustGrantPayload;
  const backend = await startMockServer(trustGrant);
  const serverUrl = 'ws://127.0.0.1:' + backend.port + '/ws';
  const gateway = await createLocalGateway({ config: { serverUrl }, port: 0, autoConnect: false });
  try {
    const request = (route: string, method = 'GET', body?: unknown) =>
      fetch(gateway.url + route, {
        method,
        ...(body === undefined ? {} : { headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) }),
      });
    assert.deepEqual(await (await request('/api/saved-hosts')).json(), { hosts: [] });
    const events = await request('/api/events');
    const reader = events.body!.getReader();
    try {
      const assist = await request('/api/connect/quick', 'POST', { text: '482-910-374 / 012345' });
      assert.equal(assist.status, 200);
      const assistSession = await assist.json() as { trusted: boolean };
      assert.equal(assistSession.trusted, true);
      let eventText = '';
      const decoder = new TextDecoder();
      while (!eventText.includes('"type":"trust.granted"')) {
        const { done, value } = await reader.read();
        assert.equal(done, false);
        eventText += decoder.decode(value, { stream: true });
      }
      assert.ok(eventText.includes('"trustId":"trust-saved"'));
    } finally {
      await reader.cancel();
    }
    const hello = backend.messages.find((message) => message.type === 'controller.hello');
    assert.equal(hello?.controllerId, loadConfig().controllerId);

    const { hosts } = await (await request('/api/saved-hosts')).json() as {
      hosts: Array<SavedHostRecord & { online: boolean; device: DeviceInfo }>;
    };
    assert.equal(hosts.length, 1);
    assert.equal(hosts[0].online, true);
    assert.equal(hosts[0].device.deviceId, DEVICE_FIXTURE.deviceId);
    assert.equal(hosts[0].trustId, trustGrant.trustId);
    assert.equal(Object.hasOwn(hosts[0], 'trustToken'), false);
    assert.equal(hosts[0].serverUrl, serverUrl);
    const grantEvent = new Promise<TrustGrantPayload>((resolve) => {
      gateway.client.on('trust.granted', resolve);
    });
    const trusted = await request('/api/connect/trusted', 'POST', { deviceId: DEVICE_FIXTURE.deviceId, scopes: [] });
    assert.equal(trusted.status, 200);
    const session = await trusted.json() as { trusted: boolean; grantedScopes: string[] };
    assert.equal(session.trusted, true);
    assert.deepEqual(session.grantedScopes, []);
    assert.deepEqual(await grantEvent, trustGrant);
    const connect = backend.messages.find((message) => message.type === 'session.connect_trusted');
    assert.equal(connect?.trustToken, trustGrant.trustToken);
    assert.deepEqual(await (await request('/api/saved-hosts/dev-1', 'DELETE')).json(), { ok: true, removed: true });
    assert.deepEqual(await (await request('/api/saved-hosts')).json(), { hosts: [] });
    assert.equal((await request('/api/connect/trusted', 'POST', { deviceId: DEVICE_FIXTURE.deviceId })).status, 404);
    const external = await fetch(gateway.url + '/api/saved-hosts', { headers: { Origin: 'https://example.test' } });
    assert.equal(external.status, 403);
  } finally {
    await gateway.close();
    await backend.close();
    if (previousDirectory === undefined) delete process.env.NEXDESK_CONFIG_DIR;
    else process.env.NEXDESK_CONFIG_DIR = previousDirectory;
    await fs.promises.rm(directory, { recursive: true, force: true });
  }
});

test('gateway forwards agent and mesh requests and reports unavailable loopback services', async () => {
  const daemon = createServer(async (request, response) => {
    const chunks: Buffer[] = [];
    for await (const chunk of request) chunks.push(Buffer.from(chunk));
    response.writeHead(202, { 'Content-Type': 'application/json' });
    response.end(JSON.stringify({ method: request.method, url: request.url, body: Buffer.concat(chunks).toString() }));
  });
  daemon.listen(0, '127.0.0.1');
  await once(daemon, 'listening');
  const port = (daemon.address() as AddressInfo).port;
  const previousAgent = process.env.NEXDESK_AGENT_API_PORT;
  const previousMesh = process.env.NEXDESK_MESH_API_PORT;
  process.env.NEXDESK_AGENT_API_PORT = String(port);
  process.env.NEXDESK_MESH_API_PORT = String(port);
  const gateway = await createLocalGateway({ port: 0, autoConnect: false });
  const closeDaemon = async () => {
    if (daemon.listening) await new Promise<void>((resolve) => daemon.close(() => resolve()));
  };
  try {
    const agent = await fetch(gateway.url + '/api/agent/status?full=1');
    assert.equal(agent.status, 202);
    const forwarded = await agent.json() as { url: string };
    assert.equal(forwarded.url, '/api/agent/status?full=1');
    const mesh = await fetch(gateway.url + '/api/mesh/rooms/join?auto=1', { method: 'POST', body: '{"code":"test"}' });
    assert.equal(mesh.status, 202);
    assert.deepEqual(await mesh.json(), { method: 'POST', url: '/rooms/join?auto=1', body: '{"code":"test"}' });
    for (const path of ['/remote/diagnostics', '/remote/diagnostics/fix']) {
      const body = path.endsWith('/fix') ? '{"fixId":"sync_agent_server"}' : '{}';
      const options = { method: 'POST', body };
      const remote = await fetch(gateway.url + '/api' + path, options);
      assert.equal(remote.status, 202);
      assert.deepEqual(await remote.json(), { ...options, url: path });
      assert.equal((await fetch(gateway.url + '/api' + path, {
        ...options, headers: { Origin: 'https://example.invalid' },
      })).status, 403);
    }
    await closeDaemon();
    const unavailable = await fetch(gateway.url + '/api/agent/status');
    assert.equal(unavailable.status, 503);
    const error = await unavailable.json() as { code: string };
    assert.equal(error.code, 'AGENT_UNAVAILABLE');
    assert.equal((await fetch(gateway.url + '/api/mesh/rooms/join')).status, 503);
    assert.equal((await fetch(gateway.url + '/api/mesh/status')).status, 200);
    assert.equal((await fetch(gateway.url + '/api/remote/diagnostics', { method: 'POST' })).status, 503);
  } finally {
    await gateway.close();
    await closeDaemon();
    if (previousAgent === undefined) delete process.env.NEXDESK_AGENT_API_PORT;
    else process.env.NEXDESK_AGENT_API_PORT = previousAgent;
    if (previousMesh === undefined) delete process.env.NEXDESK_MESH_API_PORT;
    else process.env.NEXDESK_MESH_API_PORT = previousMesh;
  }
});


test('local account endpoints persist credentials, reconnect the controller and rebind the Agent', async (t) => {
  const directory = await fs.promises.mkdtemp(path.join(os.tmpdir(), 'nexdesk-gateway-account-'));
  const keys = ['NEXDESK_CONFIG_DIR', 'NEXDESK_AGENT_API_PORT', 'NEXDESK_OWNER_TOKEN', 'NEXDESK_SERVER'] as const;
  const oldEnv = keys.map((key) => process.env[key]);
  const tokens = Array.from({ length: 2 }, () => 'nxa_' + crypto.randomBytes(32).toString('hex'));
  const account = { userId: crypto.randomUUID(), username: crypto.randomUUID(), displayName: 'Test account' };
  const password = crypto.randomUUID();
  const agentChanges: unknown[] = [];
  const authTokens: unknown[] = [];
  const accountRequests: Array<{ url?: string; token?: string; body: unknown }> = [];
  const upstream = createServer(async (request, response) => {
    const chunks: Buffer[] = [];
    for await (const chunk of request) chunks.push(Buffer.from(chunk));
    const body = chunks.length ? JSON.parse(Buffer.concat(chunks).toString()) : undefined;
    const reply = (status: number, data: object) => {
      response.writeHead(status, { 'content-type': 'application/json' });
      response.end(JSON.stringify(data));
    };
    if (request.url === '/api/agent/reconfigure') {
      agentChanges.push(body);
      reply(200, { ok: true });
      return;
    }
    accountRequests.push({ url: request.url, token: request.headers.authorization, body });
    switch (request.url) {
      case '/api/accounts/status':
        reply(200, { ok: true, hasAccounts: false, registrationOpen: true });
        break;
      case '/api/accounts/register':
        reply(201, { ok: true, account, token: tokens[0] });
        break;
      case '/api/accounts/login':
        if (body.password === password) reply(200, { ok: true, account, token: tokens[1] });
        else reply(401, { ok: false, error: 'Invalid credentials' });
        break;
      case '/api/accounts/logout':
        reply(200, { ok: true });
        break;
      default:
        reply(404, { ok: false });
    }
  });
  const wss = new WebSocketServer({ server: upstream });
  wss.on('connection', (socket) => {
    socket.on('message', (raw) => {
      const hello = JSON.parse(raw.toString());
      if (hello.type !== 'controller.hello') return;
      authTokens.push(hello.ownerToken);
      const owned = tokens.includes(hello.ownerToken);
      socket.send(JSON.stringify({
        type: owned ? 'controller.auth.ok' : 'controller.authed',
        controllerId: hello.controllerId, hasOwnerAccess: owned, ...(owned ? { account } : {}), serverTime: Date.now(),
      }));
    });
  });
  upstream.listen(0, '127.0.0.1');
  await once(upstream, 'listening');
  const port = (upstream.address() as AddressInfo).port;
  const serverUrl = 'ws://127.0.0.1:' + port + '/ws';
  process.env.NEXDESK_CONFIG_DIR = directory;
  process.env.NEXDESK_AGENT_API_PORT = String(port);
  process.env.NEXDESK_OWNER_TOKEN = crypto.randomUUID();
  delete process.env.NEXDESK_SERVER;
  const gateway = await createLocalGateway({ port: 0, autoConnect: false, config: { serverUrl }, logger: () => undefined });
  t.after(async () => {
    await gateway.close();
    wss.close();
    upstream.closeAllConnections();
    await new Promise<void>((resolve) => upstream.close(() => resolve()));
    for (const [index, key] of keys.entries()) {
      if (oldEnv[index] === undefined) delete process.env[key];
      else process.env[key] = oldEnv[index]!;
    }
    await fs.promises.rm(directory, { recursive: true, force: true });
  });
  const endpoint = gateway.url + '/api/account/';
  const credentials = { username: account.username, password };
  const post = (route: string, data?: object) => fetch(endpoint + route, {
    method: 'POST', headers: { 'content-type': 'application/json' }, body: data ? JSON.stringify(data) : undefined,
  });
  assert.equal((await fetch(endpoint + 'status', { headers: { origin: 'https://example.invalid' } })).status, 403);
  assert.deepEqual(await (await fetch(endpoint + 'status')).json(), { ok: true, hasAccounts: false, registrationOpen: true });
  assert.equal((await post('login', { ...credentials, password: crypto.randomUUID() })).status, 401);
  assert.deepEqual(agentChanges, []);
  assert.deepEqual(authTokens, []);

  const registration = await post('register', { ...credentials, displayName: account.displayName });
  assert.equal(registration.status, 201);
  const publicReply = await registration.json() as Record<string, unknown>;
  assert.deepEqual(publicReply.account, account);
  assert.equal(publicReply.token, undefined);
  assert.deepEqual(gateway.client.account, account);
  assert.deepEqual(loadConfig().account, account);
  assert.equal(loadConfig().ownerToken, tokens[0]);
  assert.equal((await post('login', credentials)).status, 200);
  assert.equal(loadConfig().ownerToken, tokens[1]);
  const status = await (await fetch(gateway.url + '/api/status')).json() as Record<string, unknown>;
  assert.deepEqual(status.account, account);

  assert.equal((await post('logout')).status, 200);
  assert.equal(accountRequests.at(-1)?.token, 'Bearer ' + tokens[1]);
  assert.deepEqual(authTokens, [tokens[0], tokens[1], undefined]);
  assert.deepEqual(agentChanges, [
    { mode: 'owned', ownerToken: tokens[0], serverUrl },
    { mode: 'owned', ownerToken: tokens[1], serverUrl },
    { mode: 'assist', ownerToken: null, serverUrl },
  ]);
  assert.equal(gateway.client.account, null);
  assert.equal(loadConfig().account, undefined);
  assert.equal(loadConfig().ownerToken, '');
  const saved = await fs.promises.readFile(path.join(directory, 'config.json'), 'utf8');
  assert.equal(saved.includes(password), false);
  assert.equal(tokens.some((token) => saved.includes(token)), false);

  assert.equal((await post('login', credentials)).status, 200);
  const switchTo = serverUrl + '?switched=1';
  const patch = (body: object, origin?: string) => fetch(gateway.url + '/api/config', {
    method: 'POST',
    headers: { 'content-type': 'application/json', ...(origin ? { Origin: origin } : {}) },
    body: JSON.stringify(body),
  });
  assert.equal((await patch({ serverUrl: switchTo }, 'https://example.invalid')).status, 403);
  assert.equal((await patch({ serverUrl: switchTo })).status, 200);
  assert.deepEqual(agentChanges.at(-1), { mode: 'assist', ownerToken: null, serverUrl: switchTo });
  assert.equal(loadConfig().serverUrl, switchTo);
  assert.equal(gateway.client.account, null);
  assert.equal(authTokens.at(-1), undefined);

  assert.equal((await patch({ ownerToken: tokens[0] })).status, 200);
  assert.deepEqual(agentChanges.at(-1), { mode: 'owned', ownerToken: tokens[0], serverUrl: switchTo });
  const updateCount = agentChanges.length;
  assert.equal((await patch({ controllerLabel: 'Updated controller' })).status, 200);
  assert.equal(agentChanges.length, updateCount);
});

test('route samples cover distinct paths and rotate the overflow list across retries', () => {
  const ipv6 = Array.from({length:14}, (_, n) => ({kind:'ipv6',host:'2001:db8::'+(n+1),port:18791}));
  const lan = {kind:'ipv4_lan',host:'192.168.1.25',port:18791};
  const mesh = {kind:'easytier',host:'10.0.1.8',port:18791};
  const candidates = [...ipv6, lan, mesh, mesh];
  const seen = new Set();
  for (let i = 0; i < ipv6.length; i++) {
    const selected = routeBatch(candidates, i);
    assert.equal(selected.length,6);
    assert.ok(selected.includes(lan));
    assert.ok(selected.includes(mesh));
    selected.forEach(e => seen.add(e.host));
  }
  assert.equal(seen.size,16);
  assert.deepEqual(routeBatch([],0),[]);
  assert.deepEqual(routeBatch([lan,lan],7),[lan]);
  const ideal = routeCost({rttMs:15, missed:0, mbps:50});
  assert.ok(ideal < routeCost({rttMs:5,missed:1,mbps:100}));
  assert.ok(ideal < routeCost({rttMs:6,missed:0,mbps:3}));
  assert.ok(ideal < routeCost({rttMs:80,missed:0,mbps:200}));
});

test('local latency endpoint limits itself to a selected active session and hides legacy probe details', {timeout: 15000}, async t => {
  const backend = await startMockServer();
  const serverUrl = 'ws://127.0.0.1:' + backend.port + '/ws';
  const gateway = await createLocalGateway({port:0,config:{serverUrl,controllerId:'latency-test',ownerToken:''},logger(){}});
  t.after(async () => { await gateway.close(); await backend.close(); });
  await gateway.client.connect();
  const base = gateway.url + '/api';
  const {gatewayId} = await (await fetch(base+'/status')).json() as {gatewayId:string};
  const post = (body:object, origin?:string) => fetch(base+'/latency', {method:'POST',
    headers:{'Content-Type':'application/json', ...(origin ? {origin} : {})},body:JSON.stringify(body)});
  const active = await gateway.client.connectOwned(DEVICE_FIXTURE.deviceId,['view_screen']);
  const selected = {gatewayId,sessionId:active.sessionId};
  assert.equal((await post({...selected,gatewayId:'other'})).status,409);
  assert.equal((await post({...selected,sessionId:'closed'})).status,409);
  assert.equal((await post(selected,'https://example.invalid')).status,403);
  const local = await post({gatewayId});
  assert.equal(local.status,200);
  assert.equal('remote' in (await local.json() as object),false);
  assert.equal(backend.messages.filter(x=>x.type==='rpc.request').length,0);
  const reply = await post(selected);
  assert.equal(reply.status,200);
  const body = await reply.text();
  assert.equal(body.includes('private-test-value'),false);
  assert.equal(body.includes(active.sessionId),false);
  assert.equal(body.includes('127.0.0.1'),false);
  const result = JSON.parse(body);
  assert.equal(result.method,'net.probe');
  assert.equal(result.route,'relay');
  assert.equal(result.signaling.received,7);
  assert.equal(result.remote.received,7);
  const actions=backend.messages.filter(x=>x.type==='rpc.request').map(x=>x.method);
  assert.deepEqual(actions,['net.ping',...Array(7).fill('net.probe')]);
  await gateway.client.disconnect(active.sessionId);
  const limited = await gateway.client.connectOwned(DEVICE_FIXTURE.deviceId,['file_transfer']);
  const restricted = await post({gatewayId,sessionId:limited.sessionId});
  assert.equal((await restricted.json() as {unavailable:string}).unavailable,'scope');
  assert.equal(backend.messages.filter(x=>x.type==='rpc.request').length,actions.length);
});
