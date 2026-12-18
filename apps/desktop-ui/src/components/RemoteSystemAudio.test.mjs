import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import fs from 'node:fs/promises';
import { createRequire } from 'node:module';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';
import { build } from 'vite';
import { NexDeskAgent } from '../../../agent/dist/agent.js';
import { createLocalGateway } from '../../../cli-mcp/dist/gateway.js';
import { createSignalingServer } from '../../../signaling-server/dist/server.js';

const require = createRequire(import.meta.url);
const { chromium } = require(process.env.NEXDESK_PLAYWRIGHT_MODULE || 'playwright');
const root = fileURLToPath(new URL('../../', import.meta.url));

test('owned audio negotiates 48 kHz and reaches an offline browser through gateway and relay', { timeout: 30_000 }, async t => {
  const directory = await fs.mkdtemp(path.join(os.tmpdir(), 'nexdesk-audio-'));
  const originalConfig = process.env.NEXDESK_CONFIG_DIR;
  const ownerToken = randomUUID();
  const server = createSignalingServer({
    port: 0, host: '127.0.0.1', ownerToken, dataDir: path.join(directory, 'signaling'), logger() {},
  });
  let agent, gateway, browser;
  t.after(async () => {
    await browser?.close();
    await gateway?.close();
    await agent?.stop();
    await server.stop();
    if (originalConfig === undefined) delete process.env.NEXDESK_CONFIG_DIR;
    else process.env.NEXDESK_CONFIG_DIR = originalConfig;
    await fs.rm(directory, { recursive: true, force: true });
  });
  const { port } = await server.start();
  const serverUrl = 'ws://127.0.0.1:' + port + '/ws';
  process.env.NEXDESK_CONFIG_DIR = path.join(directory, 'gateway');

  const captures = [];
  const bridge = {
    async supportsSystemAudio() { return true; },
    startSystemAudio(_controller, sink, owned, highRate) {
      let finish;
      const closed = new Promise(resolve => { finish = resolve; });
      const capture = { sink, finish, owned, highRate, stops: 0 };
      captures.push(capture);
      return { closed, stop() { capture.stops++; finish('stopped'); } };
    },
  };
  agent = new NexDeskAgent({
    serverUrl, ownerToken, mode: 'owned', allowAssistCode: false, directPort: -1, localApiPort: 0, deviceName: 'Synthetic playback',
    dataDir: path.join(directory, 'agent'), bridge,
  });
  await agent.start();
  for (let i = 0; !agent.getStatus().online && i < 100; i++) await delay(50);
  assert.equal(agent.getStatus().online, true);
  gateway = await createLocalGateway({
    port: 0, host: '127.0.0.1', config: { serverUrl, ownerToken }, logger() {},
  });
  await gateway.client.connect();
  const session = await gateway.client.connectOwned(agent.getStatus().deviceId, ['view_screen']);
  assert.equal(session.transport, 'relay');

  const result = await build({
    root, configFile: false, logLevel: 'error',
    define: { 'process.env.NODE_ENV': '"production"' },
    plugins: [{
      name: 'nexdesk-audio-test',
      resolveId(id) { if (id.endsWith('audio-test-entry')) return '\0audio-test-entry'; },
      load(id) {
        if (id !== '\0audio-test-entry') return;
        return `
          import React from 'react';
          import { createRoot } from 'react-dom/client';
          import { GatewayApi } from '/src/api.ts';
          import { RemoteSystemAudio } from '/src/components/RemoteSystemAudio.tsx';
          const root = createRoot(document.body);
          window.mountAudio = (base, session) => root.render(React.createElement(
            RemoteSystemAudio, { api: new GatewayApi(base), session }
          ));
          window.unmountAudio = () => root.unmount();
        `;
      },
    }],
    build: { write: false, lib: { entry: 'audio-test-entry', name: 'AudioTest', formats: ['iife'] } },
  });
  const bundle = (Array.isArray(result) ? result[0] : result).output[0].code;
  browser = await chromium.launch(process.env.NEXDESK_CHROME ? { executablePath: process.env.NEXDESK_CHROME } : {});
  const page = await browser.newPage();
  page.setDefaultTimeout(5_000);
  await page.route(gateway.url + '/', route => route.fulfill({ contentType: 'text/html', body: '<body></body>' }));
  await page.goto(gateway.url);
  await page.addScriptTag({ content: bundle });
  await page.evaluate(() => {
    // Use Chromium's real buffer/source processing with an output rendered
    // entirely to memory. No operating-system playback device is opened.
    window.AudioContext = class {
      constructor() {
        this.context = new OfflineAudioContext(1, 48_000, 48_000);
        window.audioFixture = this;
      }
      get currentTime() { return this.context.currentTime; }
      get destination() { return this.context.destination; }
      resume() { return Promise.resolve(); }
      close() { this.closed = true; return Promise.resolve(); }
      createBuffer(...args) { return this.context.createBuffer(...args); }
      createBufferSource() {
        this.scheduled = true;
        return this.context.createBufferSource();
      }
    };
  });
  const mount = () => page.evaluate(({ base, sessionId, device, scopes }) => {
    window.mountAudio(base, { sessionId, mode: "owned", device: { ...device, platform: 'win32' }, grantedScopes: scopes });
  }, { base: gateway.url, sessionId: session.sessionId, device: session.device, scopes: session.grantedScopes });

  const start = page.getByRole('button', { name: '开启游戏声音', exact: true });
  const rpcUrl = gateway.url + '/api/rpc';
  await page.route(rpcUrl, route => route.fulfill({
    status: 400, contentType: 'application/json', body: JSON.stringify({ error: 'METHOD_NOT_ALLOWED' }),
  }));
  await Promise.all([page.waitForResponse(response => response.url() === rpcUrl && response.status() === 400), mount()]);
  assert.equal(await start.count(), 0);
  assert.deepEqual(captures, []);
  await page.unroute(rpcUrl);
  await mount();
  await start.waitFor();
  assert.deepEqual(captures, []);
  await start.click();
  await page.getByText('正在连接游戏声音').waitFor();
  await waitForCapture(0);
  const syntheticPcm = Buffer.alloc(960);
  for (let i = 0; i < syntheticPcm.length; i += 2) syntheticPcm.writeInt16LE(-8192, i);
  captures[0].sink.pcm(syntheticPcm);
  assert.equal(await page.evaluate(() => Boolean(window.audioFixture.scheduled)), false);
  captures[0].finish('denied');
  await page.getByText('被控端未同意共享系统声音').waitFor();
  assert.equal(await page.evaluate(() => window.audioFixture.closed), true);

  const subscribed = page.waitForEvent('websocket', socket => socket.url().endsWith('/audio'));
  await start.click();
  await waitForCapture(1);
  await subscribed;
  assert.equal(captures[1].owned, true);
  assert.equal(captures[1].highRate, true);
  captures[1].sink.ready();
  // A full 120 ms negotiated chunk must also survive the browser decoder.
  captures[1].sink.pcm(Buffer.concat(Array(12).fill(syntheticPcm)));
  await page.getByText('正在接收系统声音').waitFor();
  await page.waitForFunction(() => window.audioFixture.scheduled);
  const rendered = await page.evaluate(async () => {
    const audio = await window.audioFixture.context.startRendering();
    return audio.getChannelData(0).slice(1920, 1924).join(',');
  });
  assert.equal(rendered, '-0.25,-0.25,-0.25,-0.25');
  await page.getByRole('button', { name: '停止系统声音' }).click();
  await start.waitFor();
  for (let i = 0; !captures[1].stops && i < 50; i++) await delay(25);
  assert.equal(captures[1].stops, 1);
  assert.equal(await page.evaluate(() => window.audioFixture.closed), true);

  await start.click();
  await waitForCapture(2);
  captures[2].sink.ready();
  await page.getByText('正在接收系统声音').waitFor();
  captures[2].finish('stopped');
  await page.getByText('被控端已停止共享系统声音').waitFor();
  assert.equal(await page.evaluate(() => window.audioFixture.closed), true);

  await page.evaluate(() => { window.WebSocket = class { constructor() { throw Error('legacy'); } }; });
  await start.click();
  await waitForCapture(3);
  captures[3].sink.ready();
  await page.getByText('正在接收系统声音').waitFor();
  await gateway.client.disconnect(session.sessionId);
  for (let i = 0; !captures[3].stops && i < 50; i++) await delay(25);
  assert.equal(captures[3].stops, 1);
  await start.waitFor();
  await page.evaluate(() => window.unmountAudio());

  async function waitForCapture(index) {
    for (let i = 0; !captures[index] && i < 50; i++) await delay(25);
    assert.ok(captures[index]);
  }
});
