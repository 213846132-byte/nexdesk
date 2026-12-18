import assert from 'node:assert/strict';
import { after, before, test } from 'node:test';
import { createRequire } from 'node:module';
import { fileURLToPath } from 'node:url';
import { build } from 'vite';

const require = createRequire(import.meta.url);
const { chromium } = require(process.env.NEXDESK_PLAYWRIGHT_MODULE || 'playwright');
const root = fileURLToPath(new URL('../../', import.meta.url));
let browser;
let bundle;

before(async () => {
  const result = await build({
    root, configFile: false, logLevel: 'error',
    define: { 'process.env.NODE_ENV': '"production"' },
    plugins: [{
      name: 'canvas-test-entry',
      resolveId(id) { if (id.endsWith('canvas-test-entry')) return '\0canvas-test-entry'; },
      load(id) {
        if (id !== '\0canvas-test-entry') return;
        return `import React from 'react';
          import { createRoot } from 'react-dom/client';
          import { RemoteDesktopCanvas } from '/src/components/RemoteDesktopCanvas.tsx';
          import { GatewayApi } from '/src/api.ts';
          const root = createRoot(document.body.appendChild(document.createElement('div')));
          window.mountCanvas = props => {
            props.api = Object.assign(new GatewayApi(), props.api);
            window.switchSession = session => root.render(React.createElement(RemoteDesktopCanvas, { ...props, session }));
            window.switchSession(props.session);
          };`;
      },
    }],
    build: { write: false, lib: { entry: 'canvas-test-entry', name: 'CanvasTest', formats: ['iife'] } },
  });
  bundle = (Array.isArray(result) ? result[0] : result).output[0].code;
  browser = await chromium.launch(process.env.NEXDESK_CHROME ? { executablePath: process.env.NEXDESK_CHROME } : {});
});
after(() => browser?.close());

async function fixture(t, legacy = false, transport = 'direct-lan', channel = false) {
  const page = await browser.newPage();
  t.after(() => page.close());
  await page.route('http://canvas.test/', route => route.fulfill({
    contentType: 'text/html',
    body: '<style>canvas{width:320px;height:180px;object-fit:contain}</style>',
  }));
  await page.goto('http://canvas.test/');
  await page.clock.install();
  await page.addScriptTag({ content: bundle });
  await page.evaluate(({ old, transport, channel }) => {
    const log = window.calls = [];
    window.sockets = [];
    window.inputs = [];
    window.acks = [];
    window.notices = [];
    window.WebSocket = class {
      static OPEN = 1;
      readyState = 1;
      constructor(url) {
        this.url = new URL(url);
        if (!this.url.pathname.endsWith('/input')) { window.sockets.push(this); return; }
        window.inputSocket = this;
        queueMicrotask(() => {
          if (channel) this.onmessage?.({ data: JSON.stringify({ type: 'input.ready', window: 48 }) });
          else this.onerror?.();
        });
      }
      close() { this.readyState = 3; }
      send(data) {
        if (this !== window.inputSocket) { this.lastMessage = data; return; }
        const frame = JSON.parse(data);
        window.inputs.push({ ...frame, time: Date.now(), path: this.url.pathname });
        setTimeout(() => {
          if (this.readyState !== 1) return;
          window.acks.push({ seq: frame.seq, time: Date.now() });
          this.onmessage?.({ data: JSON.stringify({ type: 'input.ack', seq: frame.seq }) });
        }, 600);
      }
    };
    window.VideoDecoder = class {
      constructor({ output }) { this.output = output; this.decodeQueueSize = 0; }
      configure() { this.state = 'configured'; }
      close() { this.state = 'closed'; }
      decode() {
        if (window.dropDecoded) return;
        const frame = document.createElement('canvas');
        frame.displayWidth = frame.width = 320;
        frame.displayHeight = frame.height = 180;
        frame.close = () => {};
        this.output(frame);
      }
    };
    window.EncodedVideoChunk = class {};
    window.packet = () => {
      const bytes = new Uint8Array(26);
      bytes.set([78,88,86,49,1]);
      const header = new DataView(bytes.buffer);
      header.setUint16(5,320,true); header.setUint16(7,180,true);
      header.setUint32(13,9,true); bytes.set([0,0,0,1,103,66,224,31,0],17);
      window.sockets.at(-1).onmessage?.({ data: bytes.buffer });
    };
    window.monitors = [
      { index: 0, name: 'A', primary: true, x: 0, y: 0, width: 1920, height: 1080, refreshRate: 144 },
      { index: 1, name: 'B', primary: false, x: -1280, y: 0, width: 1280, height: 720 },
    ];
    const jpeg = document.createElement('canvas');
    jpeg.width = 320; jpeg.height = 180;
    const base64 = jpeg.toDataURL('image/jpeg').split(',')[1];
    window.mountCanvas({
      api: { rpc: async (_, method, params) => {
        log.push([method, params]);
        if (old && ['net.ping', 'input.state'].includes(method)) throw new Error('unknown method');
        if (method === 'screen.displays') return { displays: window.monitors };
        if (method === 'screen.capture') return { mimeType: 'image/jpeg', base64 };
        if (method === 'net.ping' && window.slowPing) await new Promise(done => setTimeout(done, 250));
        if (method === 'input.scroll' && window.blockWheel) {
          window.blockWheel = false;
          await new Promise(done => { window.resumeWheel = done; });
        }
        if (method === 'input.state' && window.blockInput) {
          window.blockInput = false;
          await new Promise(done => { window.unblock = done; });
        }
        return { ok: true, capabilities: { relativeMove: true, xButtons: true } };
      } },
      session: { sessionId: 'mock', device: { platform: 'win32' }, grantedScopes: ['view_screen','input_control'], transport },
      privacyEnabled: false, onTogglePrivacy() {}, onOpenHighRefresh() {}, onNotice(text) { window.notices.push(text); },
    });
  }, { old: legacy, transport, channel });
  await page.waitForFunction(() => window.sockets.length && document.querySelectorAll('select').length === 2);
  await page.evaluate(() => window.packet());
  await page.locator('canvas').waitFor({ state: 'visible' });
  return page;
}

test('held input, capture outside the box, bounded moves, double click, focus release', async t => {
  const page = await fixture(t);
  const rect = await page.locator('canvas').boundingBox();
  const x = rect.x + 20, y = rect.y + 20;
  await page.mouse.move(x, y);
  await page.mouse.down();
  await page.keyboard.down('Control');
  await page.evaluate(() => { window.blockInput = true; });
  await page.mouse.move(x + 10, y);
  await page.waitForFunction(() => typeof window.unblock === 'function');
  await page.mouse.move(rect.x + rect.width + 10, y, { steps: 24 });
  await page.mouse.up();
  await page.evaluate(() => window.unblock());
  await page.keyboard.up('Control');
  await page.mouse.dblclick(x, y);
  await page.keyboard.down('Shift');
  await page.evaluate(() => window.dispatchEvent(new Event('blur')));
  await page.waitForFunction(() => window.calls.some(([m,p]) => m === 'input.state' && p.events.some(e => e.kind === 'release')));
  const calls = await page.evaluate(() => window.calls);
  const events = calls.filter(([m]) => m === 'input.state').flatMap(([,p]) => p.events);
  const buttons = events.filter(e => e.kind === 'button');
  assert.deepEqual(buttons.map(e => e.down), [true,false,true,false,true,false]);
  assert.equal(buttons[1].x, 1919);
  assert.ok(events.filter(e => e.kind === 'move').length < 10);
  assert.deepEqual(events.filter(e => e.kind === 'key').map(e => [e.scan,e.down]), [[29,true],[29,false],[42,true]]);
  assert.ok(!calls.some(([m]) => m === 'input.click'));
});

test('legacy double click produces exactly two single clicks', async t => {
  const page = await fixture(t, true);
  await page.locator('canvas').dblclick();
  await page.keyboard.type('q');
  const calls = await page.evaluate(() => window.calls);
  const clicks = calls.filter(([m]) => m === 'input.click');
  assert.equal(clicks.length, 2);
  assert.ok(clicks.every(([,p]) => !p.doubleClick));
  assert.ok(calls.some(([m,p]) => m === 'input.type' && p.text === 'q'));
});

test('relay quality tiers change the actual encoder request, and JPEG continues while reconnecting', async t => {
  const page = await fixture(t, false, 'relay');
  for (const [profile, width, bitrate] of [['smooth','960','2000'], ['balanced','1600','6000'], ['sharp','2560','12000']]) {
    await page.getByLabel('画质').selectOption(profile);
    const params = await page.evaluate(() => Object.fromEntries(window.sockets.at(-1).url.searchParams));
    assert.deepEqual([params.maxWidth, params.bitrateKbps], [width, bitrate]);
  }
  await page.evaluate(() => { window.packet(); window.sockets.at(-1).onclose(); });
  await page.waitForFunction(() => window.calls.some(([m]) => m === 'screen.capture'));
  await page.clock.runFor(5200);
  const before = await page.evaluate(() => window.calls.filter(([m]) => m === 'screen.capture').length);
  await page.clock.runFor(500);
  assert.ok(await page.evaluate(() => window.calls.filter(([m]) => m === 'screen.capture').length) > before);
});

test('drawn FPS, stalled stream, JPEG backup, H.264 recovery, monitor removal and adaptation', async t => {
  const page = await fixture(t);
  // Reset counters and the stream watchdog.
  await page.getByText('实时画面', { exact: true }).click();
  await page.getByText('已暂停', { exact: true }).first().click();
  await page.evaluate(() => { window.packet(); window.dropDecoded = true; for (let i=0;i<20;i++) window.packet(); });
  await page.clock.runFor(1050);
  assert.match(await page.locator('.pill.cyan').innerText(), /^1 FPS/);
  await page.clock.runFor(4200);
  assert.equal(await page.evaluate(() => window.sockets.at(-1).lastMessage), '{"type":"keyframe"}');
  await page.clock.runFor(4000);
  await page.waitForFunction(() => window.calls.some(([m]) => m === 'screen.capture'));
  await page.clock.runFor(5500);
  await page.evaluate(() => { window.dropDecoded = false; window.packet(); });
  await page.waitForFunction(() => document.querySelector('.pill.cyan').textContent.includes('H.264'));
  const before = await page.evaluate(() => window.calls.filter(([m]) => m === 'screen.capture').length);
  await page.clock.runFor(800);
  assert.equal(await page.evaluate(() => window.calls.filter(([m]) => m === 'screen.capture').length), before);
  await page.locator('select').nth(1).selectOption('1');
  assert.equal(await page.evaluate(() => window.sockets.at(-1).url.searchParams.get('displayIndex')), '1');
  await page.evaluate(() => { window.monitors.pop(); window.slowPing = true; });
  await page.clock.runFor(5500);
  await page.waitForFunction(() => document.querySelectorAll('select').length === 1, null, { timeout: 12000 });
  await page.clock.runFor(8500);
  assert.equal(await page.evaluate(() => window.sockets.at(-1).url.searchParams.get('displayIndex')), '0');
  assert.match(await page.locator('select option:checked').innerText(), /流畅/);
});

test('high refresh requests the selected direct display rate and downgrades after failure', async t => {
  const page = await fixture(t);
  await page.getByLabel('画质').selectOption('game');
  assert.equal(await page.evaluate(() => window.sockets.at(-1).url.searchParams.get('fps')), '144');
  await page.evaluate(() => window.sockets.at(-1).onclose());
  await page.waitForFunction(() => window.sockets.at(-1).url.searchParams.get('fps') === '120', null, {timeout: 3000});
  assert.equal(await page.getByLabel('画质').inputValue(),'game120');
  await page.evaluate(() => window.sockets.at(-1).onclose());
  await page.waitForFunction(() => window.sockets.at(-1).url.searchParams.get('fps') === '60', null, {timeout: 3000});
  assert.equal(await page.getByLabel('画质').inputValue(),'balanced');
});

test('blur invalidates dequeued input even when an earlier RPC is still in flight', async t => {
  const page = await fixture(t);
  const canvas = page.locator('canvas');
  await canvas.click();
  await page.evaluate(() => { window.blockInput = window.blockWheel = true; });
  await page.keyboard.down('Shift');
  await page.waitForFunction(() => typeof window.unblock === 'function');
  await canvas.evaluate(el => {
    const rect = el.getBoundingClientRect();
    for (let i = 0; i < 3; i++) el.dispatchEvent(new WheelEvent('wheel', {bubbles:true, deltaY:120, clientX:rect.x + 30, clientY:rect.y + 30}));
    window.unblock();
  });
  await page.waitForFunction(() => typeof window.resumeWheel === 'function', null, { timeout: 3000 });
  await page.evaluate(() => { window.dispatchEvent(new Event('blur')); window.resumeWheel(); });
  await page.waitForFunction(() => window.calls.some(([m,p]) => m === 'input.state' && p.events.some(e => e.kind === 'release')));
  assert.equal(await page.evaluate(() => window.calls.filter(([m]) => m === 'input.scroll').length), 1);
});

async function relayFixture(t, channel = true) {
  const page = await fixture(t, false, 'relay', channel);
  await page.clock.pauseAt(new Date(await page.evaluate(() => Date.now() + 500)));
  const rect = await page.locator('canvas').boundingBox();
  await page.mouse.move(rect.x + 20, rect.y + 20);
  await page.mouse.down();
  return { page, rect };
}

async function wheels(page, count) {
  await page.locator('canvas').evaluate((el, count) => {
    const rect = el.getBoundingClientRect();
    for (let i = 0; i < count; i++) el.dispatchEvent(new WheelEvent('wheel', {
      bubbles: true, deltaY: 120, clientX: rect.x + 30, clientY: rect.y + 30,
    }));
  }, count);
}

test('600 ms relay streams drag, modifiers, scroll and release in FIFO order before first reply', async t => {
  const { page, rect } = await relayFixture(t);
  await page.keyboard.down('Control');
  for (let i = 1; i <= 60; i++) {
    await page.mouse.move(rect.x + 20 + i * 3, rect.y + 20);
    await page.clock.runFor(16);
    if (i % 10 === 0) await wheels(page, 1);
  }
  await page.keyboard.up('Control');
  await page.mouse.up();
  await page.keyboard.down('Shift');
  await page.evaluate(() => window.dispatchEvent(new Event('blur')));
  await page.clock.runFor(610);
  const { inputs, acks, calls } = await page.evaluate(() => ({ inputs, acks, calls }));
  assert.equal(acks.length, inputs.length);
  assert.equal(acks[0].time - inputs[0].time, 600);
  assert.equal(inputs.filter(f => f.time < acks[0].time).length, 42);
  assert.ok(inputs.every((f, i) => f.seq === i + 1 && f.path === '/api/sessions/mock/input'));
  const events = inputs.flatMap(f => f.params.events ?? [f.method]);
  assert.deepEqual(events.filter(e => e.kind === 'key').map(e => [e.scan,e.down]), [[29,true],[29,false],[42,true]]);
  assert.deepEqual(events.filter(e => e.kind === 'button').map(e => e.down), [true,false]);
  const moves = events.slice(events.findIndex(e => e.kind === 'button' && e.down) + 1,
    events.findIndex(e => e.kind === 'button' && !e.down)).filter(e => e.kind === 'move');
  assert.equal(moves.length, 60);
  assert.ok(moves.every((e,i) => !i || e.x > moves[i-1].x));
  assert.equal(events.filter(e => e === 'input.scroll').length, 6);
  assert.equal(events.at(-1).kind, 'release');
  assert.equal(calls.filter(([m]) => m.startsWith('input.')).length, 1); // HTTP probe only
});

test('video interruption releases held input while retaining the independent input socket', async t => {
  const { page } = await relayFixture(t);
  await page.keyboard.down('Shift');
  await page.evaluate(() => window.sockets.at(-1).onclose());
  assert.deepEqual(await page.evaluate(() => inputs.at(-1).params.events), [{ kind: 'release' }]);
  assert.equal(await page.evaluate(() => inputSocket.readyState), 1);
});

test('saturated relay reserves a release slot and cancels unsent writes on blur', async t => {
  const { page } = await relayFixture(t);
  await wheels(page, 80);
  assert.equal(await page.evaluate(() => inputs.length), 48);
  await page.evaluate(() => window.dispatchEvent(new Event('blur')));
  assert.deepEqual(await page.evaluate(() => inputs[48].params.events), [{ kind: 'release' }]);
  await page.clock.runFor(1250);
  assert.equal(await page.evaluate(() => inputs.length), 49);
});

test('lost relay discards queued events, does not replay writes, then accepts fresh serial input', async t => {
  const { page } = await relayFixture(t);
  await page.keyboard.down('Shift');
  await wheels(page, 80);
  await page.evaluate(() => { inputSocket.close(); inputSocket.onclose(); });
  await page.mouse.up();
  await page.keyboard.down('Shift'); // A repeat from before disconnect must not re-press it.
  await page.keyboard.up('Shift');
  await page.clock.runFor(1800);
  assert.equal(await page.evaluate(() => calls.filter(([m]) => m.startsWith('input.')).length), 1);
  assert.match(await page.evaluate(() => notices.at(-1)), /未重发/);
  await page.keyboard.press('a');
  const events = await page.evaluate(() => calls.filter(([m]) => m === 'input.state').flatMap(([,p]) => p.events));
  assert.deepEqual(events.map(e => [e.kind,e.scan,e.down]), [['probe',undefined,undefined],['key',30,true],['key',30,false]]);
});

test('session switch releases the previous owner and starts a distinct input sequence', async t => {
  const { page } = await relayFixture(t);
  await page.keyboard.down('Shift');
  await page.evaluate(() => window.switchSession({
    sessionId: 'second', device: { platform: 'win32' }, grantedScopes: ['view_screen','input_control'], transport: 'relay',
  }));
  await page.waitForFunction(() => inputSocket.url.pathname.endsWith('/second/input'), null, { polling: 10, timeout: 2000 });
  const frames = await page.evaluate(() => inputs);
  assert.equal(frames.at(-1).path, '/api/sessions/mock/input');
  assert.deepEqual(frames.at(-1).params.events, [{ kind: 'release' }]);
  await page.evaluate(() => window.packet());
  await page.locator('.live-stage').focus();
  await page.keyboard.press('a');
  const next = await page.evaluate(() => inputs.filter(f => f.path.endsWith('/second/input')));
  assert.deepEqual(next.map(f => f.seq), [1,2]);
});

test('relay overflow discards stale backlog, releases, and accepts new gestures', async t => {
  const { page } = await relayFixture(t);
  await wheels(page, 47 + 257);
  assert.deepEqual(await page.evaluate(() => inputs[48].params.events), [{ kind: 'release' }]);
  assert.match(await page.evaluate(() => notices.at(-1)), /输入积压/);
  await page.clock.runFor(620);
  assert.equal(await page.evaluate(() => inputs.length), 49);
  await page.keyboard.press('a');
  assert.deepEqual(await page.evaluate(() => inputs.slice(-2).map(f => f.params.events[0].down)), [true,false]);
});

test('old gateway keeps exactly one HTTP operation in flight', async t => {
  const { page } = await relayFixture(t, false);
  await page.evaluate(() => { window.blockInput = true; });
  await page.keyboard.down('Control');
  await wheels(page, 3);
  await page.keyboard.up('Control');
  assert.equal(await page.evaluate(() => calls.filter(([m]) => m === 'input.scroll').length), 0);
  await page.evaluate(() => window.unblock());
  assert.equal(await page.evaluate(() => calls.filter(([m]) => m === 'input.scroll').length), 3);
  assert.equal(await page.evaluate(() => inputs.length), 0);
});

test('direct game lock coalesces deltas, flushes on side buttons and releases on Escape', async t => {
  const page = await fixture(t, false, 'direct-rtc', true);
  await page.evaluate(() => {
    const canvas = document.querySelector('canvas');
    let lock;
    Object.defineProperty(document, 'pointerLockElement', { get: () => lock });
    canvas.requestPointerLock = async options => {
      if (options?.unadjustedMovement) throw Error('unsupported');
      lock = canvas;
      document.dispatchEvent(new Event('pointerlockchange'));
    };
    document.exitPointerLock = () => {
      lock = null;
      document.dispatchEvent(new Event('pointerlockchange'));
    };
    document.querySelector('.live-stage').requestFullscreen = async () => { throw Error('unsupported'); };
    window.pointer = (type, data) => canvas.dispatchEvent(new PointerEvent(type, {
      bubbles: true, isPrimary: true, pointerId: 1, pointerType: 'mouse', ...data,
    }));
  });
  await page.getByRole('button', { name: '游戏模式', exact: true }).click();
  await page.getByText('游戏模式 · 已锁鼠').waitFor();
  await page.evaluate(() => {
    pointer('pointermove', { movementX: 11, movementY: 3 });
    pointer('pointermove', { movementX: -4, movementY: 5 });
    pointer('pointerdown', { button: 3, buttons: 8 });
    pointer('pointermove', { button: 4, buttons: 24 });
  });
  await page.keyboard.press('Escape');
  assert.deepEqual(await page.evaluate(() => inputs.flatMap(f => f.params.events)), [
    { kind: 'move_rel', dx: 7, dy: 8 }, { kind: 'button', button: 'x1', down: true },
    { kind: 'button', button: 'x2', down: true }, { kind: 'release' },
  ]);
  await page.evaluate(() => pointer('pointerdown', { button: 0, buttons: 1 }));
  await page.getByText('游戏模式 · 已锁鼠').waitFor();
  await page.evaluate(() => pointer('pointermove', { movementX: 4, movementY: 0 }));
  await page.clock.runFor(9);
  assert.deepEqual(await page.evaluate(() => inputs.at(-1).params.events), [{ kind: 'move_rel', dx: 4, dy: 0 }]);
  assert.equal(await page.evaluate(() => sockets.at(-1).url.searchParams.get('fps')), '120');
  await page.evaluate(() => sockets.at(-1).onclose());
  await page.waitForFunction(() => sockets.at(-1).url.searchParams.get('fps') === '60', null, { timeout: 3000 });
  await page.keyboard.press('Control+Alt+g');
  await page.getByRole('button', { name: '游戏模式', exact: true }).waitFor();
});

test('desktop side clicks include coordinates and switching direct routes renews input', async t => {
  const page = await fixture(t, false, 'direct-lan', true);
  await page.locator('canvas').evaluate(canvas => {
    const { left, top } = canvas.getBoundingClientRect();
    canvas.setPointerCapture = () => {};
    for (const [type, buttons] of [['pointerdown', 16], ['pointerup', 0]]) {
      canvas.dispatchEvent(new PointerEvent(type, { bubbles: true, button: 4, buttons, pointerId: 2,
        isPrimary: true, clientX: left + 30, clientY: top + 20 }));
    }
    window.previous = inputSocket;
    switchSession({ sessionId: 'mock', device: { platform: 'win32' }, grantedScopes: ['input_control'], transport: 'direct-rtc' });
  });
  await page.waitForFunction(() => previous.readyState === 3 && previous !== inputSocket, null, { timeout: 3000 });
  const events = await page.evaluate(() => inputs.flatMap(frame => frame.params.events));
  assert.deepEqual(events.slice(0, 2).map(e => [e.button, e.down, e.x, e.y]), [
    ['x2', true, 180, 120], ['x2', false, 180, 120],
  ]);
  assert.equal(events.at(-1).kind, 'release');
});
