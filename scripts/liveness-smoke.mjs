// Isolated real WebSocket peers. One side deliberately keeps TCP open while dropping application traffic.
import assert from 'node:assert/strict';
import {randomUUID} from 'node:crypto';
import {once} from 'node:events';
import {mkdtemp, rm} from 'node:fs/promises';
import {createRequire} from 'node:module';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import {setTimeout as delay} from 'node:timers/promises';
import {NexDeskAgent} from '../apps/agent/dist/agent.js';
import {NexDeskClient} from '../apps/cli-mcp/dist/client.js';
import {createSignalingServer} from '../apps/signaling-server/dist/server.js';
const {WebSocket, WebSocketServer} = createRequire(new URL('../apps/cli-mcp/package.json', import.meta.url))('ws');

test('a silent TCP connection cannot keep either signaling side online', {timeout: 40000}, async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(),'nexdesk-loss-'));
  const ownerToken = randomUUID();
  const fake = new WebSocketServer({port:0,host:'127.0.0.1',autoPong:false});
  await once(fake,'listening');
  const server = createSignalingServer({port:0, host:'127.0.0.1', dataDir:path.join(dir,'test'), ownerToken,logger(){}});
  const {port} = await server.start();
  const url = 'ws://127.0.0.1:' + fake.address().port + '/ws';
  let rounds = 0;
  let pings = 0;
  fake.on('connection', socket => {
    socket.once('message', data => {
      const m = JSON.parse(data.toString());
      if (m.type === 'controller.hello') {
        socket.send(JSON.stringify({type:'controller.authed',controllerId:m.controllerId,hasOwnerAccess:true,serverTime:Date.now()}));
        return;
      }
      assert.equal(m.type,'agent.register');
      const first = ++rounds === 1;
      socket.on('ping', payload => {
        if (first) { pings++; socket.pong('invalid'); }
        else socket.pong(payload);
      });
      socket.send(JSON.stringify({type:'agent.registered',deviceId:m.deviceId,serverTime:Date.now()}));
    });
  });
  const client = new NexDeskClient({controllerId:randomUUID(),serverUrl:url,ownerToken});
  const agent = new NexDeskAgent({deviceId:'liveness', mode:'owned', allowAssistCode:false, serverUrl:url,
    ownerToken, directPort:-1, localApiPort:0, dataDir:path.join(dir,'host'),bridge:{}});
  const silent = new WebSocket('ws://127.0.0.1:' + port + '/ws',{autoPong:false});
  t.after(async () => {
    silent.terminate();
    await agent.stop();
    await client.close();
    await server.stop();
    for (const socket of fake.clients) socket.terminate();
    await new Promise(done => fake.close(done));
    await rm(dir,{recursive:true,force:true});
  });
  await once(silent,'open');
  const closed = once(silent,'close');
  const registration = once(silent,'message');
  silent.send(JSON.stringify({type:'agent.register',name:'Silent',hostname:'Silent',platform:'win32',
    ownerToken,mode:'owned',deviceId:'silent',allowAssistCode:false,endpoints:[]}));
  assert.equal(JSON.parse((await registration)[0].toString()).type,'agent.registered');
  const initial = Date.now();
  const lost = new Promise(resolve => client.on('disconnected',resolve));
  await Promise.all([client.connect(),agent.start()]);
  const health = async () => (await (await fetch('http://127.0.0.1:' + port + '/health')).json()).agentsOnline;
  assert.equal(await health(),1);
  for (let i=0;i<30 && !agent.getStatus().online;i++) await delay(100);
  assert.equal(agent.getStatus().online,true);
  assert.equal(client.connected,true);
  await Promise.all([lost,closed]);
  assert.equal(client.connected,false);
  assert.equal(await health(),0);
  t.diagnostic('stale agent removed and controller offline after '+(Date.now()-initial)+' ms');
  for (let i=0;i<70 && !(rounds===2 && agent.getStatus().online);i++) await delay(100);
  assert.equal(rounds,2);
  assert.equal(pings,3);
  assert.equal(agent.getStatus().online,true);
  t.diagnostic('isolated agent registered again after '+(Date.now()-initial)+' ms');
});
