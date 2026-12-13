// Run against built assets with the same Playwright environment as RemoteDesktopCanvas.test.mjs.
import test from 'node:test';
import assert from 'node:assert/strict';
import {createRequire} from 'node:module';
import {readFile} from 'node:fs/promises';
import {createHash} from 'node:crypto';

const {chromium} = createRequire(import.meta.url)(process.env.NEXDESK_PLAYWRIGHT_MODULE || 'playwright');
const hash = bytes => createHash('sha256').update(bytes).digest('hex');

test('device selection, late RPCs, verified file transfer and loss of the selected peer', {timeout: 30000}, async t => {
  const browser = await chromium.launch(process.env.NEXDESK_CHROME ? {executablePath: process.env.NEXDESK_CHROME} : {});
  t.after(() => browser.close());
  const page = await browser.newPage();
  page.setDefaultTimeout(4500);
  const errors = [];
  page.on('pageerror', e => errors.push(e.stack));
  let diagnosticCount = 0;
  let remoteText = 'pre-existing remote content';
  const sessions = ['aa','bb'].map(id => ({
    sessionId: id, mode: 'owned', grantedScopes: ['view_screen', 'shell_exec', 'file_transfer', 'input_control'],
    device: { deviceId: id, name: 'PC-' + id, hostname: 'host-' + id, stream: {}, endpoints: [], online: true }
  }));
  const serverUrl = 'wss://example.invalid/ws';
  const devices = sessions.map(s => s.device);
  const requests = [];
  const file = Buffer.alloc(300000, 111);
  const uploaded = [];
  let release;
  const delayed = new Promise(resolve => {release = resolve});
  let offline = false;
  await page.addInitScript(() => {
    window.testClipboard = 'pre-existing local content';
    Object.defineProperty(navigator, 'clipboard', {value:{
      async readText(){return window.testClipboard},
      async writeText(text){window.testClipboard = text},
    }});
    window.EventSource = class { constructor() {window.events = this;} close() {} };
    window.WebSocket = class { close() {} };
  });
  await page.route('**/*', async route => {
    const req = route.request(), path = new URL(req.url()).pathname;
    if (path === '/' || path.startsWith('/assets/')) {
      const asset = path === '/' ? 'index.html' : path.slice(1);
      return route.fulfill({body: await readFile(new URL('../dist/' + asset, import.meta.url)),
        contentType: path === '/' ? 'text/html' : path.endsWith('.js') ? 'application/javascript' : 'text/css'});
    }
    const respond = json => route.fulfill({json});
    if (path === '/api/status') return offline ? route.abort() : respond({activeSessions: sessions, serverUrl, connectedToSignaling: true});
    if (path === '/api/agent/status') return respond({online: true, serverUrl, assistCode: '111-222-333', pin: '111111'});
    if (path === '/api/remote/diagnostics') { diagnosticCount++; return respond({}); }
    if (path === '/api/devices') return respond({devices});
    if (path === '/api/connect/owned') {
      const {deviceId, scopes} = req.postDataJSON();
      const session = {sessionId: 'renewed-' + deviceId, mode: 'owned', grantedScopes: scopes,
        device: devices.find(d => d.deviceId === deviceId)};
      sessions.push(session);
      return respond(session);
    }
    if (path === '/api/saved-hosts') return respond({hosts: []});
    if (path === '/api/audit') return respond({events: []});
    if (path === '/api/rpc') {
      const {sessionId, method, params} = req.postDataJSON();
      requests.push([sessionId, method]);
      if (method === 'clipboard.get') return respond({text:remoteText});
      if (method === 'clipboard.set') { remoteText = params.text; return respond({ok:true}); }
      if (method === 'shell.exec') {
        await delayed;
        return respond({stdout: 'result-from-aa', stderr: '', exitCode: 0, durationMs: 17});
      }
      if (method === 'fs.list') return respond({path: 'C:/dir', entries: [
        {name:'remote.bin', path:'C:/dir/remote.bin', size: file.length, isDir:false}
      ]});
      if (method === 'fs.download_chunk') {
        const chunk = file.subarray(params.offset, params.offset + params.chunkSize);
        return respond({totalSize:file.length, offset:params.offset, dataBase64:chunk.toString('base64'),
          sha256: hash(chunk), eof:params.offset + chunk.length === file.length});
      }
      if (method === 'fs.upload_chunk') {
        const chunk = Buffer.from(params.dataBase64, 'base64');
        uploaded.push(chunk);
        return respond({completed:params.final, bytesWritten:params.offset + chunk.length, sha256:hash(Buffer.concat(uploaded)),
          path:params.final ? 'C:/dir/' + params.publishName : params.path});
      }
      if (method === 'screen.displays') return respond({displays: []});
    }
    return respond({});
  });
  await page.goto('http://127.0.0.1:18792/');
  const button = name => page.getByRole('button', {name, exact:true});
  await page.getByText('请选择要控制的设备').waitFor();
  assert.equal(await page.locator('.session-stage-panel').count(), 0);
  await button('专业模式').click();
  await button('PC-aa · aa').click();
  const sync = page.getByLabel(/双向同步新复制/);
  const baseline = page.waitForResponse(r => r.url().endsWith('/api/rpc') && r.request().postData()?.includes('clipboard.get'));
  await sync.check();
  await baseline;
  assert.equal(remoteText, 'pre-existing remote content');
  const push = page.waitForResponse(r => r.url().endsWith('/api/rpc') && r.request().postData()?.includes('clipboard.set'));
  await page.evaluate(() => {window.testClipboard = 'after opt-in';});
  await push;
  assert.equal(remoteText, 'after opt-in');
  remoteText = 'incoming';
  await page.waitForFunction(() => window.testClipboard === 'incoming');
  await page.evaluate(() => window.dispatchEvent(new Event('blur')));
  await page.waitForFunction(() => !document.querySelector('.session-stage-panel input[type=checkbox]').checked);
  await button('远程终端').click();
  await page.locator('.terminal-bar input').fill('echo only-on-aa');
  const pending = page.waitForRequest(r => r.url().endsWith('/api/rpc') && r.postData()?.includes('shell.exec'));
  await button('执行').click();
  await pending;
  const switcher = page.locator('.session-stage-panel .panel-head select');
  await switcher.selectOption('bb');
  await button('远程终端').click();
  release();
  assert.doesNotMatch(await page.locator('.terminal-bar input').inputValue(), /only-on-aa/);
  await switcher.selectOption('aa');
  await page.getByText(/result-from-aa/).waitFor();
  await switcher.selectOption('bb');
  assert.doesNotMatch(await page.locator('.terminal-output').innerText(), /result-from-aa/);
  await button('文件管理').click();
  await button('下载').waitFor();
  const saved = page.waitForEvent('download');
  await button('下载').click();
  assert.deepEqual(await readFile(await (await saved).path()), file);
  await page.locator('input[type=file]').setInputFiles({name: 'test.bin', mimeType:'application/octet-stream', buffer:file});
  await page.getByText(/已上传并校验/).waitFor();
  assert.deepEqual(Buffer.concat(uploaded), file);
  assert.deepEqual(requests.filter(([,m]) => m === 'shell.exec'), [['aa','shell.exec']]);
  assert.ok(requests.filter(([,m]) => m.startsWith('fs.')).every(([id]) => id === 'bb'));
  sessions.pop();
  await page.evaluate(() => window.events.onmessage({data: JSON.stringify({type:'session.closed', sessionId:'bb'})}));
  await page.getByText('请选择要控制的设备').waitFor();
  assert.equal(await page.locator('.session-stage-panel').count(), 0);
  await button('PC-aa · aa').click();
  await page.getByText(/正在控制：PC-aa/).waitFor();
  sessions.pop();
  await page.evaluate(() => window.events.onmessage({data: JSON.stringify({
    type:'session.closed', sessionId:'aa', reason:'agent_disconnected'
  })}));
  await page.getByText(/已重新连接 PC-aa/).waitFor();
  assert.equal(sessions[0].sessionId, 'renewed-aa');
  assert.deepEqual(sessions[0].grantedScopes, ['view_screen', 'shell_exec', 'file_transfer', 'input_control']);
  await button('远程终端').click();
  assert.doesNotMatch(await page.locator('.terminal-output').innerText(), /result-from-aa/);
  offline = true;
  await button('刷新状态').click();
  await page.locator('.banner-error').waitFor();
  assert.equal(await page.locator('.uu-code-digits').count(), 0);
  await page.getByText(/诊断服务暂时不可用/).waitFor();
  assert.equal(diagnosticCount, 1);
  assert.deepEqual(errors, []);
});
