import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { createHash, randomUUID } from 'node:crypto';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { createRequire } from 'node:module';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { createSignalingServer } from '../apps/signaling-server/dist/server.js';
import { createNexDeskAgent } from '../apps/agent/dist/agent.js';
import { DirectServer } from '../apps/agent/dist/direct-server.js';
import { NexDeskClient } from '../apps/cli-mcp/dist/client.js';
import { NXV1_HEADER_BYTES, readVideoHeader } from '../packages/protocol/dist/messages.js';

// Run from the repo with Node 22+ and FFmpeg (libx264) on PATH, using built dist files.
// Default: 505 seconds of fault stages. --quick: abbreviated preflight.
// Each run writes a unique, payload-free JSON report under release/goal-20261213.
const args = process.argv.slice(2);
assert(args.every(arg => arg === '--quick'), 'Usage: node scripts/network-soak.mjs [--quick]');
const quick = args.includes('--quick');
const loopback = '127.0.0.1';
const require = createRequire(new URL('../apps/agent/package.json', import.meta.url));
const { WebSocket, WebSocketServer } = require('ws');
const testDevice = 'network-soak-host';
const actor = 'human:network-soak';
const sentinel = 'synthetic-clipboard-write';
const fps = 15;
const width = 640;
const height = 360;
const clean = { delayMs: 0, jitterMs: 0, downBytesPerSecond: Infinity };
const jitter = { delayMs: 105, jitterMs: 70, downBytesPerSecond: 175_000 };
const limited = { delayMs: 100, jitterMs: 65, downBytesPerSecond: 45_000 };
const measures = values => {
  const sorted = [...values].sort((a, b) => a - b);
  const at = percentile => sorted.length ? sorted[Math.ceil(sorted.length * percentile) - 1] : null;
  return { n: sorted.length, p50: at(0.5), p95: at(0.95), max: at(1) };
};
const increment = (counts, key) => { counts[key] = (counts[key] ?? 0) + 1; };
const safeCode = error => /^[a-zA-Z][a-zA-Z0-9_]{0,39}$/.test(error?.code ?? '')
  ? error.code : error instanceof assert.AssertionError ? 'ASSERTION' : 'UNCLASSIFIED_ERROR';

function syntheticVideo() {
  const h264 = execFileSync('ffmpeg', [
    '-hide_banner', '-loglevel', 'error', '-f', 'lavfi', '-i', `testsrc2=size=${width}x${height}:rate=${fps}`,
    '-frames:v', String(fps * 2), '-an', '-c:v', 'libx264', '-preset', 'ultrafast', '-tune', 'zerolatency',
    '-threads', '2', '-b:v', '800k', '-minrate', '800k', '-maxrate', '800k', '-bufsize', '800k',
    '-x264-params', 'aud=1:keyint=15:min-keyint=15:scenecut=0:nal-hrd=cbr:repeat-headers=1',
    '-f', 'h264', 'pipe:1',
  ], { maxBuffer: 4 * 1024 * 1024, timeout: 15_000, windowsHide: true, stdio: ['ignore', 'pipe', 'pipe'] });
  const boundaries = [];
  const idrs = [];
  for (let index = 2; index + 1 < h264.length; index++) {
    if (h264[index - 2] !== 0 || h264[index - 1] !== 0 || h264[index] !== 1) continue;
    const type = h264[index + 1] & 31;
    if (type === 9) boundaries.push(index - (h264[index - 3] === 0 ? 3 : 2));
    if (type === 5) idrs.push(index);
  }
  assert.equal(boundaries.length, fps * 2);
  return boundaries.map((start, index) => {
    const end = boundaries[index + 1] ?? h264.length;
    return { payload: h264.subarray(start, end), keyFrame: idrs.some(idr => idr >= start && idr < end) };
  });
}

function testBridge(frames, stamp, onFrame) {
  let clipboard = '';
  const writes = new Map();
  return {
    writes,
    startStatusBar: () => ({ close() {}, updateActivity() {} }),
    async clipboardGet() { return clipboard; },
    async clipboardSet(text) {
      clipboard = text;
      writes.set(text, (writes.get(text) ?? 0) + 1);
    },
    startVideo({ streamId }, send) {
      let index = 0;
      let finish;
      const closed = new Promise(resolve => { finish = resolve; });
      const timer = setInterval(() => {
        const { payload, keyFrame } = frames[index++ % frames.length];
        const header = Buffer.alloc(NXV1_HEADER_BYTES);
        header.write('NXV1');
        header[4] = Number(keyFrame);
        header.writeUInt16LE(width, 5);
        header.writeUInt16LE(height, 7);
        header.writeUInt32LE(stamp(), 9);
        header.writeUInt32LE(payload.length, 13);
        onFrame(payload.length);
        send(Buffer.concat([header, payload]));
      }, 1000 / fps);
      return {
        ready: Promise.resolve({ ok: true, streamId, codec: 'h264', encoder: 'synthetic', width, height, fps }),
        closed,
        keyframe() { index = 0; return true; },
        stop() { clearInterval(timer); finish(); },
      };
    },
  };
}

function wsUrl(port, resource) {
  assert(Number.isInteger(port) && port > 0 && port <= 65535, 'Invalid test port');
  return `ws://${loopback}:${port}${resource}`;
}

async function makeProxy(name, upstream, stamp, event, transform = data => data) {
  const server = new WebSocketServer({ host: loopback, port: 0, autoPong: false, perMessageDeflate: false });
  const pairs = new Set();
  let mode = 'pass';
  let profile = clean;
  let observe = () => true;
  // Seeded jitter is reproducible for any given sequence of in-order messages per proxy.
  let seed = 71;
  const random = () => ((seed = (Math.imul(seed, 1664525) + 1013904223) >>> 0) / 2 ** 32);
  server.on('connection', (down, request) => {
    down.on('error', () => {});
    if (mode !== 'pass' || !['/ws', '/direct'].includes(request.url)) {
      down.terminate();
      return;
    }
    const url = new URL(upstream());
    assert(url.protocol === 'ws:' && url.hostname === loopback && url.pathname === request.url);
    const up = new WebSocket(url, { autoPong: false, perMessageDeflate: false, handshakeTimeout: 1000 });
    const sockets = { up, down };
    const pair = { sockets, firstClose: null, stopReason: null, authenticated: false, timers: new Set() };
    // Track one request per direction and sequence until its matching pong
    // reaches the origin. Cutting a queued ping OR its pong loses that exchange.
    pair.unanswered = { up:new Set(), down:new Set() };
    pairs.add(pair);
    const pendingUntil = { up: 0, down: 0 };
    function clearQueue() {
      for (const timer of pair.timers) clearTimeout(timer);
      pair.timers.clear();
      pendingUntil.up = pendingUntil.down = 0;
    }
    pair.clearQueue = clearQueue;
    pair.stop = reason => {
      pair.stopReason = reason;
      clearQueue();
      down.terminate();
      up.terminate();
    };
    function closed(side, code) {
      if (pair.firstClose) return;
      const other = sockets[side === 'up' ? 'down' : 'up'];
      const atMs = stamp();
      const graceful = code !== 1006 && !pair.stopReason && mode === 'pass';
      const finalize = () => {
        if (pair.firstClose) return;
        pair.firstClose = { atMs, side, origin: pair.stopReason ?? 'peer', code };
        pairs.delete(pair);
        clearQueue();
        if (graceful && other.readyState === WebSocket.OPEN) {
          if (code === 1005) other.close();
          else other.close(code);
        } else other.terminate();
        if (pair.authenticated || name !== 'direct') event('proxy-close', { link: name, ...pair.firstClose });
      };
      if (!graceful) { finalize(); return; }
      // A route probe sends the reply immediately before closing. Drain preceding frames first.
      const direction = side === 'up' ? 'down' : 'up';
      const timer = setTimeout(finalize, Math.max(1, Math.ceil(pendingUntil[direction] - performance.now()) + 5));
      pair.timers.add(timer);
    }
    up.on('error', () => {});
    up.once('close', code => closed('up', code));
    down.once('close', code => closed('down', code));
    function pipe(target, direction, kind, data, binary) {
      const payload = Buffer.isBuffer(data) ? data : Buffer.from(data);
      const isData = kind === 'message';
      const sequence = !isData && /^nx:\d+$/.test(payload.toString()) ? payload.toString() : null;
      if (kind === 'ping' && sequence) pair.unanswered[direction].add(sequence);
      if (mode !== 'pass') {
        observe({ name, direction, kind, status: 'silent-drop', bytes: payload.length });
        return;
      }
      let message;
      if (isData && !binary) {
        message = JSON.parse(payload.toString());
        if (message.type === 'direct.authed' && message.ok) pair.authenticated = true;
      }
      if (!observe({ name, direction, kind, message, pair })) return;
      const body = message && direction === 'up' ? transform(payload, message) : payload;
      // Serialize payload bytes at the configured rate and preserve WebSocket order.
      const now = performance.now();
      const latency = profile.delayMs + (2 * random() - 1) * profile.jitterMs;
      const bytes = body.length;
      const finish = Math.max(now + latency, pendingUntil[direction]) +
        (direction === 'down' ? 1000 * bytes / profile.downBytesPerSecond : 0);
      // Leave route-measurement replies and RPCs intact. Shed video from an overloaded queue.
      if (binary && (name !== 'direct' || pair.authenticated) && finish - now > 450) {
        observe({ name, direction, kind, status: 'queue-drop', bytes });
        return;
      }
      pendingUntil[direction] = finish;
      const forward = () => {
        if (target.readyState !== WebSocket.OPEN || pair.firstClose) return;
        if (isData) target.send(body, { binary });
        else target[kind](body);
        if (kind === 'pong' && sequence) pair.unanswered[direction === 'up' ? 'down' : 'up'].delete(sequence);
        observe({ name, direction, kind, status: 'forward', bytes, binary,
          video: binary && (name !== 'direct' || pair.authenticated) });
      };
      const timer = setTimeout(() => {
        pair.timers.delete(timer);
        if (target.readyState === WebSocket.CONNECTING) {
          target.once('open', () => { if (mode === 'pass') forward(); });
        } else if (mode === 'pass') forward();
      }, Math.max(0, Math.ceil(finish - now)));
      pair.timers.add(timer);
    }
    for (const kind of ['message', 'ping', 'pong']) {
      down.on(kind, (data, binary) => pipe(up, 'up', kind, data, binary));
      up.on(kind, (data, binary) => pipe(down, 'down', kind, data, binary));
    }
  });
  await new Promise((resolve, reject) => {
    server.once('listening', resolve);
    server.once('error', reject);
  });
  const { port } = server.address();
  return {
    name,
    port,
    setObserver(callback) { observe = callback; },
    setProfile(next) { profile = next; },
    open() { mode = 'pass'; },
    cut() { mode = 'off'; for (const pair of pairs) pair.stop('injected-cut'); },
    settled() {
      const active = [...pairs].find(pair => name !== 'direct' || pair.authenticated);
      return !!active && !active.unanswered.up.size && !active.unanswered.down.size;
    },
    blackhole() {
      mode = 'silent';
      for (const pair of pairs) pair.clearQueue();
      return [...pairs].find(pair => name !== 'direct' || pair.authenticated);
    },
    async close() {
      for (const pair of pairs) pair.stop('teardown');
      await new Promise(resolve => server.close(resolve));
    },
  };
}

async function main() {
  const startedAt = new Date().toISOString();
  const zero = performance.now();
  const stamp = () => Math.round(performance.now() - zero);
  const outputDir = new URL('../release/goal-20261213/', import.meta.url);
  const outputName = `network-soak-${quick ? 'quick' : 'full'}-${startedAt.replace(/[:.]/g, '-')}.json`;
  const report = {
    schemaVersion: 1, startedAt, quick, completed: false, passed: false, surface: 'localhost WebSocket TCP and signaling relay',
    excluded: ['real screen capture', 'OS input and clipboard', 'RTC/STUN', 'WAN or second host', 'UI/decoder and installation'],
    builds: {}, video: {}, stages: [], events: [], checks: [], failures: [],
  };
  let latestStage;
  let activeSession;
  let stablyConnected;
  let loseAck;
  let client;
  let agent;
  let signaling;
  let dataDir;
  let pingTimer;
  const pending = new Set();
  const proxies = [];
  const originalBind = DirectServer.prototype.bind;
  const event = (kind, fields = {}) => report.events.push({ atMs: stamp(), kind, ...fields });
  const check = (name, passed, details = {}) => {
    report.checks.push({ name, passed: Boolean(passed), ...details });
    if (!passed) report.failures.push({ stage: latestStage?.name ?? 'setup', atMs: stamp(), check: name });
    return passed;
  };
  const waitFor = async (condition, timeoutMs) => {
    const deadline = performance.now() + timeoutMs;
    while (!condition() && performance.now() < deadline) await sleep(40);
    return Boolean(condition());
  };
  const transition = (name, transport, afterMs) => report.events.find(entry =>
    entry.kind === 'transport' && entry.stage === name && entry.transport === transport && entry.atMs >= afterMs);
  const transport = () => activeSession?.transport ?? 'none';
  const steady = new Set(['baseline','latency-jitter','bandwidth-cap','final-load']);
  let draining = false;
  const stage = async (name, seconds, profile, action = async () => {}) => {
    const record = { name, atMs: stamp(), plannedMs: seconds * 1000, profile: {
      ...profile, downBytesPerSecond: Number.isFinite(profile.downBytesPerSecond) ? profile.downBytesPerSecond : null,
    }, rpc: { okByTransport: {}, failures: [], latencySamples: [] },
    video: { generated: 0, generatedBytes: 0, receivedByTransport: {}, receivedBytes: 0, ages: [], maxGapMs: 0 },
    proxy: {} };
    latestStage = record;
    report.stages.push(record);
    for (const proxy of proxies.slice(0, 2)) proxy.setProfile(profile);
    console.log(`[soak +${record.atMs}ms] ${name} (${seconds}s)`);
    try {
      await action(record);
    } catch (error) {
      report.failures.push({ stage: name, atMs: stamp(), code: safeCode(error) });
    }
    await sleep(Math.max(0, record.atMs + record.plannedMs - stamp()));
    if (steady.has(name)) {
      // Keep this profile active until the last scheduled operation settles.
      // Otherwise the next deliberate cut can kill a read issued in this phase.
      // No failed operation is retried, removed or counted in a different phase.
      draining = true;
      const started = stamp();
      record.inFlightAtBoundary = pending.size;
      await Promise.allSettled([...pending]);
      record.drainMs = stamp() - started;
      draining = false;
    }
    record.endMs = stamp();
  };
  function observe(frame) {
    if (!latestStage) return true;
    if (frame.status) {
      const key = [frame.name, frame.direction, frame.status, frame.video ? 'video' : frame.kind].join('.');
      const counters = latestStage.proxy[key] ??= { count: 0, bytes: 0 };
      counters.count++;
      counters.bytes += frame.bytes;
      return true;
    }
    const { message, pair, name, direction } = frame;
    if (loseAck && message?.type === 'rpc.request' && message.method === 'clipboard.set' && message.params?.text === sentinel) {
      if (name !== 'agent') increment(loseAck.requests, name);
      if (name === 'direct') loseAck.requestId ??= message.requestId;
    }
    if (loseAck?.requestId && name === 'direct' && direction === 'down' &&
        message?.type === 'rpc.response' && message.requestId === loseAck.requestId) {
      loseAck.discardedAckCount++;
      loseAck.remoteAckOk = message.ok === true;
      loseAck.ackDroppedAtMs = stamp();
      proxies[0].cut();
      return false;
    }
    return true;
  }
  const rpc = (method, params = {}, timeout = 2500) =>
    client.rpc(activeSession.sessionId, method, params, actor, timeout);
  let rpcNumber = 0;
  function interact() {
    const record = latestStage;
    if (draining || !record || !activeSession || !stablyConnected) return;
    const begun = stamp();
    const routeAtSend = transport();
    const method = ++rpcNumber % 5 === 0 ? 'clipboard.get' : 'net.ping';
    const operation = rpc(method).then(result => {
      assert(method === 'net.ping' ? result?.ok === true : typeof result?.text === 'string');
      increment(record.rpc.okByTransport, routeAtSend);
      record.rpc.latencySamples.push(stamp() - begun);
    }).catch(error => {
      record.rpc.failures.push({ atMs: begun, tookMs: stamp() - begun, method, routeAtSend, code: safeCode(error) });
    }).finally(() => pending.delete(operation));
    pending.add(operation);
  }
  async function startSession() {
    await client.connect();
    activeSession = await client.connectOwned(testDevice, ['view_screen', 'input_control']);
    stablyConnected = true;
    const video = await rpc('video.start', { streamId: randomUUID(), fps, maxWidth: width }, 5000);
    assert(video.ok === true);
  }
  async function restoreDirect(proxy, name) {
    const openedAt = stamp();
    proxy.open();
    const upgraded = await waitFor(() => transport() === 'direct-lan', 36_000);
    const restoredAt = stamp();
    const verified = upgraded && await rpc('net.ping').then(result => result.ok, () => false);
    check(name, upgraded && verified, { upgraded, rpcOk: verified, recoveryMs: upgraded ? restoredAt - openedAt : null });
  }
  async function silence(proxy, name, holdMs) {
    // Begin between heartbeats, never while the jitter proxy still holds a
    // pre-fault ping or pong. Keep the full fault duration and its original limits.
    const settled = await waitFor(() => proxy.settled(), 1250);
    const start = stamp();
    const pair = proxy.blackhole();
    check(`${name}: no pre-fault probe in flight`, settled && !!pair &&
      !pair.unanswered.up.size && !pair.unanswered.down.size);
    check(`${name}: established socket`, pair != null);
    await sleep(1000);
    const stillOpen = pair && Object.values(pair.sockets).every(socket => socket.readyState === WebSocket.OPEN);
    check(`${name}: proxy left both sockets open`, stillOpen);
    await sleep(Math.max(0, start + holdMs - stamp()));
    const close = pair?.firstClose;
    const detectionMs = close ? close.atMs - start : null;
    const droppedPings = Object.fromEntries(['up', 'down'].map(direction =>
      [direction, latestStage.proxy[`${proxy.name}.${direction}.silent-drop.ping`]?.count ?? 0]));
    // TCP direct uses a 1.25 s interval and signaling uses 4 s. Require actual
    // missed probes in both cases, and fail if a direct outage lasts over 6 s.
    const unanswered = {up:pair?.unanswered.up.size ?? 0,down:pair?.unanswered.down.size ?? 0};
    const minMs = proxy.name === 'direct' ? 3000 : 8000;
    const maxMs = proxy.name === 'direct' ? 6000 : 20000;
    check(`${name}: heartbeat detected silent loss`, close?.origin === 'peer' && close.code === 1006 &&
      detectionMs >= minMs && detectionMs <= maxMs && Math.max(...Object.values(droppedPings)) >= 3 &&
      Math.max(...Object.values(unanswered)) >= 3,
      { detectionMs, minMs, maxMs, droppedPings, unanswered, closeCode: close?.code ?? null,
        firstClosedSide: close?.side ?? null, firstCloseOrigin: close?.origin ?? null });
    return start;
  }
  try {
    for (const [key, relative] of Object.entries({
      agent: '../apps/agent/dist/agent.js', direct: '../apps/agent/dist/direct-server.js',
      client: '../apps/cli-mcp/dist/client.js', signaling: '../apps/signaling-server/dist/server.js',
      protocol: '../packages/protocol/dist/index.js', heartbeat: '../packages/protocol/dist/heartbeat.js',
      harness: './network-soak.mjs',
    })) {
      const bytes = await readFile(new URL(relative, import.meta.url));
      report.builds[key] = createHash('sha256').update(bytes).digest('hex');
    }
    const frames = syntheticVideo();
    const frameHashes = new Set(frames.map(frame => createHash('sha256').update(frame.payload).digest('hex')));
    report.video = { codec: 'H.264', source: 'FFmpeg testsrc2', fps, width, height, loopFrames: frames.length,
      loopBytes: frames.reduce((sum, frame) => sum + frame.payload.length, 0) };
    const bridge = testBridge(frames, stamp, bytes => {
      if (!latestStage) return;
      latestStage.video.generated++;
      latestStage.video.generatedBytes += bytes;
    });
    dataDir = await mkdtemp(path.join(tmpdir(), 'nexdesk-network-soak-'));
    process.env.NEXDESK_RTC = '0';
    process.env.NEXDESK_STUN = '';
    process.env.NEXDESK_CONFIG_DIR = path.join(dataDir, 'controller');
    const ownerToken = randomUUID();
    signaling = createSignalingServer({ host: loopback, port: 0, ownerToken, dataDir: path.join(dataDir, 'signaling') });
    const { port: signalingPort } = await signaling.start();
    const direct = await makeProxy('direct', () => wsUrl(agent.directPort, '/direct'), stamp, event);
    proxies.push(direct);
    const controllerLink = await makeProxy('controller', () => wsUrl(signalingPort, '/ws'), stamp, event);
    proxies.push(controllerLink);
    const agentLink = await makeProxy('agent', () => wsUrl(signalingPort, '/ws'), stamp, event, (payload, frame) => {
      if (!['agent.register', 'agent.heartbeat'].includes(frame.type)) return payload;
      const sanitized = { ...frame, endpoints: [{ kind: 'ipv4_lan', host: loopback, port: direct.port, priority: 0 }] };
      delete sanitized.macAddresses;
      if (frame.type === 'agent.register') {
        sanitized.hostname = testDevice;
        sanitized.directControlPort = direct.port;
      }
      return Buffer.from(JSON.stringify(sanitized));
    });
    proxies.push(agentLink);
    proxies.forEach(proxy => proxy.setObserver(observe));
    // Keep the real direct server, but narrow its wildcard bind inside this test process.
    DirectServer.prototype.bind = function (port) { return originalBind.call(this, port, loopback); };
    agent = createNexDeskAgent({ mode: 'owned', deviceId: testDevice, deviceName: testDevice, ownerToken, bridge,
      serverUrl: wsUrl(agentLink.port, '/ws'), dataDir: path.join(dataDir, 'agent'),
      allowAssistCode: false, directPort: 0, localApiPort: 0 });
    client = new NexDeskClient({ serverUrl: wsUrl(controllerLink.port, '/ws'), ownerToken,
      controllerId: 'network-soak-controller', requestTimeoutMs: 5000, connectTimeoutMs: 3500, disableDirectTcp: false });
    client.on('transportChanged', change => event('transport', {
      stage: latestStage?.name ?? 'setup', transport: change.transport, rttMs: change.directRttMs ?? null,
    }));
    client.on('disconnected', ({ code }) => { stablyConnected = false; event('controller-disconnected', { closeCode: code }); });
    client.on('sessionClosed', () => { stablyConnected = false; event('session-closed'); });
    client.on('videoFrame', (sessionId, packet) => {
      if (!latestStage || activeSession?.sessionId !== sessionId) return;
      const header = readVideoHeader(packet);
      if (!header || packet.length !== NXV1_HEADER_BYTES + header.payloadLen || header.width !== width || header.height !== height ||
          !frameHashes.has(createHash('sha256').update(packet.subarray(NXV1_HEADER_BYTES)).digest('hex'))) {
        increment(latestStage.video, 'invalid');
        return;
      }
      const video = latestStage.video;
      const now = stamp();
      increment(video.receivedByTransport, transport());
      video.receivedBytes += header.payloadLen;
      video.ages.push(now - header.timestampMs);
      if (video.lastMs !== undefined) video.maxGapMs = Math.max(video.maxGapMs, now - video.lastMs);
      video.lastMs = now;
    });
    await agent.start();
    assert(await waitFor(() => agent.getStatus().online, 6000), 'Agent registration');
    await startSession();
    assert(await waitFor(() => transport() === 'direct-lan', 6000), 'Initial direct transport');
    pingTimer = setInterval(interact, 420);
    report.stageRunStartedAtMs = stamp();

    await stage('baseline', quick ? 3 : 20, clean);
    await stage('latency-jitter', quick ? 4 : 102, jitter);
    await stage('bandwidth-cap', quick ? 7 : 115, limited);
    await stage('abrupt-direct-cut', quick ? 4 : 15, jitter, async record => {
      direct.cut();
      const fellBack = await waitFor(() => transport() === 'relay', 5000);
      const change = transition(record.name, 'relay', record.atMs);
      check('abrupt: direct to relay', fellBack && change, { recoveryMs: change ? change.atMs - record.atMs : null });
    });
    await stage('return-to-direct', quick ? 10 : 42, jitter, () => restoreDirect(direct, 'abrupt: relay to direct'));
    await stage('lost-write-ack', quick ? 7 : 22, jitter, async () => {
      loseAck = { requests: {}, discardedAckCount: 0, remoteAckOk: false };
      let result = 'UNEXPECTED_SUCCESS';
      await rpc('clipboard.set', { text: sentinel }).catch(error => { result = safeCode(error); });
      await sleep(1500);
      const clipboard = await rpc('clipboard.get').catch(() => null);
      const effects = bridge.writes.get(sentinel) ?? 0;
      const { requests, discardedAckCount, remoteAckOk, ackDroppedAtMs } = loseAck;
      check('write: successful remote effect with lost acknowledgement and no replay',
        discardedAckCount === 1 && remoteAckOk && result === 'DIRECT_LOST' && effects === 1 &&
        requests.direct === 1 && !requests.controller && clipboard?.text === sentinel,
        { discardedAckCount, remoteAckOk, result, effects, requests, ackDroppedAtMs, remoteReadbackMatched: clipboard?.text === sentinel });
      await restoreDirect(direct, 'lost ack: relay to direct');
    });
    await stage('silent-direct-drop', 24, jitter, async record => {
      const start = await silence(direct, 'silent direct', 23_000);
      const change = transition(record.name, 'relay', start);
      check('silent direct: fallback while blackholed', transport() === 'relay' && change,
        { recoveryMs: change ? change.atMs - start : null });
    });
    await stage('silent-direct-return', quick ? 13 : 55, jitter, () => restoreDirect(direct, 'silent direct: relay to direct'));
    if (!quick) {
      await stage('silent-controller-signaling', 25, clean, async () => {
        await silence(controllerLink, 'silent controller signaling', 23_000);
        check('controller signaling: client observed disconnect', !client.connected && !stablyConnected);
      });
      await stage('controller-signaling-return', 13, clean, async () => {
        const start = stamp();
        controllerLink.open();
        await startSession();
        check('controller signaling: new session and auto direct upgrade',
          await waitFor(() => transport() === 'direct-lan', 8000), { recoveryMs: stamp() - start });
      });
      await stage('silent-agent-signaling', 25, clean, async () => {
        await silence(agentLink, 'silent agent signaling', 23_000);
        check('agent signaling: observed offline', !agent.getStatus().online);
      });
      await stage('agent-signaling-return', 28, jitter, async () => {
        const start = stamp();
        agentLink.open();
        const online = await waitFor(() => agent.getStatus().online, 20_000);
        check('agent signaling: automatic re-registration', online, { recoveryMs: stamp() - start });
        if (online) {
          await startSession();
          check('agent signaling: new session and auto direct upgrade', await waitFor(() => transport() === 'direct-lan', 6000));
        }
      });
      await stage('final-load', 19, jitter);
    }
    report.stageRunElapsedMs = stamp() - report.stageRunStartedAtMs;
    clearInterval(pingTimer);
    await Promise.allSettled(pending);
    const finalWriteEffects = bridge.writes.get(sentinel) ?? 0;
    check('write: exactly one effect through end of run',
      finalWriteEffects === 1 && loseAck?.requests.direct === 1 && !loseAck.requests.controller,
      { effects: finalWriteEffects, requests: loseAck?.requests ?? {} });
    const find = name => report.stages.find(entry => entry.name === name);
    for (const [name, route] of [
      ['baseline', 'direct-lan'], ['latency-jitter', 'direct-lan'], ['bandwidth-cap', 'direct-lan'],
      ['abrupt-direct-cut', 'relay'], ['return-to-direct', 'direct-lan'], ['lost-write-ack', 'relay'],
      ['silent-direct-drop', 'relay'], ['silent-direct-return', 'direct-lan'],
      ...(!quick ? [['controller-signaling-return', 'direct-lan'], ['agent-signaling-return', 'direct-lan'], ['final-load', 'direct-lan']] : []),
    ]) {
      const record = find(name);
      const frames = record.video.receivedByTransport[route] ?? 0;
      const rpcOk = record.rpc.okByTransport[route] ?? 0;
      check(`${name}: recurring RPC and synthetic video on ${route}`, frames >= 2 && rpcOk >= 2 && !record.video.invalid, { frames, rpcOk });
    }
    for (const name of ['baseline', 'latency-jitter', 'bandwidth-cap', ...(!quick ? ['final-load'] : [])]) {
      const record = find(name);
      const rpcFailures = record.rpc.failures.length;
      check(name + ': full steady duration before draining', record.endMs - record.atMs - record.drainMs >= record.plannedMs - 10,
        {plannedMs:record.plannedMs,inFlight:record.inFlightAtBoundary,drainMs:record.drainMs});
      check(`${name}: RPCs complete under steady conditions`, rpcFailures === 0, { rpcFailures });
    }
    const cap = find('bandwidth-cap');
    const observed = cap.proxy['direct.down.forward.video']?.bytes ?? 0;
    const shed = cap.proxy['direct.down.queue-drop.message']?.count ?? 0;
    const observedDownBytesPerSecond = Math.round(1000 * observed / (cap.endMs - cap.atMs));
    check('bandwidth: cap enforced with queued video dropped', observed > 0 && shed > 0 &&
      observedDownBytesPerSecond <= limited.downBytesPerSecond * 1.05, { observedDownBytesPerSecond, droppedMessages: shed });
    check('jitter: median RPC slower than baseline', measures(find('latency-jitter').rpc.latencySamples).p50 >
      measures(find('baseline').rpc.latencySamples).p50 + 70);
    if (!quick) check('soak: at least eight minutes of fault stages', report.stageRunElapsedMs >= 480_000);
    report.completed = true;
  } catch (error) {
    report.failures.push({ stage: latestStage?.name ?? 'setup', atMs: stamp(), code: safeCode(error) });
    console.error('[soak] stopped:', error.message);
  } finally {
    clearInterval(pingTimer);
    await Promise.allSettled(pending);
    for (const [resource, close] of [
      ['client', () => client?.close()], ['agent', () => agent?.stop()],
      ['proxies', () => Promise.all(proxies.map(proxy => proxy.close()))], ['signaling', () => signaling?.stop()],
      ['scratch', () => {
        if (!dataDir) return;
        const resolved = path.resolve(dataDir);
        assert(path.dirname(resolved) === path.resolve(tmpdir()) && path.basename(resolved).startsWith('nexdesk-network-soak-'));
        return rm(resolved, { recursive: true, force: true });
      }],
    ]) {
      try { await close(); }
      catch (error) { report.failures.push({ stage: 'cleanup', resource, code: safeCode(error) }); }
    }
    DirectServer.prototype.bind = originalBind;
    for (const record of report.stages) {
      record.rpc.latencyMs = measures(record.rpc.latencySamples);
      record.video.ageMs = measures(record.video.ages);
      delete record.rpc.latencySamples;
      delete record.video.ages;
      delete record.video.lastMs;
    }
    report.passed = report.completed && report.failures.length === 0;
    report.finishedAt = new Date().toISOString();
    await mkdir(outputDir, { recursive: true });
    await writeFile(new URL(outputName, outputDir), JSON.stringify(report, null, 2) + '\n', { flag: 'wx' });
    console.log(`[soak] ${report.passed ? 'PASS' : 'FAIL'} release/goal-20261213/${outputName}`);
    if (!report.passed) process.exitCode = 1;
  }
}

await main();
