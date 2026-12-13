import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { mkdtemp, rm, readFile } from 'node:fs/promises';
import { createRequire } from 'node:module';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';
import { createSignalingServer } from '../../../signaling-server/dist/server.js';
import { createLocalGateway } from '../../../cli-mcp/dist/gateway.js';
import { NexDeskAgent } from '../../../agent/dist/agent.js';

const {chromium} = createRequire(import.meta.url)(process.env.NEXDESK_PLAYWRIGHT_MODULE || 'playwright');
const frontendDist = fileURLToPath(new URL('../../dist/', import.meta.url));

test('desktop restores only its selected peer through agent, signal and gateway losses', {timeout: 105000}, async t => {
  const data = await mkdtemp(path.join(os.tmpdir(), 'nexdesk-recovery-'));
  const ownerToken = randomUUID();
  const server = createSignalingServer({port:0, host:'127.0.0.1', dataDir:path.join(data,'server'), ownerToken, logger(){}});
  const {port} = await server.start();
  const config = {serverUrl:'ws://127.0.0.1:' + port + '/ws', ownerToken, controllerId:randomUUID()};
  process.env.NEXDESK_CONFIG_DIR = path.join(data, 'gateway');
  process.env.NEXDESK_AGENT_API_PORT = process.env.NEXDESK_MESH_API_PORT = String(port);
  let gateway, browser;
  const agents = [];
  t.after(async () => {
    await browser?.close();
    await gateway?.close();
    await Promise.all(agents.map(agent => agent.stop()));
    await server.stop();
    await rm(data, {recursive:true,force:true});
  });

  async function ready(predicate, message, timeout = 15000) {
    const deadline = Date.now() + timeout;
    while (Date.now() < deadline) {
      if (predicate()) return;
      await delay(100);
    }
    assert.fail(message);
  }
  const sockets = new Map();
  server.wss.on('connection', ws => ws.on('message', (frame, binary) => {
    if (binary) return;
    const msg = JSON.parse(frame.toString());
    if (msg.type === 'agent.register') sockets.set(msg.deviceId, ws);
    if (msg.type === 'controller.hello' && msg.controllerId === config.controllerId) sockets.set('controller', ws);
  }));
  for (const name of ['Target-A','Other-B']) {
    const bridge = {
      startStatusBar(){return {updateActivity(){},close(){}}},
      async displays(){return [{name:'test',index:0,width:640,height:480,primary:true,x:0,y:0}]},
      async screenshot(){throw Error('synthetic desktop');},
    };
    const agent = new NexDeskAgent({mode:'owned',deviceId:name,deviceName:name,serverUrl:config.serverUrl,
      ownerToken,dataDir:path.join(data,name),allowAssistCode:false,directPort:-1,localApiPort:0,bridge});
    agents.push(agent);
    await agent.start();
  }
  await ready(() => agents.every(agent => agent.getStatus().online),'agents not registered');
  const newGateway = async (localPort=0) => {
    gateway = await createLocalGateway({config, frontendDist, host:'127.0.0.1', port:localPort, reconnectDelayMs:500, logger(){}});

    await gateway.client.connect();
  };
  await newGateway();
  await gateway.client.connectOwned('Other-B', ['view_screen']);
  browser = await chromium.launch(process.env.NEXDESK_CHROME ? {executablePath:process.env.NEXDESK_CHROME} : {});
  const page = await browser.newPage();
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  const reconnects = [];

  page.on('request', r => {
    if (r.url().endsWith('/api/connect/owned')) reconnects.push(r.postDataJSON().deviceId);
  });
  const origin = new URL(gateway.url).origin;
  await page.route('**/*', route => new URL(route.request().url()).origin === origin ? route.continue() : route.abort());
  page.setDefaultTimeout(13000);
  await page.goto(gateway.url,{waitUntil:'domcontentloaded'});
  const title = page.locator('.session-stage-panel .panel-title');
  await page.locator('.device-card').filter({hasText:'Target-A'}).getByRole('button',{name:'一键远控'}).click();
  await title.filter({hasText:'Target-A'}).waitFor();
  await page.getByRole('button',{name:'诊断',exact:true}).click();
  await page.getByRole('button',{name:'测量延迟',exact:true}).click();
  const section = page.getByRole('region',{name:'分段延迟'});
  await section.getByText('远端往返 · 信令中继',{exact:true}).waitFor();
  assert.equal(await section.locator('.latency-stat').count(),3);
  const saving = page.waitForEvent('download');
  await page.getByRole('button',{name:'导出脱敏报告',exact:true}).click();
  const exportText = await readFile(await (await saving).path(),'utf8');
  assert.doesNotMatch(exportText,/Target-A|Other-B|127\.0\.0\.1|sess_|nxa_|deviceId/);
  const {latency} = JSON.parse(exportText);
  assert.equal(latency.remote.received,7);
  assert.equal(latency.method,'net.ping');
  assert.equal(latency.signaling.received,7);
  assert.equal(latency.processing.received,7);
  t.diagnostic('timings separated and report contains no device, session or network identifiers');
  await page.getByRole('button',{name:'收起',exact:true}).click();
  await page.getByRole('button',{name:'文件管理',exact:true}).click();
  const target = () => gateway.client.activeSessions.find(s => s.device.deviceId === 'Target-A');
  const initial = target();
  assert.ok(initial);
  const expectRestored = async old => {
    await ready(() => target() && target().sessionId !== old.sessionId, 'selected target was not restored', 22000);
    assert.deepEqual(target().grantedScopes, initial.grantedScopes);
    await title.filter({hasText:'Target-A'}).waitFor();
    assert.equal(await page.locator('.file-list').count(), 0);
    assert.ok(reconnects.every(id => id === 'Target-A'));
  };

  sockets.get('Target-A').terminate();
  await expectRestored(initial);
  assert.ok(gateway.client.activeSessions.some(s => s.device.deviceId === 'Other-B'));
  t.diagnostic('agent connection restored, no switch to other live session');
  const second = target();
  assert.equal(sockets.get('controller').readyState,1);
  sockets.get('controller').terminate();
  await expectRestored(second);
  assert.equal(gateway.client.activeSessions.length, 1);
  t.diagnostic('controller signaling connection restored without reviving unselected peer');
  const third = target();
  const gatewayPort = gateway.port;
  await gateway.close();
  await page.locator('.banner-error').filter({hasText:'网关未连接'}).waitFor();

  await newGateway(gatewayPort);

  await expectRestored(third);
  t.diagnostic('same authenticated gateway restored on its original port');
  const fourth = target();
  await gateway.close();
  await newGateway(gatewayPort);
  await expectRestored(fourth);
  t.diagnostic('fast gateway replacement also recovered without requiring an HTTP error');
  await page.getByRole('button',{name:'断开',exact:true}).first().click();
  await ready(() => !target(), 'explicit disconnect failed');
  await delay(5600);
  assert.equal(target(), undefined);
  assert.equal(reconnects.length, 5);
  await page.locator('.device-card').filter({hasText:'Target-A'}).getByRole('button',{name:'一键远控'}).click();
  await title.filter({hasText:'Target-A'}).waitFor();
  await gateway.close();
  config.controllerId = randomUUID();
  await newGateway(gatewayPort);
  await page.getByText(/自动重连已停止/).waitFor();
  assert.equal(target(), undefined);
  assert.equal(reconnects.length, 6);
  t.diagnostic('no reconnect on explicit disconnect or controller identity change');
  assert.deepEqual(errors, []);
});

test('the desktop replaces expired invitations and preserves the stop control without a shareable code', {timeout:45000}, async t => {
  const data = await mkdtemp(path.join(os.tmpdir(), 'nexdesk-invite-'));
  const ownerToken = randomUUID();
  const server = createSignalingServer({port:0, host:'127.0.0.1', dataDir:path.join(data,'server'),
    ownerToken, assistTtlMs:4500, logger(){}});
  const {port} = await server.start();
  const serverUrl = 'ws://127.0.0.1:' + port + '/ws';
  let gateway, browser;
  process.env.NEXDESK_CONFIG_DIR = path.join(data, 'gateway');
  process.env.NEXDESK_MESH_API_PORT = String(port);
  const agent = new NexDeskAgent({mode:'owned',deviceId:'isolated-test',deviceName:'Invitation test',serverUrl,
    ownerToken,dataDir:path.join(data,'target'),directPort:-1,localApiPort:0,bridge:{
      startStatusBar(){return {updateActivity(){},close(){}}},
    }});
  t.after(async () => {
    await browser?.close();
    await gateway?.close();
    await agent.stop();
    await server.stop();
    await rm(data,{recursive:true,force:true});
  });
  await agent.start();
  process.env.NEXDESK_AGENT_API_PORT = String(agent.getStatus().localApiPort);
  gateway = await createLocalGateway({config:{serverUrl,ownerToken,controllerId:randomUUID()},frontendDist,
    host:'127.0.0.1',port:0,logger(){}});
  await gateway.client.connect();
  browser = await chromium.launch(process.env.NEXDESK_CHROME ? {executablePath:process.env.NEXDESK_CHROME} : {});
  const page = await browser.newPage();
  page.setDefaultTimeout(14000);
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  await page.goto(gateway.url,{waitUntil:'domcontentloaded'});
  const code = page.locator('.uu-code-digits');
  const first = await code.innerText();
  assert.ok(first.length >= 9);
  await page.waitForFunction(old => {
    const fresh = document.querySelector('.uu-code-digits')?.innerText;
    return fresh && fresh !== old;
  },first);
  assert.ok(agent.getStatus().assistCode === await code.innerText());
  const button = text => page.getByRole('button',{name:text,exact:true});
  await gateway.client.connectOwned('isolated-test',['view_screen']);
  await button('刷新状态').click();
  await page.locator('.incoming-banner').waitFor();
  assert.equal(await code.count(),0);
  assert.equal(await button('复制识别码与验证码').count(),0);
  await page.locator('.incoming-banner').getByRole('button',{name:'断开'}).click();
  await code.waitFor();
  assert.equal(agent.getStatus().activeController,undefined);
  assert.ok(agent.getStatus().assistCode === await code.innerText());
  assert.deepEqual(errors,[]);
});
