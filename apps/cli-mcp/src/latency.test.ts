import assert from 'node:assert/strict';
import {EventEmitter} from 'node:events';
import test from 'node:test';
import type WebSocket from 'ws';
import type {ActiveSession} from './client.js';
import {measureLatency, summarizeTimes} from './latency.js';

function localSignal() {
  const emitter = new EventEmitter();
  const socket = Object.assign(emitter, {
    readyState:1,
    ping(nonce:string) {
      queueMicrotask(() => {
        emitter.emit('pong', Buffer.from('nx:1'));
        emitter.emit('pong', Buffer.from(nonce));
      });
    },
  });
  return socket as unknown as WebSocket;
}

test('no response is distinct from zero milliseconds and slow outliers remain visible', () => {
  assert.deepEqual(summarizeTimes([],7), {attempts:7,received:0,medianMs:null,maxMs:null});
  assert.deepEqual(summarizeTimes([7,0,9,1520],5), {attempts:5,received:4,medianMs:8,maxMs:1520});
});

test('an aborted timing run cannot follow a route change or issue another RPC', async () => {
  for (const reason of ['route','cancel','session']) {
    const socket = localSignal(), job = new AbortController();
    let valid = true;
    const peer = {transport:'relay', grantedScopes:['view_screen']} as ActiveSession;
    let calls = 0;
    await assert.rejects(measureLatency(socket, peer, () => valid, async method => {
      calls++;
      assert.equal(method,'net.ping');
      if (reason === 'route') peer.transport = 'direct-lan';
      if (reason === 'cancel') job.abort();
      if (reason === 'session') valid = false;
      throw Object.assign(new Error('legacy'),{code:'METHOD_NOT_ALLOWED'});
    },job.signal), /连接已变化/);
    assert.equal(calls,1);
    assert.equal(socket.listenerCount('pong'),0);
    assert.equal(socket.listenerCount('close'),0);
  }
});

test('timeouts do not trigger legacy fallback or make the successful sample count look better', async () => {
  let count = 0;
  const peer = {transport:'direct-rtc', grantedScopes:['view_screen']} as ActiveSession;
  const report = await measureLatency(localSignal(),peer,()=>true,async method => {
    assert.equal(method,'net.ping');
    count++;
    if (count%3 === 0) throw Object.assign(new Error('timeout'),{code:'TIMEOUT'});
    return {roundTripMs:620,agentMs:count === 2 ? 1200 : 25};
  },new AbortController().signal);
  assert.deepEqual(report.remote,{attempts:7,received:5,medianMs:620,maxMs:620});
  assert.deepEqual(report.processing,{attempts:5,received:4,medianMs:25,maxMs:25});
  assert.equal(report.method,'net.ping');
});
