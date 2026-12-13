import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { promises as fs } from 'node:fs';
import { createRequire } from 'node:module';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { createSignalingServer } from '../../../signaling-server/dist/server.js';
import { createLocalGateway } from '../../../cli-mcp/dist/gateway.js';

const require = createRequire(import.meta.url);
const { chromium } = require(process.env.NEXDESK_PLAYWRIGHT_MODULE || 'playwright');

test('desktop account panel generates recovery codes, revokes a login and resets the password via the local gateway', async (t) => {
  const dir = await fs.mkdtemp(path.join(os.tmpdir(), 'nexdesk-account-ui-'));
  const keys = ['NEXDESK_CONFIG_DIR', 'NEXDESK_AGENT_API_PORT', 'NEXDESK_MESH_API_PORT', 'NEXDESK_CONTROLLER_LABEL'];
  const saved = keys.map((key) => process.env[key]);
  let gateway, browser;
  const server = createSignalingServer({
    port: 0, host: '127.0.0.1', dataDir: path.join(dir, 'signaling'), ownerToken: randomUUID(), logger() {},
  });
  t.after(async () => {
    await browser?.close();
    await gateway?.close();
    await server.stop();
    for (const [i, key] of keys.entries()) {
      if (saved[i] === undefined) delete process.env[key];
      else process.env[key] = saved[i];
    }
    await fs.rm(dir, { recursive: true, force: true });
  });
  const { port } = await server.start();
  process.env.NEXDESK_CONFIG_DIR = path.join(dir, 'gateway');
  // Point optional local integrations at the fixture, never at installed services.
  process.env.NEXDESK_AGENT_API_PORT = process.env.NEXDESK_MESH_API_PORT = String(port);
  process.env.NEXDESK_CONTROLLER_LABEL = '本地测试浏览器';
  gateway = await createLocalGateway({
    port: 0, host: '127.0.0.1', frontendDist: fileURLToPath(new URL('../../dist/', import.meta.url)),
    config: { serverUrl: 'ws://127.0.0.1:' + port + '/ws', ownerToken: '' }, logger() {},
  });
  async function post(base, route, body) {
    return fetch(base + route, {
      method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(body),
    });
  }
  const accountBase = 'http://127.0.0.1:' + port + '/api/accounts/';
  const username = randomUUID();
  const password = randomUUID();
  const registered = await post(gateway.url + '/api/account/', 'register', { username, password, displayName: '测试账号' });
  assert.equal(registered.status, 201);
  const second = await post(accountBase, 'login', { username, password, label: '第二台测试设备' });
  assert.equal(second.status, 200);
  const secondToken = (await second.json()).token;

  browser = await chromium.launch(process.env.NEXDESK_CHROME ? { executablePath: process.env.NEXDESK_CHROME } : {});
  const page = await browser.newPage();
  await page.route('**/*', (route) => new URL(route.request().url()).origin === new URL(gateway.url).origin
    ? route.continue() : route.abort());
  page.setDefaultTimeout(8000);
  await page.goto(gateway.url, { waitUntil: 'domcontentloaded' });
  await page.getByRole('button', {name:'查看安全提醒',exact:true}).waitFor();
  assert.equal(await page.getByText('第二台测试设备', {exact: false}).count(), 0);
  await page.getByRole('button', {name:'查看安全提醒',exact:true}).click();
  await page.getByText('新增登录：第二台测试设备', { exact: false }).waitFor();
  await page.getByRole('button', { name: '撤销登录', exact: true }).click();
  await page.getByRole('button', { name: '确认让此设备退出' }).click();
  await page.getByText('已撤销，该设备需要重新登录。').waitFor();
  const me = await fetch(accountBase + 'me', { headers: { authorization: 'Bearer ' + secondToken } });
  assert.equal(me.status, 401);
  const foreign = await fetch(gateway.url + '/api/account/security?accountId=' + randomUUID());
  assert.equal(foreign.status, 409);
  const untrusted = await fetch(gateway.url + '/api/account/security', { headers: { origin: 'https://example.invalid' } });
  assert.equal(untrusted.status, 403);
  await page.getByLabel('当前密码').fill(password);
  await page.getByRole('button', { name: '生成单次恢复码' }).click();
  const code = await page.locator('section[aria-label="账号安全"] code').innerText();
  assert.match(code, /^nxr_[0-9a-f]{48}$/);
  await page.getByRole('button', { name: '已保存，隐藏恢复码' }).click();
  await page.getByRole('button', { name: '退出登录', exact: true }).click();
  await page.getByRole('button', { name: '登录账号', exact: true }).click();
  await page.getByText('忘记密码？用恢复码找回').click();
  const newPassword = randomUUID();
  await page.getByLabel('找回账号的用户名').fill(username);
  await page.getByLabel('单次恢复码').fill(code);
  await page.getByLabel('新密码', { exact: true }).fill(newPassword);
  await page.getByLabel('再次输入新密码').fill(newPassword);
  await page.getByRole('button', { name: '重置密码', exact: true }).click();
  await page.getByText('密码已重置，所有设备已退出。请用新密码登录，再生成新的恢复码。').waitFor();
  assert.equal((await post(accountBase, 'login', { username, password })).status, 401);
  assert.equal((await post(accountBase, 'reset', { username, recoveryCode: code, newPassword: randomUUID() })).status, 401);
  await page.getByPlaceholder('用户名', { exact: true }).first().fill(username);
  await page.getByPlaceholder('密码', { exact: true }).fill(newPassword);
  await page.getByRole('button', { name: '登录并绑定本机' }).click();
  await page.getByRole('button', { name: '测试账号', exact: true }).waitFor();
});
