import assert from 'node:assert/strict';
import type { ChildProcess } from 'node:child_process';
import { EventEmitter } from 'node:events';
import fs from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { PassThrough } from 'node:stream';
import test from 'node:test';

import type { NetworkEndpoint } from '@nexdesk/protocol';

import {
  NATIVE_STREAM_KEY_ENV,
  NativeStreamManager,
  resolveNativeHostExecutable,
  sanitizeNativeStreamEndpoints,
  type NativeStreamSpawn,
} from './native-stream.js';
import { RpcError } from './rpc.js';

interface SpawnCall {
  command: string;
  args: string[];
  env: NodeJS.ProcessEnv;
}

class FakeChild extends EventEmitter {
  pid = 4242;
  exitCode: number | null = null;
  signalCode: NodeJS.Signals | null = null;
  killed = false;
  killCalls = 0;
  stdout = new PassThrough();
  stderr = new PassThrough();
  stdin = new PassThrough();
  written = '';

  constructor(private readonly exitOnStop = false) {
    super();
    this.stdin.on('data', (chunk: Buffer) => {
      this.written += chunk.toString('utf8');
      if (this.exitOnStop && this.written.includes('stop')) {
        queueMicrotask(() => this.finish(0));
      }
    });
    this.stdin.on('error', () => undefined);
    this.stdout.on('error', () => undefined);
    this.stderr.on('error', () => undefined);
  }

  kill(): boolean {
    this.killed = true;
    this.killCalls += 1;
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

  ready(payload: Record<string, unknown>): void {
    this.stdout.write(JSON.stringify(payload) + '\n');
  }

  failWith(text: string, exitCode = 1): void {
    this.stderr.write(text);
    this.finish(exitCode);
  }
}

function fakeSpawn(
  factory: (call: SpawnCall, child: FakeChild) => void,
  options: { exitOnStop?: boolean } = {},
) {
  const calls: SpawnCall[] = [];
  const children: FakeChild[] = [];
  const spawnProcess: NativeStreamSpawn = (command, args, spawnOptions) => {
    const call: SpawnCall = { command, args: [...args], env: { ...spawnOptions.env } };
    calls.push(call);
    const child = new FakeChild(options.exitOnStop === true);
    children.push(child);
    if (factory) {
      // Run after the manager has attached its stdout/stderr/exit listeners.
      queueMicrotask(() => {
        child.emit('spawn');
        factory(call, child);
      });
    }
    return child as unknown as ChildProcess;
  };
  return { calls, children, spawnProcess };
}

function argValue(args: string[], name: string): string | undefined {
  const index = args.indexOf(name);
  return index >= 0 ? args[index + 1] : undefined;
}

test('resolveNativeHostExecutable follows env -> WinBridge sibling -> repo Release -> repo Debug', async () => {
  const root = await fs.mkdtemp(path.join(os.tmpdir(), 'nexdesk-host-resolve-'));
  try {
    const envDir = path.join(root, 'env');
    const bridgeDir = path.join(root, 'bridge');
    const repoRoot = path.join(root, 'repo');
    const releaseDir = path.join(repoRoot, 'native', 'NexDesk.Stream.Host', 'bin', 'Release', 'net6.0-windows');
    const debugDir = path.join(repoRoot, 'native', 'NexDesk.Stream.Host', 'bin', 'Debug', 'net6.0-windows');
    const envExe = path.join(envDir, 'NexDesk.Stream.Host.exe');
    const siblingExe = path.join(bridgeDir, 'NexDesk.Stream.Host.exe');
    const bridgeExe = path.join(bridgeDir, 'NexDesk.WinBridge.exe');
    const releaseExe = path.join(releaseDir, 'NexDesk.Stream.Host.exe');
    const debugExe = path.join(debugDir, 'NexDesk.Stream.Host.exe');
    for (const directory of [envDir, bridgeDir, releaseDir, debugDir]) {
      await fs.mkdir(directory, { recursive: true });
    }
    await fs.writeFile(envExe, '');
    await fs.writeFile(bridgeExe, '');
    await fs.writeFile(siblingExe, '');
    await fs.writeFile(releaseExe, '');
    await fs.writeFile(debugExe, '');

    // 1. NEXDESK_STREAM_HOST_PATH wins when it exists.
    assert.equal(
      resolveNativeHostExecutable({
        env: { NEXDESK_STREAM_HOST_PATH: envExe },
        repoRoot,
        bridgeExecutablePath: bridgeExe,
      }),
      envExe,
    );

    // 2. Otherwise the directory of the resolved NexDesk.WinBridge.exe is used.
    assert.equal(
      resolveNativeHostExecutable({ env: {}, repoRoot, bridgeExecutablePath: bridgeExe }),
      siblingExe,
    );
    // Stale env overrides fall through to the existing candidates.
    assert.equal(
      resolveNativeHostExecutable({
        env: { NEXDESK_STREAM_HOST_PATH: path.join(root, 'missing.exe') },
        repoRoot,
        bridgeExecutablePath: bridgeExe,
      }),
      siblingExe,
    );

    // 3. Repository Release build.
    await fs.rm(siblingExe);
    assert.equal(
      resolveNativeHostExecutable({ env: {}, repoRoot, bridgeExecutablePath: bridgeExe }),
      releaseExe,
    );

    // 4. Repository Debug build.
    await fs.rm(releaseExe);
    assert.equal(
      resolveNativeHostExecutable({ env: {}, repoRoot, bridgeExecutablePath: bridgeExe }),
      debugExe,
    );

    // 5. Nothing available.
    await fs.rm(debugExe);
    assert.equal(
      resolveNativeHostExecutable({ env: {}, repoRoot, bridgeExecutablePath: bridgeExe }),
      undefined,
    );
  } finally {
    await fs.rm(root, { recursive: true, force: true });
  }
});

test('sanitizeNativeStreamEndpoints drops relay/virtual adapters, rewrites port and sorts by priority', () => {
  const endpoints: NetworkEndpoint[] = [
    { kind: 'relay', host: 'relay.example.com', port: 443, priority: 999 },
    { kind: 'ipv4_lan', host: '172.25.0.1', port: 18791, priority: 80, interfaceName: 'vEthernet (WSL (Hyper-V firewall))' },
    { kind: 'ipv4_lan', host: '192.168.1.32', port: 18791, priority: 80, interfaceName: '以太网' },
    { kind: 'easytier', host: '10.126.126.2', port: 18791, priority: 70, interfaceName: 'NexDeskMesh' },
    { kind: 'ipv4_lan', host: '192.168.1.32', port: 18791, priority: 80, interfaceName: '重复' },
    { kind: 'ipv6', host: '2408:8207:aaaa:bbbb::1', port: 18791, priority: 100 },
    { kind: 'ipv4_lan', host: '169.254.10.20', port: 18791, priority: 50 },
    { kind: 'ipv4_lan', host: '192.168.1.99', port: 18791, priority: 60, interfaceName: 'Teredo Tunneling Pseudo-Interface' },
  ];
  const sanitized = sanitizeNativeStreamEndpoints(endpoints, 54321);
  assert.deepEqual(
    sanitized.map((endpoint) => [endpoint.kind, endpoint.host, endpoint.port]),
    [
      ['ipv6', '2408:8207:aaaa:bbbb::1', 54321],
      ['ipv4_lan', '192.168.1.32', 54321],
      ['easytier', '10.126.126.2', 54321],
    ],
  );
  assert.deepEqual(sanitizeNativeStreamEndpoints(undefined, 1234), []);
});

test('NativeStreamManager.start uses one-time keys via env only, applies defaults and scope-gated allow-input', async () => {
  const readyPayload = {
    ok: true,
    port: 45678,
    sessionId: 1,
    codec: 'h264', // Host fell back from requested HEVC.
    audio: 'pcm16',
    encryption: 'gcm',
    allowInput: true, // A host must never enable input when the controller requested read-only.
  };
  const { calls, children, spawnProcess } = fakeSpawn((_call, child) => {
    child.ready(readyPayload);
  }, { exitOnStop: true });
  const endpoints: NetworkEndpoint[] = [
    { kind: 'ipv4_lan', host: '192.168.1.32', port: 18791, priority: 80, interfaceName: '以太网' },
    { kind: 'easytier', host: '10.126.126.2', port: 18791, priority: 70 },
    { kind: 'ipv4_lan', host: '172.25.0.1', port: 18791, priority: 80, interfaceName: 'vEthernet (WSL)' },
  ];
  const manager = new NativeStreamManager({
    resolveExecutable: () => 'C:\\fake\\NexDesk.Stream.Host.exe',
    spawnProcess,
    env: { PATH: 'test-path' },
    getEndpoints: () => endpoints,
  });

  try {
    const first = await manager.start('session-a', {}, ['view_screen']);
    assert.equal(first.ok, true);
    assert.match(first.streamId, /^[0-9a-f-]{36}$/i);
    assert.equal(first.udpPort, 45678);
    assert.ok(Number.isInteger(first.udpSessionId) && first.udpSessionId >= 1 && first.udpSessionId <= 0xffff_ffff);
    assert.match(first.sessionKeyHex, /^[0-9a-f]{64}$/);
    assert.equal(first.codec, 'h264'); // actual codec from host ready JSON
    assert.equal(first.audio, 'pcm16');
    assert.equal(first.encryption, 'gcm');
    assert.equal(first.allowInput, false); // requested read-only wins over a host claiming input is enabled
    assert.deepEqual(first.endpoints, [
      { kind: 'ipv4_lan', host: '192.168.1.32', port: 45678, priority: 80, interfaceName: '以太网' },
      { kind: 'easytier', host: '10.126.126.2', port: 45678, priority: 70 },
    ]);
    assert.equal(calls.length, 1);
    const firstCall = calls[0]!;
    assert.equal(firstCall.command, 'C:\\fake\\NexDesk.Stream.Host.exe');
    // Key must never appear in argv; only the env var name is passed.
    assert.ok(!firstCall.args.join(' ').includes(first.sessionKeyHex));
    assert.ok(!firstCall.args.join(' ').match(/[0-9a-f]{64}/i));
    assert.equal(firstCall.env[NATIVE_STREAM_KEY_ENV], first.sessionKeyHex);
    assert.equal(firstCall.env['PATH'], 'test-path');
    assert.equal(argValue(firstCall.args, '--session-key-env'), NATIVE_STREAM_KEY_ENV);
    assert.equal(argValue(firstCall.args, '--port'), '0');
    assert.equal(argValue(firstCall.args, '--session-id'), String(first.udpSessionId));
    assert.equal(argValue(firstCall.args, '--display'), '0');
    assert.equal(argValue(firstCall.args, '--fps'), '60');
    assert.equal(argValue(firstCall.args, '--bitrate-kbps'), '12000');
    assert.equal(argValue(firstCall.args, '--codec'), 'hevc');
    assert.equal(argValue(firstCall.args, '--audio'), 'pcm16');
    assert.equal(argValue(firstCall.args, '--encryption'), 'gcm');
    assert.equal(argValue(firstCall.args, '--allow-input'), 'false');

    // Restarting the same session stops the old host and mints a brand-new key/session id.
    const { calls: calls2, children: children2, spawnProcess: spawn2 } = fakeSpawn((_call, child) => {
      child.ready({ ok: true, port: 50001, sessionId: 0, codec: 'h264', audio: 'adpcm', encryption: 'hmac', allowInput: true });
    }, { exitOnStop: true });
    const secondManager = new NativeStreamManager({
      resolveExecutable: () => 'C:\\fake\\NexDesk.Stream.Host.exe',
      spawnProcess: spawn2,
      getEndpoints: () => endpoints,
    });
    const second = await secondManager.start('session-a', {
      displayIndex: 2,
      fps: 120,
      bitrateKbps: 25000,
      codec: 'h264',
      audio: 'adpcm',
      encryption: 'hmac',
    }, ['view_screen', 'input_control']);
    assert.equal(second.udpPort, 50001);
    assert.equal(second.audio, 'adpcm');
    assert.equal(second.encryption, 'hmac');
    assert.notEqual(second.sessionKeyHex, first.sessionKeyHex);
    const secondCall = calls2[0]!;
    assert.equal(argValue(secondCall.args, '--display'), '2');
    assert.equal(argValue(secondCall.args, '--fps'), '120');
    assert.equal(argValue(secondCall.args, '--bitrate-kbps'), '25000');
    assert.equal(argValue(secondCall.args, '--codec'), 'h264');
    assert.equal(argValue(secondCall.args, '--audio'), 'adpcm');
    assert.equal(argValue(secondCall.args, '--encryption'), 'hmac');
    assert.equal(argValue(secondCall.args, '--allow-input'), 'true');
    await secondManager.stopAll();
    assert.equal(children2[0]!.written, 'stop\n');
    assert.equal(children2[0]!.exitCode, 0);

    // Requesting a replacement for the same session tears down the previous process first.
    const replacement = await manager.start('session-a', { fps: 30 }, ['view_screen']);
    assert.equal(children[0]!.written, 'stop\n');
    assert.equal(children[0]!.exitCode, 0);
    assert.equal(calls.length, 2);
    assert.equal(argValue(calls[1]!.args, '--fps'), '30');

    // Wrong streamId leaves the running host alone; matching streamId stops it gracefully.
    await manager.stop('session-a', 'not-the-stream-id');
    assert.equal(children[1]!.exitCode, null);
    await manager.stop('session-a', replacement.streamId);
    assert.equal(children[1]!.written, 'stop\n');
    assert.equal(children[1]!.exitCode, 0);
    assert.equal(manager.activeStreamIds().size, 0);
  } finally {
    await manager.stopAll();
  }
});

test('NativeStreamManager requires ai_automation for AI actors before enabling native stream input', async () => {
  let port = 47000;
  const { calls, children, spawnProcess } = fakeSpawn((call, child) => {
    child.ready({
      ok: true,
      port: ++port,
      sessionId: Number(argValue(call.args, '--session-id')),
      codec: argValue(call.args, '--codec') ?? 'hevc',
      audio: argValue(call.args, '--audio') ?? 'pcm16',
      encryption: argValue(call.args, '--encryption') ?? 'gcm',
      allowInput: argValue(call.args, '--allow-input') === 'true',
    });
  }, { exitOnStop: true });
  const manager = new NativeStreamManager({
    resolveExecutable: () => 'C:\\fake\\NexDesk.Stream.Host.exe',
    spawnProcess,
  });
  try {
    // AI actor with view_screen + input_control but WITHOUT ai_automation: forced read-only.
    const aiWithoutGate = await manager.start(
      'ai-session', {}, ['view_screen', 'input_control'], true,
    );
    assert.equal(aiWithoutGate.allowInput, false);
    assert.equal(argValue(calls[0]!.args, '--allow-input'), 'false');
    assert.equal(aiWithoutGate.endpoints.length, 0);

    // AI actor with ai_automation may enable out-of-band input.
    const aiWithGate = await manager.start(
      'ai-session', {}, ['view_screen', 'input_control', 'ai_automation'], true,
    );
    assert.equal(aiWithGate.allowInput, true);
    assert.equal(argValue(calls[1]!.args, '--allow-input'), 'true');
    assert.equal(children[0]!.exitCode, 0);

    // AI actor with input_control + ai_automation but missing view_screen is still denied earlier
    // by the RPC scope check; at the manager level view_screen alone never yields allowInput.
    const viewOnly = await manager.start('ai-view', {}, ['view_screen', 'ai_automation'], true);
    assert.equal(viewOnly.allowInput, false);
    assert.equal(argValue(calls[2]!.args, '--allow-input'), 'false');

    // Human actors (isAi=false) keep the pre-existing input_control behavior.
    const human = await manager.start('human-session', {}, ['view_screen', 'input_control'], false);
    assert.equal(human.allowInput, true);
    assert.equal(argValue(calls[3]!.args, '--allow-input'), 'true');
  } finally {
    await manager.stopAll();
  }
});

test('NativeStreamManager validates params and reports unavailable host without spawning', async () => {
  let spawnCount = 0;
  const manager = new NativeStreamManager({
    resolveExecutable: () => 'C:\\fake\\NexDesk.Stream.Host.exe',
    spawnProcess: () => {
      spawnCount += 1;
      return new FakeChild() as unknown as ChildProcess;
    },
  });
  for (const params of [
    { fps: 0 },
    { fps: 145 },
    { bitrateKbps: 100 },
    { bitrateKbps: 100_001 },
    { displayIndex: -1 },
    { codec: 'av1' as never },
    { audio: 'mp3' as never },
    { encryption: 'rot13' as never },
  ]) {
    await assert.rejects(
      manager.start('session-x', params, ['view_screen']),
      (error: unknown) => error instanceof RpcError && error.code === 'invalid_params',
    );
  }
  assert.equal(spawnCount, 0);

  const missing = new NativeStreamManager({ resolveExecutable: () => undefined });
  await assert.rejects(
    missing.start('session-x', {}, ['view_screen']),
    (error: unknown) => error instanceof RpcError && error.code === 'native_stream_unavailable',
  );
});

test('NativeStreamManager force-kills unresponsive hosts after grace and redacts key material from errors', async () => {
  // 1. Host ignores stdin "stop": manager waits the grace window, then terminates the tree.
  const unresponsive = fakeSpawn((_call, child) => {
    child.pid = 0; // Avoid spawning a real taskkill for a synthetic PID.
    child.ready({ ok: true, port: 41000, sessionId: 7, codec: 'hevc', audio: 'off', encryption: 'gcm', allowInput: false });
  });
  const manager = new NativeStreamManager({
    resolveExecutable: () => 'C:\\fake\\NexDesk.Stream.Host.exe',
    spawnProcess: unresponsive.spawnProcess,
    stopGraceMs: 60,
  });
  const started = await manager.start('session-b', {}, ['view_screen']);
  assert.equal(started.allowInput, false);
  const began = Date.now();
  await manager.stop('session-b');
  const elapsed = Date.now() - began;
  assert.ok(elapsed >= 50, `expected stop to wait for the grace window, got ${elapsed} ms`);
  assert.equal(unresponsive.children[0]!.written, 'stop\n');
  assert.ok(unresponsive.children[0]!.killCalls >= 1, 'expected forced kill after grace timeout');
  assert.equal(unresponsive.children[0]!.exitCode, null);
  assert.equal(unresponsive.children[0]!.signalCode, 'SIGTERM');

  // 2. A host that echoes the env key in stderr on crash must never leak it into the RPC error.
  let leakedKey = '';
  const crash = fakeSpawn((call, child) => {
    const key = String(call.env[NATIVE_STREAM_KEY_ENV] ?? '');
    leakedKey = key;
    assert.match(key, /^[0-9a-f]{64}$/);
    child.failWith(`fatal: illegal key ${key.toUpperCase()} in config\n`, 3);
  });
  const crashing = new NativeStreamManager({
    resolveExecutable: () => 'C:\\fake\\NexDesk.Stream.Host.exe',
    spawnProcess: crash.spawnProcess,
  });
  await assert.rejects(
    crashing.start('session-c', {}, ['view_screen']),
    (error: unknown) => {
      assert.ok(error instanceof RpcError);
      assert.equal(error.code, 'native_stream_failed');
      assert.ok(!error.message.toLowerCase().includes(leakedKey.toLowerCase()));
      assert.ok(!error.message.includes(leakedKey.slice(0, 16)));
      assert.match(error.message, /原生串流宿主/);
      return true;
    },
  );
  assert.equal(crashing.activeStreamIds().size, 0);
  assert.ok(crash.calls.every((call) => !call.args.join(' ').includes(leakedKey)));

  // 3. A malformed ready line fails and the half-started process is cleaned up.
  const malformed = fakeSpawn((_call, child) => {
    child.ready({ ok: true, port: -1, codec: 'h264', audio: 'pcm16', encryption: 'gcm' });
  });
  const bad = new NativeStreamManager({
    resolveExecutable: () => 'C:\\fake\\NexDesk.Stream.Host.exe',
    spawnProcess: malformed.spawnProcess,
    stopGraceMs: 30,
  });
  await assert.rejects(
    bad.start('session-d', {}, ['view_screen']),
    (error: unknown) => error instanceof RpcError && error.code === 'native_stream_failed',
  );
  assert.equal(malformed.children[0]!.written, 'stop\n');
  assert.ok(malformed.children[0]!.killCalls >= 1);
  assert.equal(bad.activeStreamIds().size, 0);
});

test('NativeStreamManager.stopAll serializes concurrent start/stop and leaves zero hosts behind', async () => {
  const { calls, children, spawnProcess } = fakeSpawn((call, child) => {
    const args = call.args;
    child.ready({
      ok: true,
      port: 42000 + calls.length,
      sessionId: 1,
      codec: argValue(args, '--codec') ?? 'h264',
      audio: argValue(args, '--audio') ?? 'pcm16',
      encryption: argValue(args, '--encryption') ?? 'gcm',
      allowInput: argValue(args, '--allow-input') === 'true',
    });
  }, { exitOnStop: true });
  const manager = new NativeStreamManager({
    resolveExecutable: () => 'C:\\fake\\NexDesk.Stream.Host.exe',
    spawnProcess,
  });
  const [a, b] = await Promise.all([
    manager.start('session-1', {}, ['view_screen']),
    manager.start('session-2', {}, ['view_screen', 'input_control']),
  ]);
  assert.notEqual(a.sessionKeyHex, b.sessionKeyHex);
  assert.equal(manager.activeStreamIds().size, 2);
  await manager.stopAll();
  assert.equal(manager.activeStreamIds().size, 0);
  assert.ok(children.every((child) => child.exitCode === 0 && child.written === 'stop\n'));
});
