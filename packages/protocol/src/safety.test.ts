import test from 'node:test';
import { isDesktopInputEvent, readVideoHeader } from './messages.js';
import assert from 'node:assert/strict';
import {
  assessCommandRisk,
  formatHostForUrl,
  generateAssistCode,
  generateAssistPin,
  hasRequiredScope,
  normalizeAssistCode,
} from './safety.js';

test('safety guard blocks destructive commands and flags confirm commands', () => {
  assert.equal(assessCommandRisk('Get-Process').level, 'safe');
  assert.equal(assessCommandRisk('format C: /fs:ntfs').level, 'blocked');
  assert.equal(assessCommandRisk('bcdedit /set testsigning on').level, 'blocked');
  assert.equal(assessCommandRisk('shutdown /r /t 0').level, 'confirm');
});

test('assist code generation and normalization', () => {
  const code = generateAssistCode();
  assert.match(code, /^\d{3}-\d{3}-\d{3}$/);
  assert.equal(normalizeAssistCode(code.replace(/-/g, '')), code);
  assert.match(generateAssistPin(), /^\d{6}$/);
});

test('scope checking enforces ai_automation for non-readonly AI calls', () => {
  assert.equal(hasRequiredScope(['view_screen', 'shell_exec'], 'shell.exec', false), true);
  assert.equal(hasRequiredScope(['view_screen', 'shell_exec'], 'shell.exec', true), false);
  assert.equal(
    hasRequiredScope(['view_screen', 'shell_exec', 'ai_automation'], 'shell.exec', true),
    true,
  );
  assert.equal(hasRequiredScope(['view_screen'], 'screen.capture', true), true);
  assert.equal(hasRequiredScope(['view_screen'], 'ui.summary', true), true);
  assert.equal(hasRequiredScope(['view_screen'], 'ui.wait', true), true);
  assert.equal(hasRequiredScope(['input_control'], 'input.tap_target', true), false);
  assert.equal(hasRequiredScope(['input_control', 'ai_automation'], 'input.tap_target', true), true);
  assert.equal(hasRequiredScope(['input_control', 'ai_automation'], 'act.and_observe', true), true);
  assert.equal(hasRequiredScope(['input_control', 'ai_automation'], 'app.launch', true), true);
});

test('video RPC scope and NXV1 header match the wire format', () => {
  for (const method of ['video.start', 'video.stop', 'video.keyframe', 'nativeStream.start', 'nativeStream.stop'] as const) {
    assert.equal(hasRequiredScope(['view_screen'], method), true);
    assert.equal(hasRequiredScope(['input_control'], method), false);
  }
  const packet = Buffer.from('4e58563101000aa00578563412050000000000000165', 'hex');
  assert.deepEqual(readVideoHeader(packet), {
    keyFrame: true, width: 2560, height: 1440, timestampMs: 0x12345678, payloadLen: 5,
  });
  assert.equal(readVideoHeader(packet.subarray(0, 16)), undefined);
  packet.writeUInt32LE(0xffffffff, 13);
  assert.equal(readVideoHeader(packet), undefined);
});

test('formatHostForUrl wraps IPv6', () => {
  assert.equal(formatHostForUrl('2001:db8::1'), '[2001:db8::1]');
  assert.equal(formatHostForUrl('127.0.0.1'), '127.0.0.1');
});

test('game input keeps absolute coordinates paired and deltas bounded', () => {
  for (const button of ['left', 'middle', 'right', 'x1', 'x2']) {
    const press = { kind: 'button', button, down: true };
    assert.ok(isDesktopInputEvent(press));
    assert.ok(isDesktopInputEvent({ ...press, x: -12, y: 32 }));
    assert.ok(!isDesktopInputEvent({ ...press, x: 12 }));
  }
  assert.ok(isDesktopInputEvent({ kind: 'move_rel', dx: -4096, dy: 4096 }));
  for (const dx of [undefined, null, '1', 0.25, NaN, Infinity, -4097, 4097])
    assert.ok(!isDesktopInputEvent({ kind: 'move_rel', dx, dy: 0 }));
  assert.ok(!isDesktopInputEvent({ kind: 'button', button: 'x3', down: true }));
});
