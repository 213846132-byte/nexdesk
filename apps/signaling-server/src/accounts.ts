import { createHash, randomBytes, randomUUID, scryptSync, timingSafeEqual } from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import type { AccountInfo } from '@nexdesk/protocol';

export const LEGACY_OWNER_ID = '__owner__';
const TOKEN_PATTERN = /^nxa_[0-9a-f]{64}$/;

interface AccountRecord extends AccountInfo {
  salt: string;
  passwordHash: string;
  tokens: Array<{ hash: string; label?: string }>;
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

  constructor(dataDir: string | undefined, private readonly legacyToken: string) {
    if (dataDir) this.filePath = path.join(dataDir, 'accounts.json');
  }

  load(): void {
    if (!this.filePath) return;
    try {
      const accounts: unknown = JSON.parse(fs.readFileSync(this.filePath, 'utf8'));
      if (!Array.isArray(accounts)) throw new Error('Invalid accounts.json');
      this.accounts = accounts;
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

  login(input: Record<string, unknown>): { account: AccountInfo; token: string } {
    if (typeof input.username !== 'string' || !validPassword(input.password)) {
      throw new AccountError(401, '用户名或密码错误');
    }
    const account = this.findAccount(input.username.trim());
    const actual = scryptSync(input.password, account?.salt ?? this.unknownSalt, 64);
    const expected = account ? Buffer.from(account.passwordHash, 'hex') : Buffer.alloc(64);
    if (!timingSafeEqual(actual, expected) || !account) throw new AccountError(401, '用户名或密码错误');
    return this.issue(account, input.label);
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

  private issue(account: AccountRecord, label: unknown): { account: AccountInfo; token: string } {
    const token = 'nxa_' + randomBytes(32).toString('hex');
    const cleanLabel = typeof label === 'string' ? label.trim().slice(0, 128) : '';
    const record = {
      ...account,
      tokens: [...account.tokens, { hash: sha256(token), ...(cleanLabel ? { label: cleanLabel } : {}) }],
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
