export {
  DEFAULT_GATEWAY_PORT,
  DEFAULT_OWNER_TOKEN,
  DEFAULT_SERVER_URL,
  configDir,
  configPath,
  deriveControllerId,
  loadConfig,
  listSavedHosts,
  removeSavedHost,
  upsertSavedHost,
  maskToken,
  saveConfig,
} from './config.js';
export type { NexDeskConfig } from './config.js';

export {
  FILE_CHUNK_SIZE,
  NexDeskClient,
  NexDeskClientError,
  coercePermissionScopes,
  parseQuickConnectInput,
} from './client.js';
export type {
  ActiveSession,
  FilePullResult,
  FilePushResult,
  NexDeskClientEvents,
  NexDeskClientOptions,
  SessionClosedEvent,
} from './client.js';

export { createLocalGateway, findMoonlightExecutable } from './gateway.js';
export type { LocalGateway, LocalGatewayOptions } from './gateway.js';

export { parseCliArgs, renderHelp, runCli } from './cli.js';
export type { CliCommand } from './cli.js';
