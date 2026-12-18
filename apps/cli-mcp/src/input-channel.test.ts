import assert from 'node:assert/strict';
import { once } from 'node:events';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { test, type TestContext } from 'node:test';
import WebSocket, { WebSocketServer } from 'ws';
import type { RpcRequestFrame } from '@nexdesk/protocol';
import { createLocalGateway } from './gateway.js';

async function fixture(t: TestContext, grant = true, direct = false) {
  // No real config, agent, bridge, direct candidates, display or input devices.
  process.env.NEXDESK_CONFIG_DIR = join(tmpdir(), 'synthetic-input-' + crypto.randomUUID());
  delete process.env.NEXDESK_SERVER;
  delete process.env.NEXDESK_OWNER_TOKEN;
  const relay = new WebSocketServer({ host: '127.0.0.1', port: 0 });
  await once(relay, 'listening');
  const address = relay.address();
  assert.ok(address && typeof address !== 'string');
  const received: RpcRequestFrame[] = [];
  const arrival: number[] = [];
  const timers: NodeJS.Timeout[] = [];
  let firstReply = Infinity;
  let directSocket: WebSocket | undefined;
  relay.on('connection', (socket, request) => {
    if (request.url === '/direct') directSocket = socket;
    socket.on('message', bytes => {
      const frame = JSON.parse(bytes.toString());
      const reply = (value: unknown) => socket.send(JSON.stringify(value));
      if (frame.type === 'direct.auth') reply({ type: 'direct.authed', sessionId: frame.sessionId, ok: true });
      if (frame.type === 'controller.hello') reply({
        type: 'controller.authed', controllerId: frame.controllerId, hasOwnerAccess: true, serverTime: Date.now(),
      });
      if (frame.type === 'session.connect_owned') reply({
        type: 'session.ready', sessionId: 'mock', requestId: frame.requestId,
        device: { deviceId: 'fake', platform: 'win32', mode: 'owned', endpoints: [] },
        ...(direct ? { directToken: 'one-time-direct-token',
          directEndpoints: [{ kind: 'ipv4_lan', host: '127.0.0.1', port: address.port, priority: 1 }] } : {}),
        grantedScopes: grant ? ['view_screen','input_control'] : ['view_screen'],
      });
      if (frame.type !== 'rpc.request') return;
      if (direct && socket !== directSocket && frame.params?.events?.[0]?.kind !== 'release') return;
      received.push(frame);
      arrival.push(performance.now());
      timers.push(setTimeout(() => {
        if (socket.readyState !== WebSocket.OPEN) return;
        firstReply = Math.min(firstReply, performance.now());
        reply({ type: 'rpc.response', sessionId: frame.sessionId, requestId: frame.requestId,
          ok: true, result: { ok: true }, durationMs: 600 });
      }, 600));
    });
  });
  const gateway = await createLocalGateway({
    port: 0, host: '127.0.0.1', mobileAccess: true, accessPin: 'test-pin', autoConnect: false,
    config: { serverUrl: 'ws://127.0.0.1:' + address.port + '/ws', ownerToken: 'synthetic' },
    logger() {},
  });
  t.after(async () => {
    for (const timer of timers) clearTimeout(timer);
    await gateway.close();
    for (const socket of relay.clients) socket.terminate();
    relay.close();
  });
  await gateway.client.connect();
  const session = await gateway.client.connectOwned('fake');
  const origin = gateway.url;
  const url = origin.replace('http:', 'ws:') + '/api/sessions/mock/input';
  async function open() {
    const ws = new WebSocket(url + '?pin=test-pin', { origin });
    const [data] = await once(ws, 'message');
    assert.deepEqual(JSON.parse(data.toString()), { type: 'input.ready', window: 48 });
    return ws;
  }
  const severRelay = () => { for (const socket of relay.clients) socket.terminate(); };
  return { gateway, origin, url, open, dropDirect: () => directSocket?.terminate(), received, arrival, firstReply: () => firstReply, session, severRelay };
}

async function waitUntil(condition: () => boolean) {
  for (let i = 0; i < 200 && !condition(); i++) await delay(10);
  assert.ok(condition(), 'expected simulated relay traffic');
}

function state(ws: WebSocket, seq: number, event: object) {
  ws.send(JSON.stringify({ seq, method: 'input.state', params: { events: [event] },
    actor: 'forged', sessionId: 'wrong' }));
}

const down = { kind: 'key', scan: 29, down: true };
const release = { kind: 'release' };

test('actual client relay sends ordered input through both sockets ahead of 600 ms replies', { timeout: 6000 }, async t => {
  const f = await fixture(t);
  const ws = await f.open();
  const ack: number[] = [];
  ws.on('message', data => ack.push(JSON.parse(data.toString()).seq));
  state(ws, 1, down);
  for (let seq = 2; seq <= 21; seq++) state(ws, seq, { kind: 'move', x: seq, y: 1 });
  ws.send(JSON.stringify({ seq: 22, method: 'input.scroll', params: { deltaY: -3, deltaX: 0, x: 21, y: 1 } }));
  state(ws, 23, { ...down, down: false });
  state(ws, 24, release);
  await waitUntil(() => ack.length === 24);
  assert.equal(f.received.length, 24);
  assert.ok(f.arrival.every(time => time < f.firstReply()));
  assert.ok(f.received.every(frame => frame.actor === 'human:desktop-ui' && frame.sessionId === 'mock'));
  assert.equal(new Set(f.received.map(frame => frame.requestId)).size, 24);
  assert.deepEqual(ack, Array.from({ length: 24 }, (_, i) => i + 1));
  assert.deepEqual(f.received.map(frame => frame.params), [
    { events: [down] }, ...Array.from({ length: 20 }, (_, i) => ({ events: [{ kind: 'move', x: i + 2, y: 1 }] })),
    { deltaY: -3, deltaX: 0, x: 21, y: 1 }, { events: [{ ...down, down: false }] }, { events: [release] },
  ]);
  t.diagnostic(`24 queued in ${(f.arrival[23]! - f.arrival[0]!).toFixed(1)} ms, first simulated reply after ${(f.firstReply() - f.arrival[0]!).toFixed(1)} ms`);
});

test('abrupt browser loss releases before reply and fences fresh HTTP writes without replay', { timeout: 6000 }, async t => {
  const f = await fixture(t);
  const ws = await f.open();
  state(ws, 1, down);
  await waitUntil(() => f.received.length === 1);
  ws.terminate();
  await waitUntil(() => f.received.length === 2);
  assert.deepEqual(f.received[1]?.params, { events: [release] });
  assert.equal(f.firstReply(), Infinity);
  const response = await fetch(f.origin + '/api/rpc', {
    method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ actor: 'human:desktop-ui', sessionId: 'mock', method: 'input.state',
      params: { events: [{ kind: 'move', x: 1, y: 2 }] } }),
  });
  assert.equal(response.status, 200);
  assert.equal(f.received.length, 3);
  assert.ok(f.arrival[2]! >= f.firstReply());
  assert.deepEqual(f.received[2]?.params, { events: [{ kind: 'move', x: 1, y: 2 }] });
});

test('loss of signaling closes the input channel and invalidates its session without replay', { timeout: 6000 }, async t => {
  const f = await fixture(t);
  const ws = await f.open();
  const closed = once(ws, 'close');
  state(ws, 1, down);
  await waitUntil(() => f.received.length === 1);
  f.severRelay();
  await closed;
  assert.equal(f.gateway.client.getSession('mock'), undefined);
  assert.equal(f.received.length, 1);
  await assert.rejects(f.open(), /403/);
});

test('explicit release and immediate close do not send a second release before receipt', { timeout: 6000 }, async t => {
  const f = await fixture(t);
  const ws = await f.open();
  state(ws, 1, down);
  state(ws, 2, release);
  const closed = once(ws, 'close');
  ws.close();
  await closed;
  await waitUntil(() => Number.isFinite(f.firstReply()));
  assert.deepEqual(f.received.map(frame => frame.params), [{ events: [down] }, { events: [release] }]);
});

test('requires video-equivalent origin and PIN plus input_control', { timeout: 6000 }, async t => {
  const f = await fixture(t, false);
  for (const [query, origin, reason] of [
    ['', f.origin, /401/],
    ['?pin=test-pin', 'https://invalid.example', /403/],
    ['?pin=test-pin', f.origin, /403/],
  ] as const) {
    const [error] = await once(new WebSocket(f.url + query, { origin }), 'error');
    assert.match(String(error), reason);
  }

  assert.equal(f.received.length, 0);
});

test('authenticated LAN socket pipelines input, then releases on relay after direct loss', async t => {
  const f = await fixture(t, true, true);
  await waitUntil(() => f.session.transport === 'direct-lan');
  const ws = await f.open();
  const closed = once(ws, 'close');
  state(ws, 1, { kind: 'button', button: 'x1', down: true });
  state(ws, 2, { kind: 'move_rel', dx: 12, dy: -3 });
  await waitUntil(() => f.received.length === 2);
  assert.equal(f.firstReply(), Infinity);
  f.dropDirect();
  await closed;
  await waitUntil(() => f.received.length === 3);
  assert.equal(f.session.transport, 'relay');
  assert.deepEqual(f.received[2]?.params, { events: [release] });
});

for (const transport of ['direct-tcp','direct-rtc','direct-lan','direct-ipv6','direct-mesh'] as const) {
  test(transport + ' accepts relative motion and side buttons, rejects invalid motion', async t => {
    const f = await fixture(t);
    f.session.transport = transport;
    const ws = await f.open();
    const events = [{ kind: 'move_rel', dx: -4096, dy: 12 },
      ...['x1','x2'].map(button => ({ kind: 'button', button, down: true }))];
    events.forEach((event, i) => state(ws, i + 1, event));
    await waitUntil(() => f.received.length === 3);
    const closed = once(ws, 'close');
    state(ws, 4, { kind: 'move_rel', dx: 4097, dy: 0 });
    await closed;
    await waitUntil(() => f.received.length === 4);
    assert.deepEqual(f.received.map(r => r.params), [...events, release].map(event => ({ events: [event] })));
  });
}

for (const fault of ['duplicate', 'overload', 'wrong method', 'route change']) {
  test('gateway fails closed on ' + fault, { timeout: 6000 }, async t => {
    const f = await fixture(t);
    const ws = await f.open();
    const closed = once(ws, 'close');
    state(ws, 1, down);
    await waitUntil(() => f.received.length === 1);
    if (fault === 'duplicate') state(ws, 1, down);
    if (fault === 'overload') for (let seq = 2; seq <= 49; seq++) state(ws, seq, { kind: 'move', x: seq, y: 1 });
    if (fault === 'wrong method') ws.send(JSON.stringify({ seq: 2, method: 'sys.info', params: {} }));
    if (fault === 'route change') {
      f.session.transport = 'direct-lan';
      state(ws, 2, down);
    }
    await closed;
    const expected = fault === 'overload' ? 49 : 2;
    await waitUntil(() => f.received.length === expected);
    assert.equal(f.received.length, expected);
    assert.deepEqual(f.received.at(-1)?.params, { events: [release] });
    if (fault === 'route change') assert.ok(f.arrival[1]! >= f.firstReply());
  });
}

test('browser closes before direct release fails, relay receives only cleanup', { timeout: 6000 }, async t => {
  const f = await fixture(t, true, true);
  await waitUntil(() => f.session.transport === 'direct-lan');
  const ws = await f.open();
  state(ws, 1, down);
  state(ws, 2, release);
  const closed = once(ws, 'close');
  ws.close();
  await closed;
  await waitUntil(() => f.received.length === 2);
  assert.equal(f.firstReply(), Infinity);
  f.dropDirect();
  await waitUntil(() => f.received.length === 3);
  assert.equal(f.session.transport, 'relay');
  assert.deepEqual(f.received.map(r => r.params), [down, release, release].map(event => ({ events: [event] })));
});
