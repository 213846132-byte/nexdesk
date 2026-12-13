// Runs only the packaged child services with disposable identities and a private loopback server.
import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import {once} from 'node:events';
import {createServer} from 'node:net';
import {randomUUID} from 'node:crypto';
import {mkdtemp, rm, realpath} from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import {setTimeout as delay} from 'node:timers/promises';

if (!process.argv[2]) throw Error('Pass the extracted package directory');
const runtime = await realpath(path.join(process.argv[2], 'runtime'));
const directory = await mkdtemp(path.join(os.tmpdir(), 'nexdesk-smoke-'));
const children = [];
async function allocate() {
  const sockets = Array.from({length: 3}, () => createServer().listen(0, '127.0.0.1'));
  await Promise.all(sockets.map(s => once(s, 'listening')));
  const ports = sockets.map(s => s.address().port);
  await Promise.all(sockets.map(s => new Promise(resolve => s.close(resolve))));
  return ports;
}
try {
  const [signaling, agent, gateway] = await allocate();
  const server = 'ws://127.0.0.1:' + signaling + '/ws';
  const base = 'http://127.0.0.1:' + gateway;
  const env = Object.fromEntries(Object.entries(process.env).filter(([name]) => !/^(NODE_|NEXDESK_)/i.test(name)));
  Object.assign(env, {
    NEXDESK_HOST: '127.0.0.1', NEXDESK_PORT: String(signaling), NEXDESK_OWNER_TOKEN: randomUUID(),
    NEXDESK_SERVER:server, NEXDESK_AGENT_API_PORT:String(agent), NEXDESK_DIRECT_TCP:'0', NEXDESK_STUN:'',
    NEXDESK_AGENT_DATA_DIR:path.join(directory, 'agent'), NEXDESK_CONFIG_DIR:path.join(directory, 'controller'),
    NEXDESK_DATA_DIR:path.join(directory, 'server'), NEXDESK_WINBRIDGE_PATH:path.join(runtime, 'NexDesk.WinBridge.exe'),
  });
  function start(entry, ...args) {
    const child = spawn(path.join(runtime, 'node.exe'), [path.join(runtime, entry), ...args], {
      cwd:runtime, windowsHide:true, env, stdio:'ignore',
    });
    children.push({child, entry, closed:once(child,'exit')});
  }
  async function request(url, data) {
    const res = await fetch(url, {method:data ? 'POST':'GET', headers:{'content-type':'application/json'},
      body:data ? JSON.stringify(data):undefined, signal:AbortSignal.timeout(4000)});
    if (!res.ok) throw Error('HTTP ' + res.status + ' ' + url);
    return res.json();
  }
  async function wait(label, callback) {
    const deadline = Date.now() + 20000;
    while (Date.now() < deadline) {
      for (const {child,entry} of children) if (child.exitCode !== null) throw Error(entry + ' exited ' + child.exitCode);
      try { if (await callback()) return; } catch {}
      await delay(200);
    }
    throw Error('Timed out at ' + label);
  }
  start('apps/signaling-server/dist/index.js');
  await wait('signaling', async () => (await request('http://127.0.0.1:' + signaling + '/health')).ok);
  start('apps/agent/dist/index.js', '--mode','owned','--server',server,'--direct-port','0','--name','SmokeHost');
  start('apps/cli-mcp/dist/cli.js','gateway','--host','127.0.0.1','--port',String(gateway));
  await wait('agent',async () => (await request(base+'/api/agent/status')).online);
  await wait('gateway',async () => (await request(base+'/api/status')).connectedToSignaling);
  assert.match(await (await fetch(base + '/')).text(), /<div id="root"/);
  const host = (await request(base + '/api/devices')).devices.find(d => d.name === 'SmokeHost');
  assert.ok(host?.online);
  const {sessionId} = await request(base + '/api/connect/owned',{deviceId:host.deviceId,scopes:['view_screen']});
  await wait('ICE',async () => (await request(base + '/api/status')).activeSessions.some(s => s.sessionId === sessionId && s.transport === 'direct-rtc'));
  const reply = await request(base + '/api/rpc',{sessionId,method:'net.ping',params:{},actor:'human:smoke'});
  assert.equal(reply.ok,true);
  const {gatewayId} = await request(base + '/api/status');
  const measured = await request(base + '/api/latency',{gatewayId,sessionId});
  assert.equal(measured.route,'direct-rtc');
  assert.equal(measured.method,'net.ping');
  assert.equal(measured.signaling.received,7);
  assert.equal(measured.remote.received,7);
  assert.ok(measured.processing.received >= 1);
  assert.equal(JSON.stringify(measured).includes(sessionId),false);
  await request(base + '/api/disconnect',{sessionId});
  console.log('Packaged signaling, agent, desktop assets, gateway, ICE, scoped ping and latency diagnostics passed.');
} finally {
  for (const {child} of children) if (child.exitCode === null) child.kill();
  await Promise.allSettled(children.map(c => c.closed));
  if (path.dirname(directory) === os.tmpdir() && path.basename(directory).startsWith('nexdesk-smoke-')) {
    await rm(directory,{recursive:true,force:true,maxRetries:3});
  }
}
