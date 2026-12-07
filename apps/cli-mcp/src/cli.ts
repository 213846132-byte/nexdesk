#!/usr/bin/env node
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import type { PermissionScope, ShellExecParams } from '@nexdesk/protocol';
import {
  DEFAULT_GATEWAY_PORT,
  listSavedHosts,
  loadConfig,
  maskToken,
  saveConfig,
  type NexDeskConfig,
} from './config.js';
import {
  NexDeskClient,
  NexDeskClientError,
  coercePermissionScopes,
  parseQuickConnectInput,
  type ActiveSession,
} from './client.js';
import { createLocalGateway, findMoonlightExecutable } from './gateway.js';
import { findLocalEasyTierCore, findMeshExecutable, getMeshStatus, launchMeshUi } from './mesh.js';

export { parseQuickConnectInput } from './client.js';

const CLI_VERSION = '0.1.0';
const CLI_ACTOR = 'human:cli';

type ShellKind = NonNullable<ShellExecParams['shell']>;

export type CliCommand =
  | { kind: 'help' }
  | { kind: 'version' }
  | { kind: 'doctor' }
  | { kind: 'mesh-status'; json: boolean }
  | { kind: 'mesh-ui' }
  | { kind: 'wol'; target: string; via?: string }
  | { kind: 'stream-control'; action: 'status' | 'bootstrap' | 'privacy'; target: string; pin?: string; apply: boolean; enabled?: boolean; json: boolean }
  | { kind: 'config-show'; json: boolean }
  | { kind: 'config-set'; serverUrl?: string; ownerToken?: string; controllerLabel?: string }
  | { kind: 'devices'; json: boolean }
  | {
      kind: 'exec';
      target: string;
      pin?: string;
      command: string;
      shell?: ShellKind;
      cwd?: string;
      timeoutMs?: number;
      scopes?: PermissionScope[];
    }
  | {
      kind: 'fs-ls';
      target: string;
      pin?: string;
      remotePath: string;
      includeHidden: boolean;
      json: boolean;
      scopes?: PermissionScope[];
    }
  | {
      kind: 'fs-read';
      target: string;
      pin?: string;
      remotePath: string;
      out?: string;
      encoding: 'utf8' | 'base64';
      maxBytes?: number;
      scopes?: PermissionScope[];
    }
  | {
      kind: 'fs-write';
      target: string;
      pin?: string;
      remotePath: string;
      text?: string;
      file?: string;
      encoding: 'utf8' | 'base64';
      append: boolean;
      createDirs: boolean;
      scopes?: PermissionScope[];
    }
  | {
      kind: 'fs-push';
      target: string;
      pin?: string;
      localPath: string;
      remotePath: string;
      scopes?: PermissionScope[];
    }
  | {
      kind: 'fs-pull';
      target: string;
      pin?: string;
      remotePath: string;
      localPath: string;
      scopes?: PermissionScope[];
    }
  | {
      kind: 'screen';
      target: string;
      pin?: string;
      out?: string;
      format: 'png' | 'jpeg';
      displayIndex: number;
      quality?: number;
      maxWidth?: number;
      scopes?: PermissionScope[];
    }
  | {
      kind: 'ui-windows';
      target: string;
      pin?: string;
      json: boolean;
      scopes?: PermissionScope[];
    }
  | {
      kind: 'ui-tree';
      target: string;
      pin?: string;
      windowHandle?: string;
      maxDepth?: number;
      json: boolean;
      scopes?: PermissionScope[];
    }
  | {
      kind: 'input-click';
      target: string;
      pin?: string;
      x: number;
      y: number;
      button: 'left' | 'right' | 'middle';
      doubleClick: boolean;
      scopes?: PermissionScope[];
    }
  | {
      kind: 'input-type';
      target: string;
      pin?: string;
      text: string;
      pressEnter: boolean;
      scopes?: PermissionScope[];
    }
  | {
      kind: 'input-hotkey';
      target: string;
      pin?: string;
      keys: string[];
      scopes?: PermissionScope[];
    }
  | {
      kind: 'clipboard-get';
      target: string;
      pin?: string;
      json: boolean;
      scopes?: PermissionScope[];
    }
  | {
      kind: 'clipboard-set';
      target: string;
      pin?: string;
      text: string;
      scopes?: PermissionScope[];
    }
  | {
      kind: 'stream-prepare';
      target: string;
      pin?: string;
      fps?: number;
      width?: number;
      height?: number;
      bitrateKbps?: number;
      chroma444: boolean;
      hdr: boolean;
      virtualDisplay: boolean;
      privacyScreen: boolean;
      json: boolean;
      scopes?: PermissionScope[];
    }
  | { kind: 'gateway'; port: number; host: string; mobileAccess: boolean; accessPin?: string };

export class CliUsageError extends Error {
  constructor(message: string) {
    super(message);
    this.name = 'CliUsageError';
  }
}

type FlagKind = 'boolean' | 'value';
type FlagSpec = Record<string, FlagKind>;

interface ParsedTokens {
  values: Map<string, string | boolean>;
  positionals: string[];
}

const FLAG_ALIASES: Record<string, string> = {
  p: 'pin',
  j: 'json',
  o: 'out',
  h: 'help',
  v: 'version',
};

function tokenize(argv: string[], spec: FlagSpec): ParsedTokens {
  const values = new Map<string, string | boolean>();
  const positionals: string[] = [];
  let endOfFlags = false;

  for (let index = 0; index < argv.length; index += 1) {
    const arg = argv[index];
    if (arg === undefined) {
      continue;
    }
    if (endOfFlags || !arg.startsWith('-') || arg === '-') {
      positionals.push(arg);
      continue;
    }
    if (arg === '--') {
      endOfFlags = true;
      continue;
    }

    let name = arg.replace(/^--?/, '');
    let inlineValue: string | undefined;
    const equalsIndex = name.indexOf('=');
    if (equalsIndex >= 0) {
      inlineValue = name.slice(equalsIndex + 1);
      name = name.slice(0, equalsIndex);
    }
    const canonical = FLAG_ALIASES[name] ?? name;
    const kind = spec[canonical];
    if (!kind) {
      throw new CliUsageError(`未知选项: ${arg}`);
    }

    if (kind === 'boolean') {
      if (inlineValue !== undefined) {
        if (['true', '1', 'yes'].includes(inlineValue.toLowerCase())) {
          values.set(canonical, true);
        } else if (['false', '0', 'no'].includes(inlineValue.toLowerCase())) {
          values.set(canonical, false);
        } else {
          throw new CliUsageError(`选项 --${canonical} 只接受 true/false`);
        }
      } else {
        values.set(canonical, true);
      }
      continue;
    }

    const value = inlineValue ?? argv[++index];
    if (value === undefined) {
      throw new CliUsageError(`选项 --${canonical} 缺少参数值`);
    }
    values.set(canonical, value);
  }

  return { values, positionals };
}

function stringFlag(tokens: ParsedTokens, name: string): string | undefined {
  const value = tokens.values.get(name);
  if (typeof value !== 'string') {
    return undefined;
  }
  const trimmed = value.trim();
  return trimmed.length > 0 ? trimmed : undefined;
}

function boolFlag(tokens: ParsedTokens, name: string): boolean {
  return tokens.values.get(name) === true;
}

function positional(tokens: ParsedTokens, index: number, label: string): string {
  const value = tokens.positionals[index];
  if (value === undefined || value.length === 0) {
    throw new CliUsageError(`缺少参数: ${label}`);
  }
  return value;
}

function optionalPositionals(tokens: ParsedTokens, from: number): string[] {
  return tokens.positionals.slice(from);
}

function parseIntOption(raw: string | undefined, label: string, min?: number, max?: number): number | undefined {
  if (raw === undefined) {
    return undefined;
  }
  const value = Number(raw);
  if (!Number.isInteger(value)) {
    throw new CliUsageError(`${label} 必须是整数: ${raw}`);
  }
  if (min !== undefined && value < min) {
    throw new CliUsageError(`${label} 不能小于 ${min}`);
  }
  if (max !== undefined && value > max) {
    throw new CliUsageError(`${label} 不能大于 ${max}`);
  }
  return value;
}

function parseScopesOption(raw: string | undefined): PermissionScope[] | undefined {
  if (!raw) {
    return undefined;
  }
  const parts = raw
    .split(',')
    .map((part) => part.trim())
    .filter((part) => part.length > 0);
  try {
    return coercePermissionScopes(parts);
  } catch (error) {
    throw new CliUsageError((error as Error).message);
  }
}

function parseShell(raw: string | undefined): ShellKind | undefined {
  if (raw === undefined) {
    return undefined;
  }
  if (raw !== 'pwsh' && raw !== 'powershell' && raw !== 'cmd') {
    throw new CliUsageError(`--shell 只支持 pwsh / powershell / cmd，收到: ${raw}`);
  }
  return raw;
}

/**
 * 解析 CLI 参数。该函数为纯函数，便于单元测试。
 */
export function parseCliArgs(argv: readonly string[]): CliCommand {
  const args = [...argv];
  const first = args[0];

  if (!first || first === 'help' || first === '--help' || first === '-h') {
    return { kind: 'help' };
  }
  if (first === 'version' || first === '--version' || first === '-v') {
    return { kind: 'version' };
  }

  const group = first;
  const rest = args.slice(1);

  switch (group) {
    case 'doctor': {
      const tokens = tokenize(rest, {});
      if (tokens.positionals.length) throw new CliUsageError('doctor 不接受额外参数');
      return { kind: 'doctor' };
    }
    case 'mesh': {
      const [action, ...flags] = rest;
      if (action !== 'status' && action !== 'ui') {
        throw new CliUsageError('用法：nexdesk mesh status [--json] 或 nexdesk mesh ui');
      }
      const tokens = tokenize(flags, action === 'status' ? { json: 'boolean' } : {});
      if (tokens.positionals.length) throw new CliUsageError(`mesh ${action} 不接受额外参数`);
      return action === 'status' ? { kind: 'mesh-status', json: boolFlag(tokens, 'json') } : { kind: 'mesh-ui' };
    }
    case 'wol': {
      const tokens = tokenize(rest, { via: 'value' });
      const target = positional(tokens, 0, '<mac-or-deviceId>');
      const via = stringFlag(tokens, 'via');
      return { kind: 'wol', target, ...(via ? { via } : {}) };
    }
    case 'config': {
      const action = rest[0];
      const tokens = tokenize(rest.slice(1), {
        server: 'value',
        token: 'value',
        label: 'value',
        json: 'boolean',
      });
      if (action === 'show' || action === undefined) {
        return { kind: 'config-show', json: boolFlag(tokens, 'json') };
      }
      if (action === 'set') {
        const serverUrl = stringFlag(tokens, 'server');
        const ownerToken = stringFlag(tokens, 'token');
        const controllerLabel = stringFlag(tokens, 'label');
        if (!serverUrl && ownerToken === undefined && !controllerLabel) {
          throw new CliUsageError('config set 至少需要 --server / --token / --label 之一');
        }
        return {
          kind: 'config-set',
          ...(serverUrl ? { serverUrl } : {}),
          ...(ownerToken !== undefined ? { ownerToken } : {}),
          ...(controllerLabel ? { controllerLabel } : {}),
        };
      }
      throw new CliUsageError(`未知 config 子命令: ${action}`);
    }

    case 'devices': {
      const tokens = tokenize(rest, { json: 'boolean' });
      if (tokens.positionals.length > 0) {
        throw new CliUsageError(`devices 不接受额外参数: ${tokens.positionals.join(' ')}`);
      }
      return { kind: 'devices', json: boolFlag(tokens, 'json') };
    }

    case 'exec': {
      const tokens = tokenize(rest, {
        pin: 'value',
        shell: 'value',
        cwd: 'value',
        timeout: 'value',
        scopes: 'value',
      });
      const target = positional(tokens, 0, '<deviceId>');
      const commandParts = optionalPositionals(tokens, 1);
      if (commandParts.length === 0) {
        throw new CliUsageError('缺少要执行的命令');
      }
      const pin = stringFlag(tokens, 'pin');
      const shell = parseShell(stringFlag(tokens, 'shell'));
      const cwd = stringFlag(tokens, 'cwd');
      const timeoutMs = parseIntOption(stringFlag(tokens, 'timeout'), '--timeout', 1_000, 3_600_000);
      const scopes = parseScopesOption(stringFlag(tokens, 'scopes'));
      return {
        kind: 'exec',
        target,
        ...(pin ? { pin } : {}),
        command: commandParts.join(' '),
        ...(shell ? { shell } : {}),
        ...(cwd ? { cwd } : {}),
        ...(timeoutMs !== undefined ? { timeoutMs } : {}),
        ...(scopes ? { scopes } : {}),
      };
    }

    case 'fs': {
      const action = rest[0];
      const tokens = tokenize(rest.slice(1), {
        pin: 'value',
        json: 'boolean',
        hidden: 'boolean',
        out: 'value',
        encoding: 'value',
        'max-bytes': 'value',
        text: 'value',
        file: 'value',
        base64: 'boolean',
        append: 'boolean',
        'no-create-dirs': 'boolean',
        scopes: 'value',
      });
      const target = positional(tokens, 0, '<deviceId>');
      const pin = stringFlag(tokens, 'pin');
      const scopes = parseScopesOption(stringFlag(tokens, 'scopes'));
      const base = {
        target,
        ...(pin ? { pin } : {}),
        ...(scopes ? { scopes } : {}),
      };

      switch (action) {
        case 'ls': {
          const remotePath = positional(tokens, 1, '<remotePath>');
          return {
            kind: 'fs-ls',
            ...base,
            remotePath,
            includeHidden: boolFlag(tokens, 'hidden'),
            json: boolFlag(tokens, 'json'),
          };
        }
        case 'read': {
          const remotePath = positional(tokens, 1, '<remotePath>');
          const encodingRaw = stringFlag(tokens, 'encoding') ?? 'utf8';
          if (encodingRaw !== 'utf8' && encodingRaw !== 'base64') {
            throw new CliUsageError('--encoding 只支持 utf8 / base64');
          }
          const out = stringFlag(tokens, 'out');
          const maxBytes = parseIntOption(stringFlag(tokens, 'max-bytes'), '--max-bytes', 1);
          return {
            kind: 'fs-read',
            ...base,
            remotePath,
            ...(out ? { out } : {}),
            encoding: encodingRaw,
            ...(maxBytes !== undefined ? { maxBytes } : {}),
          };
        }
        case 'write': {
          const remotePath = positional(tokens, 1, '<remotePath>');
          const textFlag = stringFlag(tokens, 'text');
          const trailing = optionalPositionals(tokens, 2);
          const text = textFlag ?? (trailing.length > 0 ? trailing.join(' ') : undefined);
          const file = stringFlag(tokens, 'file');
          if (text === undefined && file === undefined) {
            throw new CliUsageError('fs write 需要 --text <内容> 或 --file <本地文件>');
          }
          if (text !== undefined && file !== undefined) {
            throw new CliUsageError('--text 与 --file 不能同时使用');
          }
          return {
            kind: 'fs-write',
            ...base,
            remotePath,
            ...(text !== undefined ? { text } : {}),
            ...(file !== undefined ? { file } : {}),
            encoding: boolFlag(tokens, 'base64') ? 'base64' : 'utf8',
            append: boolFlag(tokens, 'append'),
            createDirs: !boolFlag(tokens, 'no-create-dirs'),
          };
        }
        case 'push': {
          const localPath = positional(tokens, 1, '<localPath>');
          const remotePath = positional(tokens, 2, '<remotePath>');
          return { kind: 'fs-push', ...base, localPath, remotePath };
        }
        case 'pull': {
          const remotePath = positional(tokens, 1, '<remotePath>');
          const localPath = positional(tokens, 2, '<localPath>');
          return { kind: 'fs-pull', ...base, remotePath, localPath };
        }
        default:
          throw new CliUsageError(`未知 fs 子命令: ${action ?? '(缺失)'}`);
      }
    }

    case 'screen': {
      const tokens = tokenize(rest, {
        pin: 'value',
        out: 'value',
        format: 'value',
        display: 'value',
        quality: 'value',
        'max-width': 'value',
        scopes: 'value',
      });
      const target = positional(tokens, 0, '<deviceId>');
      const format = stringFlag(tokens, 'format') ?? 'png';
      if (format !== 'png' && format !== 'jpeg') {
        throw new CliUsageError('--format 只支持 png / jpeg');
      }
      const pin = stringFlag(tokens, 'pin');
      const out = stringFlag(tokens, 'out');
      const scopes = parseScopesOption(stringFlag(tokens, 'scopes'));
      const quality = parseIntOption(stringFlag(tokens, 'quality'), '--quality', 1, 100);
      const maxWidth = parseIntOption(stringFlag(tokens, 'max-width'), '--max-width', 64);
      return {
        kind: 'screen',
        target,
        ...(pin ? { pin } : {}),
        ...(out ? { out } : {}),
        format,
        displayIndex: parseIntOption(stringFlag(tokens, 'display'), '--display', 0) ?? 0,
        ...(quality !== undefined ? { quality } : {}),
        ...(maxWidth !== undefined ? { maxWidth } : {}),
        ...(scopes ? { scopes } : {}),
      };
    }

    case 'ui': {
      const action = rest[0];
      const tokens = tokenize(rest.slice(1), {
        pin: 'value',
        json: 'boolean',
        window: 'value',
        depth: 'value',
        scopes: 'value',
      });
      const target = positional(tokens, 0, '<deviceId>');
      const pin = stringFlag(tokens, 'pin');
      const scopes = parseScopesOption(stringFlag(tokens, 'scopes'));
      if (action === 'windows') {
        return {
          kind: 'ui-windows',
          target,
          ...(pin ? { pin } : {}),
          json: boolFlag(tokens, 'json'),
          ...(scopes ? { scopes } : {}),
        };
      }
      if (action === 'tree') {
        const windowHandle = stringFlag(tokens, 'window');
        const maxDepth = parseIntOption(stringFlag(tokens, 'depth'), '--depth', 1, 50);
        return {
          kind: 'ui-tree',
          target,
          ...(pin ? { pin } : {}),
          ...(windowHandle ? { windowHandle } : {}),
          ...(maxDepth ? { maxDepth } : {}),
          json: boolFlag(tokens, 'json'),
          ...(scopes ? { scopes } : {}),
        };
      }
      throw new CliUsageError(`未知 ui 子命令: ${action ?? '(缺失)'}`);
    }

    case 'input': {
      const action = rest[0];
      const tokens = tokenize(rest.slice(1), {
        pin: 'value',
        button: 'value',
        double: 'boolean',
        enter: 'boolean',
        scopes: 'value',
      });
      const target = positional(tokens, 0, '<deviceId>');
      const pin = stringFlag(tokens, 'pin');
      const scopes = parseScopesOption(stringFlag(tokens, 'scopes'));
      const base = {
        target,
        ...(pin ? { pin } : {}),
        ...(scopes ? { scopes } : {}),
      };

      if (action === 'click') {
        const x = parseIntOption(tokens.positionals[1], 'x', 0);
        const y = parseIntOption(tokens.positionals[2], 'y', 0);
        if (x === undefined || y === undefined) {
          throw new CliUsageError('用法: nexdesk input click <target> <x> <y>');
        }
        const buttonRaw = stringFlag(tokens, 'button') ?? 'left';
        if (buttonRaw !== 'left' && buttonRaw !== 'right' && buttonRaw !== 'middle') {
          throw new CliUsageError('--button 只支持 left / right / middle');
        }
        return {
          kind: 'input-click',
          ...base,
          x,
          y,
          button: buttonRaw,
          doubleClick: boolFlag(tokens, 'double'),
        };
      }
      if (action === 'type') {
        const text = optionalPositionals(tokens, 1).join(' ');
        if (text.length === 0) {
          throw new CliUsageError('用法: nexdesk input type <target> "<text>"');
        }
        return { kind: 'input-type', ...base, text, pressEnter: boolFlag(tokens, 'enter') };
      }
      if (action === 'hotkey') {
        const rawKeys = optionalPositionals(tokens, 1);
        if (rawKeys.length === 0) {
          throw new CliUsageError('用法: nexdesk input hotkey <target> ctrl+shift+s');
        }
        const keys = rawKeys
          .flatMap((item) => item.split(/[+,]/))
          .map((item) => item.trim())
          .filter((item) => item.length > 0);
        if (keys.length === 0) {
          throw new CliUsageError('热键不能为空');
        }
        return { kind: 'input-hotkey', ...base, keys };
      }
      throw new CliUsageError(`未知 input 子命令: ${action ?? '(缺失)'}`);
    }

    case 'clipboard': {
      const action = rest[0];
      const tokens = tokenize(rest.slice(1), {
        pin: 'value',
        json: 'boolean',
        text: 'value',
        scopes: 'value',
      });
      const target = positional(tokens, 0, '<deviceId>');
      const pin = stringFlag(tokens, 'pin');
      const scopes = parseScopesOption(stringFlag(tokens, 'scopes'));
      if (action === 'get') {
        return {
          kind: 'clipboard-get',
          target,
          ...(pin ? { pin } : {}),
          json: boolFlag(tokens, 'json'),
          ...(scopes ? { scopes } : {}),
        };
      }
      if (action === 'set') {
        const text = stringFlag(tokens, 'text') ?? optionalPositionals(tokens, 1).join(' ');
        if (text.length === 0) {
          throw new CliUsageError('用法: nexdesk clipboard set <target> "<text>"');
        }
        return {
          kind: 'clipboard-set',
          target,
          ...(pin ? { pin } : {}),
          text,
          ...(scopes ? { scopes } : {}),
        };
      }
      throw new CliUsageError(`未知 clipboard 子命令: ${action ?? '(缺失)'}`);
    }

    case 'stream': {
      const action = rest[0];
      const tokens = tokenize(rest.slice(1), {
        pin: 'value',
        fps: 'value',
        width: 'value',
        height: 'value',
        bitrate: 'value',
        '444': 'boolean',
        hdr: 'boolean',
        virtual: 'boolean',
        privacy: 'boolean',
        apply: 'boolean',
        on: 'boolean',
        off: 'boolean',
        json: 'boolean',
        scopes: 'value',
      });
      if (action === 'status' || action === 'bootstrap' || action === 'privacy') {
        const target = positional(tokens, 0, '<target>');
        const pin = stringFlag(tokens, 'pin');
        if (action === 'privacy' && boolFlag(tokens, 'on') === boolFlag(tokens, 'off')) {
          throw new CliUsageError('stream privacy 必须且只能指定 --on 或 --off');
        }
        if (action !== 'bootstrap' && boolFlag(tokens, 'apply')) throw new CliUsageError('--apply 只适用于 stream bootstrap');
        return { kind: 'stream-control', action, target, ...(pin ? { pin } : {}), apply: boolFlag(tokens, 'apply'), ...(action === 'privacy' ? { enabled: boolFlag(tokens, 'on') } : {}), json: boolFlag(tokens, 'json') };
      }
      if (action !== 'prepare') {
        throw new CliUsageError(`未知 stream 子命令: ${action ?? '(缺失)'}`);
      }
      const target = positional(tokens, 0, '<deviceId>');
      const pin = stringFlag(tokens, 'pin');
      const scopes = parseScopesOption(stringFlag(tokens, 'scopes'));
      const fps = parseIntOption(stringFlag(tokens, 'fps'), '--fps', 1, 480);
      const width = parseIntOption(stringFlag(tokens, 'width'), '--width', 320, 16_384);
      const height = parseIntOption(stringFlag(tokens, 'height'), '--height', 200, 16_384);
      const bitrateKbps = parseIntOption(
        stringFlag(tokens, 'bitrate'),
        '--bitrate',
        500,
        500_000,
      );
      return {
        kind: 'stream-prepare',
        target,
        ...(pin ? { pin } : {}),
        ...(fps !== undefined ? { fps } : {}),
        ...(width !== undefined ? { width } : {}),
        ...(height !== undefined ? { height } : {}),
        ...(bitrateKbps !== undefined ? { bitrateKbps } : {}),
        chroma444: boolFlag(tokens, '444'),
        hdr: boolFlag(tokens, 'hdr'),
        virtualDisplay: boolFlag(tokens, 'virtual'),
        privacyScreen: boolFlag(tokens, 'privacy'),
        json: boolFlag(tokens, 'json'),
        ...(scopes ? { scopes } : {}),
      };
    }

    case 'gateway': {
      const tokens = tokenize(rest, { port: 'value', host: 'value', 'mobile-access': 'boolean', 'access-pin': 'value' });
      if (tokens.positionals.length > 0) {
        throw new CliUsageError(`gateway 不接受额外参数: ${tokens.positionals.join(' ')}`);
      }
      return {
        kind: 'gateway',
        port: parseIntOption(stringFlag(tokens, 'port'), '--port', 1, 65_535) ?? DEFAULT_GATEWAY_PORT,
        host: stringFlag(tokens, 'host') ?? '127.0.0.1',
        mobileAccess: boolFlag(tokens, 'mobile-access'),
        ...(stringFlag(tokens, 'access-pin') ? { accessPin: stringFlag(tokens, 'access-pin') } : {}),
      };
    }

    default:
      throw new CliUsageError(`未知命令: ${group}`);
  }
}

export function renderHelp(): string {
  return `NexDesk 本机控制器 CLI v${CLI_VERSION}

用法:
  nexdesk config show [--json]
  nexdesk config set --server <ws://...> --token <ownerToken> [--label <name>]
  nexdesk devices [--json]
  nexdesk doctor
  nexdesk mesh status [--json]
  nexdesk mesh ui
  nexdesk wol <mac-or-deviceId> --via <onlineDeviceId>
  nexdesk exec <deviceId|assistCode> "<command>" [--pin <pin>] [--shell pwsh|powershell|cmd] [--cwd <dir>] [--timeout <ms>]
  nexdesk fs ls <target> <remotePath> [--hidden] [--json] [--pin <pin>]
  nexdesk fs read <target> <remotePath> [--out <file>] [--encoding utf8|base64] [--max-bytes <n>] [--pin <pin>]
  nexdesk fs write <target> <remotePath> (--text <content> | --file <localPath>) [--base64] [--append] [--pin <pin>]
  nexdesk fs push <target> <localPath> <remotePath> [--pin <pin>]
  nexdesk fs pull <target> <remotePath> <localPath> [--pin <pin>]
  nexdesk screen <target> [--out <file.png>] [--format png|jpeg] [--display 0] [--quality 1-100] [--pin <pin>]
  nexdesk ui windows <target> [--json] [--pin <pin>]
  nexdesk ui tree <target> [--window <handle>] [--depth <n>] [--json] [--pin <pin>]
  nexdesk input click <target> <x> <y> [--button left|right|middle] [--double] [--pin <pin>]
  nexdesk input type <target> "<text>" [--enter] [--pin <pin>]
  nexdesk input hotkey <target> ctrl+shift+s [--pin <pin>]
  nexdesk clipboard get <target> [--json] [--pin <pin>]
  nexdesk clipboard set <target> "<text>" [--pin <pin>]
  nexdesk stream prepare <target> [--fps 120] [--width 2560] [--height 1440] [--bitrate 80000] [--444] [--hdr] [--virtual] [--privacy] [--json] [--pin <pin>]
  nexdesk stream status <target> [--pin <pin>] [--json]
  nexdesk stream bootstrap <target> [--apply] [--pin <pin>]
  nexdesk stream privacy <target> --on|--off [--pin <pin>]
  nexdesk gateway [--port 18792] [--host 127.0.0.1] [--mobile-access] [--access-pin <pin>]

说明:
  · 临时协助可传 --pin，也可以粘贴带引号的“识别码 验证码”。已固定的设备可直接使用 deviceId。
  · 否则 <target> 视为自有设备 deviceId，走自有会话（connectOwned）。
  · 所有命令结束会自动优雅断开会话并关闭连接。
  · 环境变量: NEXDESK_SERVER / NEXDESK_OWNER_TOKEN / NEXDESK_CONTROLLER_LABEL / NEXDESK_CONFIG_DIR`;
}

function describeConfig(config: NexDeskConfig, json: boolean): string {
  if (json) {
    return JSON.stringify(
      {
        serverUrl: config.serverUrl,
        ownerToken: config.ownerToken,
        controllerLabel: config.controllerLabel,
      },
      null,
      2,
    );
  }
  return [
    `serverUrl:       ${config.serverUrl}`,
    `ownerToken:      ${maskToken(config.ownerToken)}`,
    `controllerLabel: ${config.controllerLabel}`,
  ].join('\n');
}

function formatError(error: unknown): string {
  if (error instanceof NexDeskClientError) {
    const risk = error.riskLevel ? ` [risk=${error.riskLevel}]` : '';
    return `${error.code}${risk}: ${error.message}`;
  }
  return error instanceof Error ? error.message : String(error);
}

async function createClient(): Promise<NexDeskClient> {
  const config = loadConfig();
  const client = new NexDeskClient({
    serverUrl: config.serverUrl,
    ownerToken: config.ownerToken,
    controllerLabel: config.controllerLabel,
    controllerId: config.controllerId,
    defaultActor: CLI_ACTOR,
  });
  try {
    await client.connect();
    return client;
  } catch (error) {
    await client.close().catch(() => undefined);
    throw error;
  }
}

const SCOPES_BY_COMMAND: Partial<Record<CliCommand['kind'], PermissionScope[]>> = {
  exec: ['shell_exec'],
  'fs-ls': ['file_transfer'],
  'fs-read': ['file_transfer'],
  'fs-write': ['file_transfer'],
  'fs-push': ['file_transfer'],
  'fs-pull': ['file_transfer'],
  screen: ['view_screen'],
  'ui-windows': ['view_screen'],
  'ui-tree': ['view_screen'],
  'input-click': ['input_control'],
  'input-type': ['input_control'],
  'input-hotkey': ['input_control'],
  'clipboard-get': ['input_control'],
  'clipboard-set': ['input_control'],
  'stream-prepare': ['view_screen'],
  'stream-control': ['view_screen', 'input_control', 'shell_exec'],
};

interface SessionCommand {
  target: string;
  pin?: string;
  scopes?: PermissionScope[];
}

async function withSession<T>(
  command: CliCommand & SessionCommand,
  action: (client: NexDeskClient, session: ActiveSession) => Promise<T>,
): Promise<T> {
  const client = await createClient();
  let session: ActiveSession | undefined;
  try {
    const scopes = command.scopes ?? SCOPES_BY_COMMAND[command.kind];
    const quick = command.pin
      ? { assistCode: command.target, pin: command.pin }
      : parseQuickConnectInput(command.target);
    const host = listSavedHosts().find((entry) => entry.deviceId === command.target &&
      (!entry.serverUrl || entry.serverUrl === client.serverUrl));
    if (quick) {
      session = await client.connectAssist(quick.assistCode, quick.pin, scopes);
    } else if (host) {
      session = await client.connectTrusted(host.deviceId, host.trustToken, scopes);
    } else {
      session = await client.connectOwned(command.target, scopes);
    }
    return await action(client, session);
  } finally {
    if (session) {
      await client.disconnect(session.sessionId, 'CLI 命令执行完毕').catch(() => undefined);
    }
    await client.close().catch(() => undefined);
  }
}

function formatDeviceLine(device: {
  online: boolean;
  name: string;
  deviceId: string;
  mode: string;
  platform: string;
  hostname: string;
}): string {
  const state = device.online ? 'ONLINE ' : 'OFFLINE';
  return `${state}  ${device.name}  [${device.deviceId}]  mode=${device.mode}  platform=${device.platform}  host=${device.hostname}`;
}

async function execute(command: CliCommand): Promise<number> {
  switch (command.kind) {
    case 'help': {
      console.log(renderHelp());
      return 0;
    }
    case 'version': {
      console.log(CLI_VERSION);
      return 0;
    }
    case 'doctor': {
      const config = loadConfig();
      const interfaces = Object.values(os.networkInterfaces()).flatMap((items) => items ?? []);
      const publicIpv6 = interfaces.some((item) => !item.internal && item.family === 'IPv6' && !/^(fe80:|fc|fd)/i.test(item.address));
      let health = false;
      let healthDetail = '';
      try {
        const endpoint = new URL(config.serverUrl);
        endpoint.protocol = endpoint.protocol === 'wss:' ? 'https:' : 'http:';
        endpoint.pathname = '/health';
        endpoint.search = '';
        endpoint.hash = '';
        const response = await fetch(endpoint, { signal: AbortSignal.timeout(2_500) });
        health = response.ok;
        healthDetail = `HTTP ${response.status}`;
      } catch (error) { healthDetail = (error as Error).message; }
      const findOnPath = (names: string[]): string | undefined => {
        for (const entry of (process.env.PATH ?? '').split(path.delimiter)) for (const name of names) {
          const candidate = path.join(entry, name);
          if (fs.existsSync(candidate)) return candidate;
        }
        return undefined;
      };
      const moonlight = findMoonlightExecutable().executable;
      const easyTier = findLocalEasyTierCore();
      const mesh = findMeshExecutable();
      const repoRootFromCli = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../../..');
      const winBridgeCandidates = [
        process.env.NEXDESK_WINBRIDGE_PATH,
        path.resolve(repoRootFromCli, 'native/NexDesk.WinBridge/bin/Release/net6.0-windows/NexDesk.WinBridge.exe'),
        path.resolve(repoRootFromCli, 'native/NexDesk.WinBridge/bin/Debug/net6.0-windows/NexDesk.WinBridge.exe'),
        path.resolve(process.cwd(), 'native/NexDesk.WinBridge/bin/Release/net6.0-windows/NexDesk.WinBridge.exe'),
      ].filter((item): item is string => !!item);
      const winBridge = winBridgeCandidates.find((item) => fs.existsSync(item));
      const mcpScript = fileURLToPath(new URL('./mcp.js', import.meta.url));
      const checks = [
        { name: 'IPv6', ok: publicIpv6, detail: publicIpv6 ? '检测到非链路本地 IPv6' : '未检测到公网/ULA IPv6' },
        { name: 'Signaling /health', ok: health, detail: healthDetail },
        { name: 'Apollo', ok: !!(process.env.NEXDESK_APOLLO_PATH && fs.existsSync(process.env.NEXDESK_APOLLO_PATH)) || !!findOnPath(['Apollo.exe']), detail: '检查 NEXDESK_APOLLO_PATH / PATH' },
        { name: 'Moonlight', ok: !!moonlight, detail: moonlight ?? '未找到可执行文件' },
        { name: 'EasyTier', ok: !!easyTier, detail: easyTier ?? '未找到 easytier-core' },
        { name: 'NexDesk.Mesh.exe', ok: !!mesh, detail: mesh ?? '运行 pnpm build:mesh 或设置 NEXDESK_MESH_PATH' },
        { name: 'NexDesk.WinBridge.exe', ok: !!winBridge, detail: winBridge ?? '设置 NEXDESK_WINBRIDGE_PATH' },
        { name: 'mcp.js', ok: fs.existsSync(mcpScript), detail: mcpScript },
      ];
      for (const check of checks) console.log(`${check.ok ? 'OK' : 'FAIL'}  ${check.name}: ${check.detail}`);
      return checks.every((check) => check.ok) ? 0 : 1;
    }
    case 'mesh-status': {
      const status = await getMeshStatus();
      if (command.json) {
        console.log(JSON.stringify(status, null, 2));
      } else {
        console.log(status.running ? 'NexDesk Mesh 运行中' : 'NexDesk Mesh 未运行');
        if (status.roomTitle) console.log(`房间：${status.roomTitle}`);
        if (status.virtualIpv4) console.log(`虚拟 IPv4：${status.virtualIpv4}`);
        if (status.natType) console.log(`NAT：${status.natType}`);
        for (const peer of status.peers) {
          console.log([peer.ipv4, peer.hostname, peer.cost, peer.latencyMs === null ? '-' : `${peer.latencyMs} ms`].join('\t'));
        }
        if (status.error) console.error(status.error);
      }
      return 0;
    }
    case 'mesh-ui': {
      const result = await launchMeshUi();
      if (result.ok) console.log(result.message);
      else console.error(result.message);
      return result.ok ? 0 : 1;
    }
    case 'config-show': {
      console.log(describeConfig(loadConfig(), command.json));
      return 0;
    }
    case 'config-set': {
      const saved = saveConfig({
        ...(command.serverUrl ? { serverUrl: command.serverUrl } : {}),
        ...(command.ownerToken !== undefined ? { ownerToken: command.ownerToken } : {}),
        ...(command.controllerLabel ? { controllerLabel: command.controllerLabel } : {}),
      });
      console.log('配置已保存:');
      console.log(describeConfig(saved, false));
      return 0;
    }
    case 'devices': {
      const client = await createClient();
      try {
        const devices = await client.listDevices();
        if (command.json) {
          console.log(JSON.stringify(devices, null, 2));
        } else if (devices.length === 0) {
          console.log('当前没有在线的 NexDesk 设备。');
        } else {
          for (const device of devices) {
            console.log(formatDeviceLine(device));
          }
        }
      } finally {
        await client.close().catch(() => undefined);
      }
      return 0;
    }
    case 'gateway': {
      const gateway = await createLocalGateway({ port: command.port, host: command.host, mobileAccess: command.mobileAccess, ...(command.accessPin ? { accessPin: command.accessPin } : {}) });
      console.log(`NexDesk 本机控制网关已启动: ${gateway.url}`);
      console.log('按 Ctrl+C 停止。');
      await new Promise<void>((resolve) => {
        const stop = (): void => resolve();
        process.once('SIGINT', stop);
        process.once('SIGTERM', stop);
      });
      await gateway.close();
      return 0;
    }
    case 'exec': {
      return withSession(command, async (client, session) => {
        const result = await client.rpc(
          session.sessionId,
          'shell.exec',
          {
            command: command.command,
            ...(command.shell ? { shell: command.shell } : {}),
            ...(command.cwd ? { cwd: command.cwd } : {}),
            ...(command.timeoutMs ? { timeoutMs: command.timeoutMs } : {}),
          },
          CLI_ACTOR,
          (command.timeoutMs ?? 60_000) + 5_000,
        );
        if (result.stdout) {
          process.stdout.write(result.stdout.endsWith('\n') ? result.stdout : `${result.stdout}\n`);
        }
        if (result.stderr) {
          process.stderr.write(result.stderr.endsWith('\n') ? result.stderr : `${result.stderr}\n`);
        }
        console.error(
          `[exit=${result.exitCode} duration=${result.durationMs}ms shell=${result.shellUsed}${result.truncated ? ' truncated' : ''}]`,
        );
        return result.exitCode;
      });
    }
    case 'fs-ls': {
      return withSession(command, async (client, session) => {
        const result = await client.rpc(
          session.sessionId,
          'fs.list',
          { path: command.remotePath, includeHidden: command.includeHidden },
          CLI_ACTOR,
        );
        if (command.json) {
          console.log(JSON.stringify(result, null, 2));
          return 0;
        }
        console.log(`目录: ${result.path} (${result.entries.length} 项)`);
        for (const entry of result.entries) {
          const kind = entry.isDir ? 'DIR ' : 'FILE';
          const size = entry.isDir ? '-' : String(entry.size);
          const mtime = new Date(entry.mtimeMs).toISOString();
          console.log(`${kind}  ${size.padStart(12)}  ${mtime}  ${entry.name}`);
        }
        return 0;
      });
    }
    case 'fs-read': {
      return withSession(command, async (client, session) => {
        const result = await client.rpc(
          session.sessionId,
          'fs.read',
          {
            path: command.remotePath,
            encoding: command.encoding,
            ...(command.maxBytes ? { maxBytes: command.maxBytes } : {}),
          },
          CLI_ACTOR,
        );
        if (command.out) {
          const outPath = path.resolve(command.out);
          await fs.promises.mkdir(path.dirname(outPath), { recursive: true });
          if (result.encoding === 'base64') {
            await fs.promises.writeFile(outPath, Buffer.from(result.content, 'base64'));
          } else {
            await fs.promises.writeFile(outPath, result.content, 'utf8');
          }
          console.log(`已写入 ${outPath} (${result.size} 字节, sha256=${result.sha256.slice(0, 16)}…)`);
        } else {
          process.stdout.write(result.content);
          if (!result.content.endsWith('\n')) {
            process.stdout.write('\n');
          }
        }
        if (result.truncated) {
          console.error('[警告] 内容已按 maxBytes 截断');
        }
        return 0;
      });
    }
    case 'fs-write': {
      return withSession(command, async (client, session) => {
        let content: string;
        if (command.file) {
          const localData = await fs.promises.readFile(path.resolve(command.file));
          content = command.encoding === 'base64' ? localData.toString('base64') : localData.toString('utf8');
        } else {
          content = command.text ?? '';
        }
        const result = await client.rpc(
          session.sessionId,
          'fs.write',
          {
            path: command.remotePath,
            content,
            encoding: command.encoding,
            createDirs: command.createDirs,
            append: command.append,
          },
          CLI_ACTOR,
        );
        console.log(
          `已写入 ${result.path} (${result.bytesWritten} 字节, sha256=${result.sha256.slice(0, 16)}…)`,
        );
        return 0;
      });
    }
    case 'fs-push': {
      return withSession(command, async (client, session) => {
        const result = await client.pushFile(
          session.sessionId,
          command.localPath,
          command.remotePath,
          CLI_ACTOR,
        );
        console.log(
          `上传完成: ${result.localPath} -> ${result.remotePath} (${result.bytes} 字节, ${result.chunks} 片, sha256=${result.sha256.slice(0, 16)}…)`,
        );
        return 0;
      });
    }
    case 'fs-pull': {
      return withSession(command, async (client, session) => {
        const result = await client.pullFile(
          session.sessionId,
          command.remotePath,
          command.localPath,
          CLI_ACTOR,
        );
        console.log(
          `下载完成: ${result.remotePath} -> ${result.localPath} (${result.bytes} 字节, sha256=${result.sha256.slice(0, 16)}…${result.checksumVerified ? ', 校验通过' : ', 远端未提供校验值'})`,
        );
        return 0;
      });
    }
    case 'screen': {
      return withSession(command, async (client, session) => {
        const result = await client.rpc(
          session.sessionId,
          'screen.capture',
          {
            displayIndex: command.displayIndex,
            format: command.format,
            ...(command.quality ? { quality: command.quality } : {}),
            ...(command.maxWidth ? { maxWidth: command.maxWidth } : {}),
          },
          CLI_ACTOR,
          60_000,
        );
        const extension = command.format === 'jpeg' ? 'jpg' : 'png';
        const outPath = path.resolve(
          command.out ??
            `nexdesk-screenshot-${new Date().toISOString().replace(/[:.]/g, '-')}.${extension}`,
        );
        await fs.promises.mkdir(path.dirname(outPath), { recursive: true });
        await fs.promises.writeFile(outPath, Buffer.from(result.base64, 'base64'));
        console.log(
          `截图已保存: ${outPath} (${result.width}x${result.height}, display=${result.displayIndex}, ${result.mimeType})`,
        );
        return 0;
      });
    }
    case 'ui-windows': {
      return withSession(command, async (client, session) => {
        const result = await client.rpc(session.sessionId, 'ui.windows', {}, CLI_ACTOR);
        if (command.json) {
          console.log(JSON.stringify(result, null, 2));
          return 0;
        }
        for (const window of result.windows) {
          console.log(
            `${window.isActive ? '*' : ' '} ${window.handle}  pid=${window.pid}  ${window.processName}  ${window.title} (${window.width}x${window.height}${window.isMinimized ? ', minimized' : ''})`,
          );
        }
        return 0;
      });
    }
    case 'ui-tree': {
      return withSession(command, async (client, session) => {
        const result = await client.rpc(
          session.sessionId,
          'ui.tree',
          {
            ...(command.windowHandle ? { windowHandle: command.windowHandle } : {}),
            ...(command.maxDepth ? { maxDepth: command.maxDepth } : {}),
          },
          CLI_ACTOR,
        );
        console.log(JSON.stringify(result.root, null, 2));
        return 0;
      });
    }
    case 'input-click': {
      return withSession(command, async (client, session) => {
        await client.rpc(
          session.sessionId,
          'input.click',
          { x: command.x, y: command.y, button: command.button, doubleClick: command.doubleClick },
          CLI_ACTOR,
        );
        console.log(`已点击 (${command.x}, ${command.y}) button=${command.button}`);
        return 0;
      });
    }
    case 'input-type': {
      return withSession(command, async (client, session) => {
        await client.rpc(
          session.sessionId,
          'input.type',
          { text: command.text, pressEnter: command.pressEnter },
          CLI_ACTOR,
        );
        console.log(`已输入 ${command.text.length} 个字符${command.pressEnter ? ' 并回车' : ''}`);
        return 0;
      });
    }
    case 'input-hotkey': {
      return withSession(command, async (client, session) => {
        await client.rpc(session.sessionId, 'input.hotkey', { keys: command.keys }, CLI_ACTOR);
        console.log(`已发送热键: ${command.keys.join('+')}`);
        return 0;
      });
    }
    case 'clipboard-get': {
      return withSession(command, async (client, session) => {
        const result = await client.rpc(session.sessionId, 'clipboard.get', {}, CLI_ACTOR);
        if (command.json) {
          console.log(JSON.stringify(result, null, 2));
        } else {
          process.stdout.write(result.text);
          if (!result.text.endsWith('\n')) {
            process.stdout.write('\n');
          }
        }
        return 0;
      });
    }
    case 'clipboard-set': {
      return withSession(command, async (client, session) => {
        await client.rpc(session.sessionId, 'clipboard.set', { text: command.text }, CLI_ACTOR);
        console.log(`已写入远端剪贴板（${command.text.length} 字符）`);
        return 0;
      });
    }
    case 'stream-prepare': {
      return withSession(command, async (client, session) => {
        const result = await client.rpc(
          session.sessionId,
          'stream.prepare',
          {
            ...(command.width ? { width: command.width } : {}),
            ...(command.height ? { height: command.height } : {}),
            ...(command.fps ? { fps: command.fps } : {}),
            ...(command.bitrateKbps ? { bitrateKbps: command.bitrateKbps } : {}),
            chroma444: command.chroma444,
            hdr: command.hdr,
            useVirtualDisplay: command.virtualDisplay,
            privacyScreen: command.privacyScreen,
            clientName: 'nexdesk-cli',
          },
          CLI_ACTOR,
          120_000,
        );
        if (command.json) {
          console.log(JSON.stringify(result, null, 2));
          return 0;
        }
        console.log(`串流准备: ${result.ready ? 'READY' : 'NOT READY'}${result.reason ? ` (${result.reason})` : ''}`);
        if (result.recommendedEndpoint) {
          const endpoint = result.recommendedEndpoint;
          console.log(`推荐节点: ${endpoint.kind} ${endpoint.host}:${endpoint.port}`);
        }
        if (result.moonlightArgs.length > 0) {
          console.log(`Moonlight 参数: ${result.moonlightArgs.join(' ')}`);
        }
        if (result.directControlUrl) {
          console.log(`直连控路: ${result.directControlUrl}`);
        }
        return result.ready ? 0 : 1;
      });
    }
    case 'stream-control': {
      return withSession(command, async (client, session) => {
        if (command.action === 'status') {
          const result = await client.rpc(session.sessionId, 'stream.status', {}, CLI_ACTOR);
          console.log(JSON.stringify(result, null, 2));
          return 0;
        }
        if (command.action === 'bootstrap') {
          const result = await client.rpc(session.sessionId, 'stream.bootstrap', { dryRun: !command.apply, configureFirewall: command.apply }, CLI_ACTOR, 120_000);
          console.log(JSON.stringify(result, null, 2));
          return 0;
        }
        const result = await client.rpc(session.sessionId, 'stream.privacy', { enabled: command.enabled! }, CLI_ACTOR);
        console.log(JSON.stringify(result, null, 2));
        return 0;
      });
    }
    case 'wol': {
      const client = await createClient();
      let session: ActiveSession | undefined;
      try {
        const macPattern = /^(?:[0-9a-f]{2}[:-]){5}[0-9a-f]{2}$/i;
        let mac = command.target;
        const devices = await client.listDevices();
        if (!macPattern.test(mac)) {
          const device = devices.find((item) => item.deviceId === command.target);
          if (!device) throw new Error(`找不到设备 ${command.target}`);
          mac = device.macAddresses?.[0] ?? '';
          if (!mac) throw new Error(`设备 ${command.target} 没有上报 MAC 地址`);
        }
        const senderId = command.via ?? devices.find((item) => item.online && item.deviceId !== command.target)?.deviceId;
        if (!senderId) throw new Error('没有可用的在线发送设备；请使用 --via <onlineDeviceId> 指定');
        session = await client.connectOwned(senderId, ['view_screen', 'shell_exec']);
        const result = await client.rpc(session.sessionId, 'power.wol', { mac }, CLI_ACTOR);
        console.log(JSON.stringify(result, null, 2));
        return 0;
      } finally {
        if (session) await client.disconnect(session.sessionId, 'CLI WOL 完成').catch(() => undefined);
        await client.close().catch(() => undefined);
      }
    }
    default: {
      const exhaustive: never = command;
      throw new Error(`未实现的命令: ${JSON.stringify(exhaustive)}`);
    }
  }
}

/** CLI 主入口，返回进程退出码。 */
export async function runCli(argv: readonly string[] = process.argv.slice(2)): Promise<number> {
  let parsed: CliCommand;
  try {
    parsed = parseCliArgs(argv);
  } catch (error) {
    if (error instanceof CliUsageError) {
      console.error(`参数错误: ${error.message}\n`);
      console.error(renderHelp());
      return 2;
    }
    throw error;
  }

  try {
    return await execute(parsed);
  } catch (error) {
    console.error(`错误: ${formatError(error)}`);
    return 1;
  }
}

function isMainModule(): boolean {
  const entry = process.argv[1];
  if (!entry) {
    return false;
  }
  try {
    return (
      fs.realpathSync(path.resolve(entry)) === fs.realpathSync(fileURLToPath(import.meta.url))
    );
  } catch {
    return false;
  }
}

if (isMainModule()) {
  runCli()
    .then((code) => {
      process.exitCode = code;
    })
    .catch((error: unknown) => {
      console.error(`致命错误: ${formatError(error)}`);
      process.exitCode = 1;
    });
}
