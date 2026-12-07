import { createHash, randomBytes, randomUUID, timingSafeEqual } from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { ALL_PERMISSION_SCOPES, type PermissionScope, type TrustedControllerSummary } from '@nexdesk/protocol';

interface TrustedControllerRecord extends TrustedControllerSummary {
  tokenHash: string;
}

interface AgentIdentity {
  deviceId: string;
  trustIdentity: string;
}

export function agentDataDir(override?: string): string {
  return override ?? process.env.NEXDESK_AGENT_DATA_DIR ?? (
    process.platform === 'win32' && process.env.APPDATA
      ? path.join(process.env.APPDATA, 'NexDesk', 'agent')
      : path.join(os.homedir(), '.nexdesk', 'agent')
  );
}

function isMissing(error: unknown): boolean {
  return (error as NodeJS.ErrnoException).code === 'ENOENT';
}

function hashToken(token: string): string {
  return createHash('sha256').update(token).digest('hex');
}

function writeJson(file: string, data: unknown, createOnly = false): void {
  fs.mkdirSync(path.dirname(file), { recursive: true, mode: 0o700 });
  const temp = `${file}.${randomUUID()}.tmp`;
  try {
    fs.writeFileSync(temp, JSON.stringify(data), { encoding: 'utf8', mode: 0o600 });
    if (createOnly) fs.linkSync(temp, file);
    else fs.renameSync(temp, file);
  } finally {
    fs.rmSync(temp, { force: true });
  }
}

export function loadAgentIdentity(directory: string): AgentIdentity {
  const file = path.join(directory, 'identity.json');
  const read = (): AgentIdentity => JSON.parse(fs.readFileSync(file, 'utf8')) as AgentIdentity;
  let existing: AgentIdentity | undefined;
  try {
    existing = read();
  } catch (error) {
    if (!isMissing(error)) throw error;
  }
  if (existing && typeof existing.deviceId === 'string' && existing.deviceId &&
      typeof existing.trustIdentity === 'string' && /^[0-9a-f]{64}$/.test(existing.trustIdentity)) {
    return existing;
  }

  const identity = {
    deviceId: typeof existing?.deviceId === 'string' && existing.deviceId ? existing.deviceId : 'dev-' + randomUUID(),
    trustIdentity: randomBytes(32).toString('hex'),
  };
  try {
    writeJson(file, identity, !existing);
  } catch (error) {
    if ((error as NodeJS.ErrnoException).code === 'EEXIST') return read();
    throw error;
  }
  return identity;
}

function toSummary({ tokenHash: _tokenHash, ...record }: TrustedControllerRecord): TrustedControllerSummary {
  return { ...record, scopes: [...record.scopes] };
}

function isTrustRecord(value: unknown): value is TrustedControllerRecord {
  if (!value || typeof value !== 'object') return false;
  const record = value as Partial<TrustedControllerRecord>;
  return typeof record.trustId === 'string' && typeof record.controllerId === 'string' &&
    typeof record.controllerLabel === 'string' && typeof record.tokenHash === 'string' &&
    /^[0-9a-f]{64}$/.test(record.tokenHash) && Array.isArray(record.scopes) &&
    record.scopes.every((scope) => ALL_PERMISSION_SCOPES.includes(scope)) &&
    typeof record.grantedAt === 'number' &&
    (record.lastUsedAt === undefined || typeof record.lastUsedAt === 'number');
}

export class TrustStore {
  private readonly file: string;

  constructor(directory: string) {
    this.file = path.join(directory, 'trusted-controllers.json');
  }

  private read(): TrustedControllerRecord[] {
    try {
      const records: unknown = JSON.parse(fs.readFileSync(this.file, 'utf8'));
      if (!Array.isArray(records) || !records.every(isTrustRecord)) {
        throw new Error('长期信任配置无效');
      }
      return records;
    } catch (error) {
      if (isMissing(error)) return [];
      throw error;
    }
  }

  issueGrant(controllerId: string, controllerLabel: string, scopes: PermissionScope[]): {
    record: TrustedControllerSummary;
    trustToken: string;
  } {
    const trustToken = randomBytes(32).toString('hex');
    const record: TrustedControllerRecord = {
      trustId: `trust_${randomUUID()}`,
      controllerId,
      controllerLabel,
      tokenHash: hashToken(trustToken),
      scopes: [...scopes],
      grantedAt: Date.now(),
    };
    const records = this.read().filter((entry) => entry.controllerId !== controllerId);
    writeJson(this.file, [...records, record]);
    return { record: toSummary(record), trustToken };
  }

  verifyToken(controllerId: string, trustToken: string): TrustedControllerSummary | undefined {
    const hash = Buffer.from(hashToken(trustToken), 'hex');
    const records = this.read();
    const record = records.find((entry) => entry.controllerId === controllerId &&
      timingSafeEqual(Buffer.from(entry.tokenHash, 'hex'), hash));
    if (!record) return undefined;
    record.lastUsedAt = Date.now();
    writeJson(this.file, records);
    return toSummary(record);
  }

  list(): TrustedControllerSummary[] {
    return this.read().map(toSummary);
  }

  revoke(trustIdOrControllerId: string): TrustedControllerSummary[] {
    const records = this.read();
    const isTrustId = records.some((record) => record.trustId === trustIdOrControllerId);
    const matches = (record: TrustedControllerRecord): boolean =>
      (isTrustId ? record.trustId : record.controllerId) === trustIdOrControllerId;
    const revoked = records.filter(matches);
    if (revoked.length) writeJson(this.file, records.filter((record) => !matches(record)));
    return revoked.map(toSummary);
  }
}
