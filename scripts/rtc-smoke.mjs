import assert from 'node:assert/strict';
import test from 'node:test';
import { randomUUID } from 'node:crypto';
import { mkdtemp, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { createSignalingServer } from '../apps/signaling-server/dist/server.js';
import { createNexDeskAgent } from '../apps/agent/dist/agent.js';
import { NexDeskClient } from '../apps/cli-mcp/dist/client.js';

test('signaling, ICE transport, scoped control and session teardown', {timeout: 55000}, async t => {
  process.env.NEXDESK_STUN = '';
  const ownerToken = randomUUID();
  const dataDir = await mkdtemp(path.join(os.tmpdir(), 'nexdesk-rtc-'));
  const server = createSignalingServer({host: '127.0.0.1', port: 0, ownerToken, dataDir});
  const {port} = await server.start();
  const serverUrl = 'ws://127.0.0.1:' + port + '/ws';
  const input = [];
  const bridge = {async statefulInput(_, events) { input.push(...events); }, startStatusBar() {return {close(){}, updateActivity(){}}}};
  const agent = createNexDeskAgent({mode:'owned', deviceId: 'rtc-test', serverUrl, ownerToken,
    allowAssistCode: false, directPort: 0, localApiPort: 0, dataDir: path.join(dataDir, 'host'), bridge});
  const client = new NexDeskClient({serverUrl, ownerToken, controllerId: 'rtc-test-control', disableDirectTcp: true});
  t.after(async () => {
    await client.close();
    await agent.stop();
    await server.stop();
    await rm(dataDir, {recursive:true, force:true});
  });
  const offers = [];
  server.wss.on('connection', socket => socket.on('message', (data, binary) => {
    if (!binary) {
      const m = JSON.parse(data.toString());
      if (m.type === 'session.rtc' && m.kind === 'offer') offers.push(performance.now());
    }
  }));
  await agent.start();
  await client.connect();
  for (let i = 0; i < 30 && !agent.getStatus().online; i++) await delay(100);
  const session = await client.connectOwned('rtc-test', ['view_screen']);
  assert.equal(session.transport, 'relay');
  for (let i = 0; i < 180 && session.transport === 'relay'; i++) await delay(100);
  assert.equal(session.transport, 'direct-rtc');
  assert.deepEqual(await client.rpc(session.sessionId, 'net.ping', {}, 'human:test', 2500), {ok: true});
  await assert.rejects(client.rpc(session.sessionId, 'clipboard.get', {}, 'human:test', 2500),
    error => error.code === 'scope_denied');
  assert.ok(agent.getStatus().activeController);
  const originalPeer = client.peers.get(session.sessionId);
  assert.ok(originalPeer?.active);
  originalPeer.close();
  assert.equal(session.transport,'relay');
  assert.deepEqual(await client.rpc(session.sessionId,'net.ping',{},'human:test',2500),{ok:true});
  for (let i=0; i<170 && session.transport==='relay'; i++) await delay(100);
  assert.equal(session.transport,'direct-rtc');
  assert.equal(offers.length,2);
  assert.ok(offers[1]-offers[0] >= 10000,'must respect the server offer cooldown');
  assert.equal(client.getSession(session.sessionId), session);
  assert.deepEqual(session.grantedScopes,['view_screen']);
  assert.deepEqual(await client.rpc(session.sessionId,'net.ping',{},'human:test',2500),{ok:true});
  assert.notEqual(client.peers.get(session.sessionId),originalPeer);
  t.diagnostic('recovered in place with offer spacing '+Math.round(offers[1]-offers[0])+' ms');
  client.peers.get(session.sessionId).close();
  assert.ok(client.peerTimers.has(session.sessionId),'a retry is scheduled on transient loss');
  await client.disconnect(session.sessionId);
  assert.equal(client.peerTimers.has(session.sessionId),false);
  assert.equal(client.getSession(session.sessionId), undefined);

  const game = await client.connectOwned('rtc-test', ['view_screen', 'input_control']);
  for (let i = 0; i < 180 && game.transport === 'relay'; i++) await delay(100);
  assert.equal(game.transport, 'direct-rtc');
  const events = [{kind:'button', button:'x2', down:true}, {kind:'move_rel', dx:11, dy:-17}, {kind:'release'}];
  await Promise.all(events.map(event => client.rpc(game.sessionId, 'input.state', { events:[event] }, 'human:test', 2500)));
  assert.deepEqual(input, events);
  await client.disconnect(game.sessionId);
});
