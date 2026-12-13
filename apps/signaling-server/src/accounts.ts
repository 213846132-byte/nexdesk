import { createHash, randomBytes, randomUUID, scryptSync, timingSafeEqual } from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import type { AccountInfo } from '@nexdesk/protocol';

export const LEGACY_OWNER_ID = '__owner__';
const TOKEN_PATTERN = /^nxa_[0-9a-f]{64}$/;

interface AccountRecord extends AccountInfo {
  salt: string;
  passwordHash: string;
  tokens: Array<{ hash: string; id: string; createdAt?: number; label?: string }>;
  recoveryHash?: string;
  alerts?: LoginAlert[];
}

interface LoginAlert {
  kind: 'login' | 'failed-logins' | 'password-reset';
  at: number;
  label?: string;
}

function withAlert(account: AccountRecord, kind: LoginAlert['kind'], label?: string): LoginAlert[] {
  return [{ kind, at: Date.now(), ...(label ? { label } : {}) }, ...(account.alerts ?? [])].slice(0, 30);
}

function publicLabel(value: unknown): string {
  if (typeof value !== 'string') return '';
  return value.replace(/[\u0000-\u001f\u007f\u202a-\u202e\u2066-\u2069]/g, '')
    .replace(/(?:nxa_|nxr_)[a-z0-9_-]+/gi, '[已隐藏]').trim().slice(0, 128);
}

// Buckets expire in insertion order. A full table fails closed for new identifiers.
class FailedAttempts {
  private readonly entries = new Map<string, { count: number; expires: number }>();

  check(key: string, limit: number): number {
    const now = Date.now();
    for (const [id, entry] of this.entries) {
      if (entry.expires > now) break;
      this.entries.delete(id);
    }
    const entry = this.entries.get(key);
    if ((entry?.count ?? 0) >= limit || (!entry && this.entries.size >= 16_384)) {
      throw new AccountError(429, '尝试过于频繁，请在 15 分钟后重试');
    }
    return entry?.count ?? 0;
  }

  fail(key: string): void {
    const entry = this.entries.get(key);
    if (entry) entry.count++;
    else this.entries.set(key, { count: 1, expires: Date.now() + 15 * 60_000 });
  }

  clear(key: string): void { this.entries.delete(key); }
}

export interface ResolvedOwner {
  ownerId: string;
  account?: AccountInfo;
}

export class AccountError extends Error {
  constructor(readonly status: number, message: string) {
    super(message);
  }
}

function sha256(token: string): string {
  return createHash('sha256').update(token).digest('hex');
}

function publicAccount({ userId, username, displayName }: AccountRecord): AccountInfo {
  return { userId, username, displayName };
}

function validPassword(value: unknown): value is string {
  return typeof value === 'string' && value.length > 0 && Buffer.byteLength(value) <= 1024;
}

export class AccountStore {
  private readonly filePath?: string;
  private accounts: AccountRecord[] = [];
  private readonly unknownSalt = randomBytes(16).toString('hex');
  private readonly attempts = new FailedAttempts();

  constructor(dataDir: string | undefined, private readonly legacyToken: string) {
    if (dataDir) this.filePath = path.join(dataDir, 'accounts.json');
  }

  load(): void {
    if (!this.filePath) return;
    try {
      const accounts: unknown = JSON.parse(fs.readFileSync(this.filePath, 'utf8'));
      if (!Array.isArray(accounts)) throw new Error('Invalid accounts.json');
      const records = accounts as AccountRecord[];
      if (records.some((record) => record.tokens.some((token) => !token.id))) {
        this.save(records.map((record) => ({
          ...record, tokens: record.tokens.map((token) => ({ ...token, id: token.id || randomUUID() })),
        })));
      } else this.accounts = records;
    } catch (error) {
      if ((error as NodeJS.ErrnoException).code !== 'ENOENT') throw error;
    }
  }

  status(): { hasAccounts: boolean; registrationOpen: boolean } {
    const hasAccounts = this.accounts.length !== 0;
    return { hasAccounts, registrationOpen: !hasAccounts || process.env.NEXDESK_ALLOW_REGISTER === '1' };
  }

  register(input: Record<string, unknown>): { account: AccountInfo; token: string } {
    if (!this.status().registrationOpen) throw new AccountError(403, '当前账号中心未开放公开注册');
    const username = typeof input.username === 'string' ? input.username.trim() : '';
    if (!username || username.length > 128 || !validPassword(input.password)) {
      throw new AccountError(400, '请输入有效的用户名和密码');
    }
    if (this.findAccount(username)) throw new AccountError(409, '用户名已存在');
    const displayName = typeof input.displayName === 'string' ? input.displayName.trim() : '';
    if (displayName.length > 128) throw new AccountError(400, '显示名称过长');

    const salt = randomBytes(16).toString('hex');
    return this.issue({
      userId: randomUUID(),
      username,
      displayName: displayName || username,
      salt,
      passwordHash: scryptSync(input.password, salt, 64).toString('hex'),
      tokens: [],
    }, input.label);
  }

  login(input: Record<string, unknown>, source: string): { account: AccountInfo; token: string } {
    const name = this.normalizedName(input.username);
    const account = this.findAccount(name);
    this.verify('login', name, source, () => this.matchesPassword(account, input.password), account);
    if (!account) throw new AccountError(401, '用户名或密码错误');
    return this.issue(account, input.label, true);
  }

  security(token: string) {
    const account = this.requireAccount(token);
    const hash = sha256(token);
    return {
      recoveryEnabled: Boolean(account.recoveryHash),
      devices: account.tokens.map((item) => ({
        id: item.id, label: publicLabel(item.label), createdAt: item.createdAt ?? null, current: item.hash === hash,
      })).reverse(),
      alerts: account.alerts ?? [],
    };
  }

  generateRecoveryCode(token: string, password: unknown, source: string): string {
    const account = this.requireAccount(token);
    this.verify('login', this.normalizedName(account.username), source, () => this.matchesPassword(account, password), account);
    const code = 'nxr_' + randomBytes(24).toString('hex');
    this.update(account, { ...account, recoveryHash: sha256(code) });
    return code;
  }

  reset(input: Record<string, unknown>, source: string): string[] {
    const name = this.normalizedName(input.username);
    const account = this.findAccount(name);
    const supplied = sha256(typeof input.recoveryCode === 'string' ? input.recoveryCode.trim() : '');
    this.verify('reset', name, source, () => timingSafeEqual(
      Buffer.from(supplied, 'hex'), Buffer.from(account?.recoveryHash ?? '0'.repeat(64), 'hex'),
    ) && Boolean(account?.recoveryHash));
    if (!account) throw new AccountError(401, '用户名或恢复码错误');
    if (!validPassword(input.newPassword)) throw new AccountError(400, '请输入有效的新密码');
    if (this.matchesPassword(account, input.newPassword)) throw new AccountError(400, '新密码须与原密码不同');
    const salt = randomBytes(16).toString('hex');
    this.update(account, {
      ...account, salt, passwordHash: scryptSync(input.newPassword, salt, 64).toString('hex'),
      recoveryHash: undefined, tokens: [], alerts: withAlert(account, 'password-reset'),
    });
    this.attempts.clear('login:user:' + sha256(name));
    return account.tokens.map((item) => item.hash);
  }

  revokeDevice(token: string, deviceId: unknown): string {
    const account = this.requireAccount(token);
    const device = account.tokens.find((item) => item.id === deviceId);
    if (!device) throw new AccountError(404, '登录设备不存在');
    if (device.hash === sha256(token)) throw new AccountError(400, '请使用退出账号来撤销本机登录');
    this.update(account, { ...account, tokens: account.tokens.filter((item) => item !== device) });
    return device.hash;
  }

  resolveOwner(token: unknown): ResolvedOwner | null {
    if (typeof token !== 'string' || !token) return null;
    if (this.legacyToken) {
      const supplied = Buffer.from(token);
      const expected = Buffer.from(this.legacyToken);
      if (supplied.length === expected.length && timingSafeEqual(supplied, expected)) {
        return { ownerId: LEGACY_OWNER_ID, account: undefined };
      }
    }
    if (!TOKEN_PATTERN.test(token)) return null;
    const hash = sha256(token);
    const record = this.accounts.find((account) => account.tokens.some((item) => item.hash === hash));
    return record ? { ownerId: record.userId, account: publicAccount(record) } : null;
  }

  revoke(token: string): boolean {
    const hash = sha256(token);
    const account = this.accounts.find((entry) => entry.tokens.some((item) => item.hash === hash));
    if (!account) return false;
    this.save(this.accounts.map((entry) => entry === account
      ? { ...account, tokens: account.tokens.filter((item) => item.hash !== hash) }
      : entry));
    return true;
  }

  private findAccount(username: string): AccountRecord | undefined {
    return this.accounts.find((entry) => entry.username.toLowerCase() === username.toLowerCase());
  }

  private normalizedName(value: unknown): string {
    return typeof value === 'string' && value.trim().length <= 128 ? value.trim().toLowerCase() : '';
  }

  private requireAccount(token: string): AccountRecord {
    const hash = sha256(token);
    const record = TOKEN_PATTERN.test(token) && this.accounts.find((entry) => entry.tokens.some((item) => item.hash === hash));
    if (!record) throw new AccountError(401, '账号令牌无效');
    return record;
  }

  private update(previous: AccountRecord, next: AccountRecord): void {
    this.save(this.accounts.map((item) => item === previous ? next : item));
  }

  private matchesPassword(account: AccountRecord | undefined, password: unknown): boolean {
    if (!validPassword(password)) return false;
    const actual = scryptSync(password, account?.salt ?? this.unknownSalt, 64);
    const expected = account ? Buffer.from(account.passwordHash, 'hex') : Buffer.alloc(64);
    return timingSafeEqual(actual, expected) && Boolean(account);
  }

  private verify(action: 'login' | 'reset', name: string, source: string, valid: () => boolean, account?: AccountRecord): void {
    const peer = action + ':peer:' + source;
    const identity = action + ':user:' + sha256(name);
    this.attempts.check(peer, 60);
    const failures = this.attempts.check(identity, 8);
    if (valid()) {
      this.attempts.clear(identity);
      return;
    }
    this.attempts.fail(peer);
    this.attempts.fail(identity);
    if (account && failures === 4) this.update(account, { ...account, alerts: withAlert(account, 'failed-logins') });
    throw new AccountError(401, action === 'reset' ? '用户名或恢复码错误' : '用户名或密码错误');
  }

  private issue(account: AccountRecord, label: unknown, login = false): { account: AccountInfo; token: string } {
    const token = 'nxa_' + randomBytes(32).toString('hex');
    const cleanLabel = publicLabel(label);
    const record = {
      ...account,
      tokens: [...account.tokens, { hash: sha256(token), id: randomUUID(), createdAt: Date.now(), ...(cleanLabel ? { label: cleanLabel } : {}) }],
      ...(login ? { alerts: withAlert(account, 'login', cleanLabel) } : {}),
    };
    this.save([...this.accounts.filter((entry) => entry !== account), record]);
    return { account: publicAccount(record), token };
  }

  private save(next: AccountRecord[]): void {
    if (this.filePath) {
      fs.mkdirSync(path.dirname(this.filePath), { recursive: true, mode: 0o700 });
      const tempPath = this.filePath + '.' + randomUUID() + '.tmp';
      try {
        fs.writeFileSync(tempPath, JSON.stringify(next), { encoding: 'utf8', mode: 0o600, flag: 'wx' });
        fs.renameSync(tempPath, this.filePath);
      } catch (error) {
        fs.rmSync(tempPath, { force: true });
        throw error;
      }
    }
    this.accounts = next;
  }
}
