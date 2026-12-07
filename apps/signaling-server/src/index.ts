import os from 'node:os';
import path from 'node:path';
import {
  SIGNALING_SERVER_VERSION,
  createSignalingServer,
} from './server.js';
import { formatHostForUrl } from '@nexdesk/protocol';

function maskToken(token: string): string {
  if (token === 'nexdesk-dev-token') {
    return 'nexdesk-dev-token (development default; set NEXDESK_OWNER_TOKEN in production)';
  }
  if (token.length <= 8) {
    return '********';
  }
  return `${token.slice(0, 4)}...${token.slice(-4)}`;
}

const ownerToken = process.env.NEXDESK_OWNER_TOKEN ?? 'nexdesk-dev-token';
const server = createSignalingServer({
  dataDir: process.env.NEXDESK_DATA_DIR ?? path.join(os.homedir(), '.nexdesk', 'signaling'),
});

let address: Awaited<ReturnType<typeof server.start>>;
try {
  address = await server.start();
} catch (error) {
  const message = error instanceof Error ? error.message : String(error);
  console.error(`[nexdesk] failed to start signaling server: ${message}`);
  process.exit(1);
}

const displayHost = formatHostForUrl(address.host);
console.log('');
console.log(`NexDesk signaling server v${SIGNALING_SERVER_VERSION}`);
console.log(`  HTTP      http://${displayHost}:${address.port}`);
console.log(`  WebSocket ws://${displayHost}:${address.port}/ws`);
console.log(`  Health    http://${displayHost}:${address.port}/health`);
console.log(
  `  IPv6      ${address.ipv6 ? 'enabled (dual-stack)' : 'unavailable, listening on IPv4'} (family: ${address.family})`,
);
console.log(`  ownerToken ${maskToken(ownerToken)}`);
console.log('');

let shuttingDown = false;

async function shutdown(signal: string): Promise<void> {
  if (shuttingDown) {
    return;
  }
  shuttingDown = true;
  console.log(`[nexdesk] received ${signal}, shutting down...`);
  await server.stop();
  process.exit(0);
}

process.on('SIGINT', () => {
  void shutdown('SIGINT');
});
process.on('SIGTERM', () => {
  void shutdown('SIGTERM');
});
