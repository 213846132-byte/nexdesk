import { createSocket } from 'node:dgram';
import { isIPv4 } from 'node:net';

import type { PowerWolParams, PowerWolResult } from '@nexdesk/protocol';

import { normalizeMacAddress } from './network.js';

function requireMac(mac: unknown): string {
  const normalized = typeof mac === 'string' ? normalizeMacAddress(mac) : undefined;
  if (!normalized) {
    throw new TypeError('mac 必须是有效的非零 MAC 地址，例如 00:11:22:33:44:55');
  }
  return normalized;
}

export function buildMagicPacket(mac: string): Buffer {
  const bytes = Buffer.from(requireMac(mac).replace(/:/g, ''), 'hex');
  const packet = Buffer.alloc(102, 0xff);
  for (let offset = 6; offset < packet.length; offset += bytes.length) {
    bytes.copy(packet, offset);
  }
  return packet;
}

export async function sendWakeOnLan({
  mac,
  broadcast = '255.255.255.255',
  port = 9,
}: PowerWolParams): Promise<PowerWolResult> {
  const normalizedMac = requireMac(mac);
  if (typeof broadcast !== 'string' || !isIPv4(broadcast)) {
    throw new TypeError('broadcast 必须是 IPv4 地址');
  }
  if (!Number.isInteger(port) || port < 1 || port > 65_535) {
    throw new RangeError('port 必须是 1–65535 之间的整数');
  }
  const packet = buildMagicPacket(normalizedMac);
  const socket = createSocket('udp4');
  try {
    await new Promise<void>((resolve, reject) => {
      socket.once('error', reject);
      socket.bind(0, () => {
        try {
          socket.setBroadcast(true);
          socket.send(packet, port, broadcast, (error) => error ? reject(error) : resolve());
        } catch (error) {
          reject(error);
        }
      });
    });
  } finally {
    socket.close();
  }
  return { sent: true, mac: normalizedMac, broadcast, port };
}
