import { promises as fs } from 'node:fs';
import path from 'node:path';
import { ALL_PERMISSION_SCOPES, type AuditEvent, type DeviceInfo, type PermissionScope } from '@nexdesk/protocol';

export type PersistedDevice = Pick<
  DeviceInfo,
  | 'deviceId'
  | 'ownerId'
  | 'name'
  | 'hostname'
  | 'platform'
  | 'arch'
  | 'osVersion'
  | 'macAddresses'
  | 'lastSeenAt'
  | 'endpoints'
  | 'stream'
> & { mode?: DeviceInfo['mode']; identityHash?: string };

export interface TrustedBinding {
  trustId: string;
  deviceId: string;
  controllerId: string;
  tokenHash: string;
  scopes: PermissionScope[];
  grantedAt: number;
  identityHash: string;
}

export type PersistedAuditEvent = AuditEvent & { ownerIds?: string[] };

export interface PersistedState {
  devices: PersistedDevice[];
  trustedBindings: TrustedBinding[];
  auditEvents: PersistedAuditEvent[];
}

export interface StateStore {
  load(): Promise<PersistedState>;
  save(state: PersistedState): Promise<void>;
}

export function createStateStore(dataDir: string): StateStore {
  const filePath = path.join(dataDir, 'state.json');
  let writeQueue = Promise.resolve();

  return {
    async load(): Promise<PersistedState> {
      try {
        const raw: unknown = JSON.parse(await fs.readFile(filePath, 'utf8'));
        if (!isRecord(raw)) return { devices: [], auditEvents: [], trustedBindings: [] };
        return {
          devices: Array.isArray(raw.devices) ? raw.devices.filter(isPersistedDevice) : [],
          trustedBindings: Array.isArray(raw.trustedBindings) ? raw.trustedBindings.filter(isTrustedBinding) : [],
          auditEvents: Array.isArray(raw.auditEvents) ? raw.auditEvents.filter(isAuditEvent).slice(0, 500) : [],
        };
      } catch (error) {
        if (isNodeError(error) && error.code === 'ENOENT') return { devices: [], auditEvents: [], trustedBindings: [] };
        throw error;
      }
    },

    save(state: PersistedState): Promise<void> {
      const snapshot = JSON.stringify({
        devices: state.devices,
        trustedBindings: state.trustedBindings,
        auditEvents: state.auditEvents.slice(0, 500),
      });
      writeQueue = writeQueue.catch(() => undefined).then(async () => {
        await fs.mkdir(dataDir, { recursive: true });
        const tempPath = `${filePath}.${process.pid}.${Date.now()}.tmp`;
        try {
          await fs.writeFile(tempPath, snapshot, { encoding: 'utf8', mode: 0o600 });
          await fs.rename(tempPath, filePath);
        } catch (error) {
          await fs.rm(tempPath, { force: true }).catch(() => undefined);
          throw error;
        }
      });
      return writeQueue;
    },
  };
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function isPersistedDevice(value: unknown): value is PersistedDevice {
  return isRecord(value) &&
    typeof value.deviceId === 'string' && typeof value.name === 'string' &&
    typeof value.hostname === 'string' && typeof value.platform === 'string' &&
    typeof value.arch === 'string' && typeof value.osVersion === 'string' &&
    typeof value.lastSeenAt === 'number' && Array.isArray(value.endpoints) && isRecord(value.stream);
}

function isTrustedBinding(value: unknown): value is TrustedBinding {
  return isRecord(value) && typeof value.trustId === 'string' && typeof value.deviceId === 'string' &&
    typeof value.controllerId === 'string' && typeof value.grantedAt === 'number' &&
    typeof value.tokenHash === 'string' && /^[0-9a-f]{64}$/.test(value.tokenHash) &&
    typeof value.identityHash === 'string' && /^[0-9a-f]{64}$/.test(value.identityHash) &&
    Array.isArray(value.scopes) && value.scopes.every((scope) => ALL_PERMISSION_SCOPES.includes(scope));
}

function isAuditEvent(value: unknown): value is PersistedAuditEvent {
  return isRecord(value) && typeof value.id === 'string' && typeof value.timestamp === 'number' &&
    typeof value.deviceId === 'string' && typeof value.sessionId === 'string' &&
    typeof value.actor === 'string' && typeof value.method === 'string' &&
    typeof value.summary === 'string' && typeof value.riskLevel === 'string' &&
    typeof value.status === 'string' &&
    (value.ownerIds === undefined || (Array.isArray(value.ownerIds) && value.ownerIds.every((id) => typeof id === 'string')));
}

function isNodeError(error: unknown): error is NodeJS.ErrnoException {
  return error instanceof Error && 'code' in error;
}
