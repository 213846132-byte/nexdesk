import crypto from 'node:crypto';
import type { PermissionScope, RiskLevel } from './types.js';
import type { RpcMethod } from './messages.js';

export const REQUIRED_SCOPE_BY_METHOD: Record<RpcMethod, PermissionScope> = {
  // View is required to request consent. The Windows host still must explicitly
  // authorize the audio stream itself, even for an owned or trusted session.
  'audio.status': 'view_screen',
  'audio.start': 'view_screen',
  'audio.read': 'view_screen',
  'audio.stop': 'view_screen',
  'net.ping': 'view_screen',
  'input.state': 'input_control',
  'sys.info': 'view_screen',
  'screen.displays': 'view_screen',
  'screen.capture': 'view_screen',
  'video.start': 'view_screen',
  'video.stop': 'view_screen',
  'video.keyframe': 'view_screen',
  'nativeStream.start': 'view_screen',
  'nativeStream.stop': 'view_screen',
  'ui.windows': 'view_screen',
  'ui.tree': 'view_screen',
  'ui.summary': 'view_screen',
  'ui.wait': 'view_screen',
  'net.probe': 'view_screen',
  'audit.recent': 'view_screen',
  'stream.prepare': 'view_screen',
  'stream.status': 'view_screen',
  'stream.bootstrap': 'shell_exec',
  'stream.privacy': 'input_control',
  'stream.pair_pin': 'input_control',
  'power.wol': 'shell_exec',
  'input.click': 'input_control',
  'input.move': 'input_control',
  'input.scroll': 'input_control',
  'input.type': 'input_control',
  'input.hotkey': 'input_control',
  'input.tap_target': 'input_control',
  'input.type_target': 'input_control',
  'app.launch': 'input_control',
  'act.and_observe': 'input_control',
  'clipboard.get': 'input_control',
  'clipboard.set': 'input_control',
  'fs.list': 'file_transfer',
  'fs.read': 'file_transfer',
  'fs.write': 'file_transfer',
  'fs.mkdir': 'file_transfer',
  'fs.delete': 'file_transfer',
  'fs.upload_chunk': 'file_transfer',
  'fs.download_chunk': 'file_transfer',
  'shell.exec': 'shell_exec',
};

export interface CommandRiskAssessment {
  level: RiskLevel;
  reason?: string;
}

const BLOCKED_PATTERNS: Array<{ pattern: RegExp; reason: string }> = [
  { pattern: /\bformat\s+[a-z]:/i, reason: 'Disk formatting is blocked by NexDesk safety guard' },
  { pattern: /\bdiskpart\b/i, reason: 'diskpart destructive disk operations are blocked' },
  { pattern: /\bbcdedit\b/i, reason: 'Boot configuration modification (bcdedit) is blocked' },
  { pattern: /\b(rd|rmdir)\s+\/s\s+\/q\s+["']?[a-z]:\\(windows|program files|users)?["']?\s*$/i, reason: 'Recursive deletion of system root directory is blocked' },
  { pattern: /\bremove-item\b.*\b-recurse\b.*([a-z]:\\(windows|program files)\b|\/\*)/i, reason: 'Recursive deletion of system directory is blocked' },
  { pattern: /\brm\s+-rf\s+(\/|\/\*|[a-z]:\\)/i, reason: 'Destructive recursive root deletion is blocked' },
  { pattern: /\b(set-mppreference\s+.*-disablerealtimemonitoring|wevtutil\s+cl)\b/i, reason: 'Disabling Windows Defender or clearing security logs is blocked' },
  { pattern: /\b(mimikatz|sekurlsa|lsass\.dmp|procdump.*lsass)\b/i, reason: 'Credential dumping commands are blocked' },
];

const CONFIRM_PATTERNS: Array<{ pattern: RegExp; reason: string }> = [
  { pattern: /\b(shutdown|restart-computer|stop-computer)\b/i, reason: 'System power state change (shutdown/restart)' },
  { pattern: /\breg\s+(add|delete)\s+hklm\\/i, reason: 'Modifying HKLM system registry' },
  { pattern: /\bnetsh\s+advfirewall\b/i, reason: 'Modifying Windows Firewall rules' },
  { pattern: /\b(sc\s+delete|remove-service)\b/i, reason: 'Deleting a Windows system service' },
  { pattern: /\b(takeown|icacls)\s+.*\/grant\b/i, reason: 'Changing filesystem ownership/ACL' },
];

export function assessCommandRisk(command: string): CommandRiskAssessment {
  const normalized = command.trim();
  for (const rule of BLOCKED_PATTERNS) {
    if (rule.pattern.test(normalized)) {
      return { level: 'blocked', reason: rule.reason };
    }
  }
  for (const rule of CONFIRM_PATTERNS) {
    if (rule.pattern.test(normalized)) {
      return { level: 'confirm', reason: rule.reason };
    }
  }
  return { level: 'safe' };
}

export function generateAssistCode(): string {
  // 9-digit formatted as XXX-XXX-XXX, avoiding leading zeros
  const n = crypto.randomInt(100_000_000, 999_999_999).toString();
  return `${n.slice(0, 3)}-${n.slice(3, 6)}-${n.slice(6, 9)}`;
}

export function normalizeAssistCode(code: string): string {
  const digits = code.replace(/\D/g, '');
  if (digits.length === 9) {
    return `${digits.slice(0, 3)}-${digits.slice(3, 6)}-${digits.slice(6, 9)}`;
  }
  return code.trim();
}

export function generateAssistPin(): string {
  return crypto.randomInt(100_000, 999_999).toString();
}

export function hasRequiredScope(
  grantedScopes: readonly PermissionScope[],
  method: RpcMethod,
  isAiActor = false,
): boolean {
  const required = REQUIRED_SCOPE_BY_METHOD[method];
  if (!grantedScopes.includes(required)) {
    return false;
  }
  if (isAiActor && required !== 'view_screen' && !grantedScopes.includes('ai_automation')) {
    return false;
  }
  return true;
}

export function formatHostForUrl(host: string): string {
  // Wrap raw IPv6 addresses in brackets for URLs
  if (host.includes(':') && !host.startsWith('[')) {
    return `[${host}]`;
  }
  return host;
}
