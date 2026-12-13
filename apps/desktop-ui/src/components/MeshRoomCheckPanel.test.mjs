import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { createRequire } from 'node:module';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

const { chromium } = createRequire(import.meta.url)(process.env.NEXDESK_PLAYWRIGHT_MODULE || 'playwright');
const dist = process.env.NEXDESK_UI_DIST ?? fileURLToPath(new URL('../../dist', import.meta.url));

test('the room check sends explicit scoped consent and displays recovery after release', { timeout: 30_000 }, async (t) => {
  const browser = await chromium.launch(process.env.NEXDESK_CHROME ? { executablePath: process.env.NEXDESK_CHROME } : {});
  t.after(() => browser.close());
  const page = await browser.newPage();
  page.setDefaultTimeout(8000);
  const pageErrors = [];
  page.on('pageerror', (error) => pageErrors.push(error.message));
  page.on('console', (entry) => { if (entry.type() === 'error') pageErrors.push(entry.text()); });
  await page.addInitScript(() => {
    window.EventSource = class { close() {} };
    window.WebSocket = class { close() {} };
  });

  const online = {
    embedded: true, running: true, roomId: 'room-1', state: 'Running', virtualIpv4: '10.144.144.10',
    peers: [{
      id: 'friend', ipv4: '10.144.144.11', hostname: 'Friend', isLocal: false, isP2P: true, tunnel: 'udp',
      rxBytes: '-', txBytes: '-', latencyMs: null, lossRate: '-', cost: 'p2p', natType: '',
    }],
  };
  let room = online;
  let check = null;
  const starts = [];
  const stops = [];
  await page.route('**/*', async (route) => {
    const request = route.request();
    const pathname = new URL(request.url()).pathname;
    if (pathname === '/' || pathname.startsWith('/assets/')) {
      const asset = pathname === '/' ? 'index.html' : pathname.slice(1);
      const contentType = pathname === '/' ? 'text/html' : asset.endsWith('.js') ? 'application/javascript' : 'text/css';
      return route.fulfill({ body: await readFile(path.join(dist, asset)), contentType });
    }
    const reply = (json) => route.fulfill({ json });
    const status = () => ({ check, roomExited: !room.running, exitAddressRemoved: room.running ? null : true });
    if (pathname === '/api/status') return reply({ activeSessions: [], connectedToSignaling: false });
    if (pathname === '/api/devices') return reply({ devices: [] });
    if (pathname === '/api/audit') return reply({ events: [] });
    if (pathname === '/api/saved-hosts') return reply({ hosts: [] });
    if (pathname === '/api/mesh/status') return reply(room);
    if (pathname === '/api/mesh/room-check') return reply(status());
    if (pathname === '/api/mesh/room-check/start') {
      const start = request.postDataJSON();
      starts.push(start);
      check = {
        id: `check-${starts.length}`, roomId: 'room-1', peerId: 'friend', peerIpv4: '10.144.144.11', port: 24642, state: 'waiting',
        expiresAt: new Date(Date.now() + 90_000).toISOString(), peerConfirmed: false,
        versionMatches: null, modsMatch: null, broadcastAllowed: false,
        broadcastReceived: false, broadcastDelivered: false, socketReleased: false, detail: null,
      };
      return reply({ check, pairingCode: start.mode === 'offer' ? '0123456789ABCDEF0123456789ABCDEF' : null });
    }
    if (pathname === '/api/mesh/room-check/stop') {
      stops.push(request.postDataJSON());
      check = { ...check, state: 'stopped', socketReleased: true };
      return reply(status());
    }
    if (pathname === '/api/mesh/rooms/disconnect') {
      room = { embedded: true, running: false, roomId: '', state: 'Stopped', peers: [] };
      return reply(room);
    }
    return reply({});
  });

  await page.goto('http://127.0.0.1:21795/');
  const button = (name) => page.getByRole('button', { name, exact: true });
  try {
    // The online indicator adds its title after the first status refresh.
    await page.getByRole('button', {name: /^异地游戏联机(?:\s*虚拟局域网在线)?$/}).click();
  } catch (error) {
    assert.deepEqual(pageErrors, []);
    throw new Error(await page.locator('body').innerText(), { cause: error });
  }
  await button('联机实测').click();
  const start = button('创建配对码并等待');
  await page.getByLabel('游戏及版本分支').fill('Example Game');
  await page.getByLabel('游戏版本号').fill('1.2.3');
  await page.getByLabel('游戏已配置的 UDP 端口').fill('24642');
  await page.getByLabel('本机使用无模组配置').check();
  assert.equal(await start.isDisabled(), true);
  await page.getByLabel(/确认这是游戏配置的 UDP 端口/).check();
  assert.equal(await button('加入这次实测').isDisabled(), true);
  await page.getByLabel(/允许在当前虚拟网段/).check();
  await start.click();
  await button('复制配对码给队友').waitFor();
  assert.deepEqual(starts, [{
    roomId: 'room-1', peerId: 'friend', port: 24642, game: 'Example Game', version: '1.2.3',
    mods: '', noMods: true, consent: true, allowBroadcast: true, mode: 'offer', code: '',
  }]);

  check = { ...check, state: 'testing', peerConfirmed: true, versionMatches: true, modsMatch: false,
    broadcastAllowed: true, broadcastReceived: true, broadcastDelivered: true };
  await page.getByText(/广播发送 · 队友已确认收到/).waitFor();
  assert.equal(await page.getByLabel(/双方在游戏里进入同一局/).isDisabled(), true);
  await button('结束实测并释放端口').click();
  await page.getByText(/已释放测试端口/).waitFor();
  assert.deepEqual(stops, [{ id: 'check-1' }]);
  assert.equal(await page.getByLabel(/双方在游戏里进入同一局/).isEnabled(), true);

  const join = button('加入这次实测');
  const pairingCode = 'ABCDEF0123456789ABCDEF0123456789';
  await page.getByLabel('队友的配对码').fill(pairingCode);
  assert.equal(await join.isDisabled(), true);
  await page.getByLabel(/确认这是游戏配置的 UDP 端口/).check();
  await join.click();
  await page.getByText('等待队友同意并配对').waitFor();
  assert.deepEqual(starts[1], { ...starts[0], mode: 'join', code: pairingCode, allowBroadcast: false });
  await button('结束实测并释放端口').click();
  await page.getByText(/已释放测试端口/).waitFor();

  await button('联机大厅').click();
  await button('断开房间').click();
  await button('联机实测').click();
  await page.getByText(/原虚拟 IPv4 已从 NexDesk 网卡移除/).waitFor();
  assert.equal(await page.getByLabel(/退出联机房间后/).isEnabled(), true);
  assert.deepEqual(pageErrors, []);
});
