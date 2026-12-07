import { promises as fs } from 'node:fs';
import path from 'node:path';
import type { AuditEvent, DeviceInfo } from '@nexdesk/protocol';

export type PersistedDevice = Pick<
  DeviceInfo,
  | 'deviceId'
  | 'name'
  | 'hostname'
  | 'platform'
  | 'arch'
  | 'osVersion'
  | 'macAddresses'
  | 'lastSeenAt'
  | 'endpoints'
  | 'stream'
>;

export interface PersistedState {
  devices: PersistedDevice[];
  auditEvents: AuditEvent[];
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
        if (!isRecord(raw)) return { devices: [], auditEvents: [] };
        return {
          devices: Array.isArray(raw.devices) ? raw.devices.filter(isPersistedDevice) : [],
          auditEvents: Array.isArray(raw.auditEvents) ? raw.auditEvents.filter(isAuditEvent).slice(0, 500) : [],
        };
      } catch (error) {
        if (isNodeError(error) && error.code === 'ENOENT') return { devices: [], auditEvents: [] };
        throw error;
      }
    },

    save(state: PersistedState): Promise<void> {
      const snapshot = JSON.stringify({
        devices: state.devices,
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

function isAuditEvent(value: unknown): value is AuditEvent {
  return isRecord(value) && typeof value.id === 'string' && typeof value.timestamp === 'number' &&
    typeof value.deviceId === 'string' && typeof value.sessionId === 'string' &&
    typeof value.actor === 'string' && typeof value.method === 'string' &&
    typeof value.summary === 'string' && typeof value.riskLevel === 'string' &&
    typeof value.status === 'string';
}

function isNodeError(error: unknown): error is NodeJS.ErrnoException {
  return error instanceof Error && 'code' in error;
}
