import crypto from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { ALL_PERMISSION_SCOPES, type AccountInfo, type SavedHostRecord } from '@nexdesk/protocol';

const LOCAL_SERVER_URL = 'ws://127.0.0.1:18790/ws';
export const DEFAULT_SERVER_URL = LOCAL_SERVER_URL;
/** 未配置的身份默认不使用开发用共享令牌。 */
export const DEFAULT_OWNER_TOKEN = '';
/** 本机控制网关默认端口。 */
export const DEFAULT_GATEWAY_PORT = 18792;

export interface NexDeskConfig {
  /** 信令服 WebSocket 地址，例如 ws://127.0.0.1:18790/ws */
  serverUrl: string;
  /** 自有设备（owned）模式的共享令牌。 */
  ownerToken: string;
  account?: AccountInfo;
  /** 本机主控显示名称，默认使用主机名。 */
  controllerLabel: string;
  controllerId: string;
  savedHosts: SavedHostRecord[];
}

type ConfigPatch = Partial<Omit<NexDeskConfig, 'ownerToken' | 'account'>> & {
  ownerToken?: string | null;
  account?: AccountInfo | null;
};
type FileConfig = Omit<ConfigPatch, 'account'> & { account?: AccountInfo; mode?: 'owned' | 'assist' };

export class NexDeskConfigError extends Error {
  constructor(message: string, options?: { cause?: unknown }) {
    super(message, options);
    this.name = 'NexDeskConfigError';
  }
}

/**
 * 配置目录：默认 `~/.nexdesk`。
 * 允许通过 `NEXDESK_CONFIG_DIR` 覆盖（测试与绿色版部署使用）。
 */
export function configDir(): string {
  const override = process.env.NEXDESK_CONFIG_DIR?.trim();
  if (override) {
    return path.resolve(override);
  }
  return path.join(os.homedir(), '.nexdesk');
}

/** 配置文件完整路径：`~/.nexdesk/config.json`。 */
export function configPath(): string {
  return path.join(configDir(), 'config.json');
}

function cleanString(value: unknown): string | undefined {
  if (typeof value !== 'string') {
    return undefined;
  }
  const trimmed = value.trim();
  return trimmed.length > 0 ? trimmed : undefined;
}

export function parseAccountInfo(value: unknown): AccountInfo | undefined {
  if (!value || typeof value !== 'object' || Array.isArray(value)) return undefined;
  const account = value as Partial<AccountInfo>;
  const userId = cleanString(account.userId);
  const username = cleanString(account.username);
  const displayName = cleanString(account.displayName);
  return userId && username && displayName ? { userId, username, displayName } : undefined;
}

function isSavedHost(value: unknown): value is SavedHostRecord {
  if (!value || typeof value !== 'object' || Array.isArray(value)) return false;
  const host = value as Partial<SavedHostRecord>;
  return typeof host.deviceId === 'string' && Boolean(host.deviceId) &&
    typeof host.name === 'string' && typeof host.hostname === 'string' &&
    typeof host.trustId === 'string' && Boolean(host.trustId) &&
    typeof host.trustToken === 'string' && Boolean(host.trustToken) &&
    Array.isArray(host.scopes) && host.scopes.every((scope) => ALL_PERMISSION_SCOPES.includes(scope)) &&
    Number.isFinite(host.pinnedAt) && (host.serverUrl === undefined || typeof host.serverUrl === 'string');
}

function firstDefined(...values: Array<string | undefined>): string | undefined {
  for (const value of values) {
    if (value !== undefined) {
      return value;
    }
  }
  return undefined;
}

/** 读取配置文件；文件不存在时返回空对象。 */
export function readConfigFile(): FileConfig {
  const filePath = configPath();
  let raw: string;
  try {
    raw = fs.readFileSync(filePath, 'utf8');
  } catch (error) {
    if ((error as NodeJS.ErrnoException).code === 'ENOENT') {
      return {};
    }
    throw new NexDeskConfigError(`无法读取配置文件 ${filePath}: ${(error as Error).message}`, {
      cause: error,
    });
  }

  let parsed: unknown;
  try {
    parsed = JSON.parse(raw);
  } catch (error) {
    throw new NexDeskConfigError(`配置文件不是合法 JSON: ${filePath}`, { cause: error });
  }
  if (parsed === null || typeof parsed !== 'object' || Array.isArray(parsed)) {
    throw new NexDeskConfigError(`配置文件结构无效（应为对象）: ${filePath}`);
  }

  const record = parsed as Record<string, unknown>;
  const result: FileConfig = {};
  const serverUrl = cleanString(record.serverUrl);
  const ownerToken = cleanString(record.ownerToken);
  const controllerLabel = cleanString(record.controllerLabel);
  if (serverUrl) {
    result.serverUrl = serverUrl;
  }
  if (ownerToken || record.ownerToken === null) {
    result.ownerToken = ownerToken ?? null;
  }
  const account = parseAccountInfo(record.account);
  if (account) result.account = account;
  if (record.mode === 'owned' || record.mode === 'assist') result.mode = record.mode;
  if (controllerLabel) {
    result.controllerLabel = controllerLabel;
  }
  const controllerId = cleanString(record.controllerId);
  if (controllerId && controllerId.length <= 128) result.controllerId = controllerId;
  if (Array.isArray(record.savedHosts)) {
    // Bind pre-serverUrl records before any switch, including switches made by environment overrides.
    result.savedHosts = record.savedHosts.filter(isSavedHost).map(host => ({
      ...host, serverUrl: host.serverUrl || serverUrl || LOCAL_SERVER_URL,
    }));
  }
  return result;
}

/**
 * 加载最终配置。优先级：显式传入 > 环境变量 > 配置文件 > 内置默认值。
 * 环境变量：`NEXDESK_SERVER`、`NEXDESK_OWNER_TOKEN`、`NEXDESK_CONTROLLER_LABEL`。
 */
export function loadConfig(overrides: Partial<NexDeskConfig> = {}): NexDeskConfig {
  const fileConfig = readConfigFile();
  const env = process.env;
  const hostedServer = cleanString(env.NEXDESK_HOSTED_SERVER);
  const configuredServer = firstDefined(cleanString(overrides.serverUrl), cleanString(env.NEXDESK_SERVER), fileConfig.serverUrl);

  const legacyLocal = !fileConfig.serverUrl && Boolean(fileConfig.ownerToken || fileConfig.savedHosts?.some(h => h.serverUrl === LOCAL_SERVER_URL) ||
    fileConfig.mode === 'owned' || cleanString(env.NEXDESK_OWNER_TOKEN) || overrides.ownerToken);
  const serverUrl = configuredServer ?? (legacyLocal ? LOCAL_SERVER_URL : hostedServer ?? DEFAULT_SERVER_URL);

  const sameServer = (fileConfig.serverUrl ?? LOCAL_SERVER_URL) === serverUrl;
  const fileToken = sameServer ? fileConfig.ownerToken : undefined;
  // A saved login or logout takes precedence over inherited legacy credentials.
  const accountToken = fileToken === null ? '' : fileToken?.startsWith('nxa_') ? fileToken : undefined;
  const environmentToken = cleanString(env.NEXDESK_SERVER) && cleanString(env.NEXDESK_SERVER) !== serverUrl
    ? undefined : cleanString(env.NEXDESK_OWNER_TOKEN);
  const localDeveloperToken = serverUrl === LOCAL_SERVER_URL && (configuredServer || legacyLocal)
    ? 'nexdesk-dev-token' : DEFAULT_OWNER_TOKEN;
  const ownerToken = overrides.ownerToken ?? accountToken ??
    firstDefined(environmentToken, fileToken ?? undefined, localDeveloperToken) ?? DEFAULT_OWNER_TOKEN;
  const account = overrides.account ?? (sameServer && ownerToken === fileConfig.ownerToken ? fileConfig.account : undefined);

  const controllerLabel =
    firstDefined(
      cleanString(overrides.controllerLabel),
      cleanString(env.NEXDESK_CONTROLLER_LABEL),
      fileConfig.controllerLabel,
      cleanString(os.hostname()),
      'NexDesk Controller',
    ) ?? 'NexDesk Controller';

  const controllerId = cleanString(overrides.controllerId) ?? fileConfig.controllerId ?? ('ctl_' + crypto.randomUUID());
  const savedHosts = overrides.savedHosts ?? (fileConfig.savedHosts ?? []).filter(host =>
    host.serverUrl === serverUrl);
  if (!fileConfig.controllerId && !overrides.controllerId) {
    writeConfigFile({ ...fileConfig, controllerId, savedHosts: fileConfig.savedHosts ?? [] });
  }
  return { serverUrl, ownerToken, controllerLabel, controllerId, savedHosts, ...(account ? { account } : {}) };
}

/**
 * 保存配置（先与磁盘上的配置文件合并，再原子写入）。
 * 注意：环境变量只影响运行时生效值，不会被写进配置文件。
 * 传入空字符串表示从配置文件中删除该项。
 */
export function saveConfig(patch: ConfigPatch): NexDeskConfig {
  const next: FileConfig = { ...readConfigFile() };
  if ('account' in patch) {
    if (patch.account) next.account = patch.account;
    else delete next.account;
  } else if (('ownerToken' in patch && patch.ownerToken !== next.ownerToken) ||
             ('serverUrl' in patch && patch.serverUrl !== next.serverUrl)) {
    delete next.account;
  }

  for (const key of ['serverUrl', 'ownerToken', 'controllerLabel', 'controllerId'] as const) {
    if (!(key in patch)) {
      continue;
    }
    const cleaned = cleanString(patch[key]);
    if (key === 'ownerToken' && patch.ownerToken === null) {
      next.ownerToken = null;
    } else if (cleaned !== undefined) {
      next[key] = cleaned;
    } else {
      delete next[key];
    }
  }

  next.controllerId ??= 'ctl_' + crypto.randomUUID();
  next.savedHosts = patch.savedHosts ?? next.savedHosts ?? [];
  writeConfigFile(next);
  return loadConfig();
}

function writeConfigFile(next: FileConfig): void {
  const directory = configDir();
  const target = configPath();
  fs.mkdirSync(directory, { recursive: true, mode: 0o700 });

  const tempPath = path.join(directory, `.config.${process.pid}.${Date.now()}.tmp`);
  const payload = `${JSON.stringify(next, null, 2)}\n`;
  try {
    fs.writeFileSync(tempPath, payload, { encoding: 'utf8', mode: 0o600 });
    fs.renameSync(tempPath, target);
  } catch (error) {
    try {
      fs.rmSync(tempPath, { force: true });
    } catch {
      // ignore cleanup failure
    }
    throw new NexDeskConfigError(`无法写入配置文件 ${target}: ${(error as Error).message}`, {
      cause: error,
    });
  }

}

export function listSavedHosts(serverUrl?: string): SavedHostRecord[] {
  const hosts = readConfigFile().savedHosts ?? [];
  return serverUrl === undefined ? hosts : hosts.filter(host => host.serverUrl === serverUrl);
}

export function upsertSavedHost(host: SavedHostRecord): void {
  const file = readConfigFile();
  const serverUrl = host.serverUrl ?? file.serverUrl ?? LOCAL_SERVER_URL;
  const hosts = (file.savedHosts ?? []).filter(entry => entry.deviceId !== host.deviceId || entry.serverUrl !== serverUrl);
  const pinDefault = !file.serverUrl && serverUrl === cleanString(process.env.NEXDESK_HOSTED_SERVER) && !file.ownerToken &&
    !hosts.some(entry => entry.serverUrl === LOCAL_SERVER_URL);
  saveConfig({savedHosts: [...hosts, {...host, serverUrl}], ...(pinDefault ? {serverUrl} : {})});
}

export function removeSavedHost(deviceId: string, serverUrl = loadConfig().serverUrl): boolean {
  const hosts = listSavedHosts();
  const remaining = hosts.filter(host => host.deviceId !== deviceId || host.serverUrl !== serverUrl);
  if (remaining.length === hosts.length) return false;
  saveConfig({ savedHosts: remaining });
  return true;
}

/**
 * 由主控标签生成稳定 controllerId（同一标签始终得到同一 ID）。
 */
export function deriveControllerId(label: string): string {
  const digest = crypto.createHash('sha256').update(label.trim().toLowerCase()).digest('hex');
  return `ctl_${digest.slice(0, 16)}`;
}

/** 用于终端展示时遮蔽令牌，避免直接泄露到日志。 */
export function maskToken(token: string): string {
  if (!token) {
    return '(empty)';
  }
  if (token.length <= 8) {
    return `${token.slice(0, 2)}****`;
  }
  return `${token.slice(0, 4)}****${token.slice(-4)}`;
}
