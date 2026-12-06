import test from 'node:test';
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
});

test('formatHostForUrl wraps IPv6', () => {
  assert.equal(formatHostForUrl('2409:8a2c::1'), '[2409:8a2c::1]');
  assert.equal(formatHostForUrl('127.0.0.1'), '127.0.0.1');
});
