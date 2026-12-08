#!/usr/bin/env node
import { McpServer } from '@modelcontextprotocol/sdk/server/mcp.js';
import { StdioServerTransport } from '@modelcontextprotocol/sdk/server/stdio.js';
import type { CallToolResult } from '@modelcontextprotocol/sdk/types.js';
import { z } from 'zod';
import type { DeviceInfo, PermissionScope, RpcMethod, RpcMethodMap, SavedHostRecord, ScreenCaptureResult } from '@nexdesk/protocol';
import { listSavedHosts, loadConfig, readConfigFile, upsertSavedHost } from './config.js';
import {
  NexDeskClient,
  NexDeskClientError,
  coercePermissionScopes,
  pullFile,
  pushFile,
  type ActiveSession,
} from './client.js';
import { getMeshStatus } from './mesh.js';

const MCP_VERSION = '0.1.0';
const AI_ACTOR = 'ai:mcp';
const DEFAULT_RPC_TIMEOUT_MS = 30_000;
const TRANSFER_TIMEOUT_MS = 120_000;

const config = loadConfig();
const sessions = new Map<string, ActiveSession>();
let lastSessionId: string | null = null;
let client: NexDeskClient | null = null;
let connecting: Promise<NexDeskClient> | null = null;
let gatewayUrl: string | undefined;
let gatewayServerUrl: string | undefined;

interface GatewayStatus {
  serverUrl: string;
  activeSessions: ActiveSession[];
}

type SavedHostView = SavedHostRecord & { online: boolean; device?: DeviceInfo };

function isRemoteWssUrl(rawUrl: string): boolean {
  try {
    const parsed = new URL(rawUrl);
    return parsed.protocol === 'wss:' &&
      parsed.hostname !== '127.0.0.1' &&
      parsed.hostname !== 'localhost' &&
      parsed.hostname !== '::1' &&
      parsed.hostname !== '[::1]';
  } catch {
    return false;
  }
}

function gatewayMatchesConfig(statusServerUrl: string): boolean {
  if (statusServerUrl === config.serverUrl) return true;
  const configuredLocal = readConfigFile().serverUrl;
  return Boolean(configuredLocal && configuredLocal === statusServerUrl && isRemoteWssUrl(config.serverUrl));
}

async function probeGateway(): Promise<string | undefined> {
  if (process.env.NEXDESK_MCP_NO_GATEWAY === '1') return undefined;
  const url = (process.env.NEXDESK_GATEWAY_URL?.trim() || 'http://127.0.0.1:18792').replace(/\/+$/, '');
  try {
    const response = await fetch(url + '/api/status', {
      signal: AbortSignal.timeout(500),
      redirect: 'error',
    });
    if (response.status !== 200) return undefined;
    const status = await response.json() as GatewayStatus;
    if (gatewayMatchesConfig(status.serverUrl) && Array.isArray(status.activeSessions)) {
      gatewayServerUrl = status.serverUrl;
      return url;
    }
  } catch {
    // A standalone MCP client can connect even when the desktop Gateway is offline.
  }
  return undefined;
}

async function gatewayRequest<T>(path: string, body?: object, timeoutMs = 45_000): Promise<T> {
  const response = await fetch(gatewayUrl + path, {
    method: body ? 'POST' : 'GET',
    headers: {
      'X-NexDesk-Server': gatewayServerUrl ?? config.serverUrl,
      ...(body ? { 'Content-Type': 'application/json' } : {}),
    },
    body: body ? JSON.stringify(body) : undefined,
    signal: AbortSignal.timeout(timeoutMs),
    redirect: 'error',
  });
  if (!response.ok) {
    const result = await response.json().catch(() => undefined) as {
      error?: { code?: string; message?: string; riskLevel?: 'confirm' | 'blocked' };
    } | undefined;
    const error = result?.error;
    throw new NexDeskClientError(
      error?.code ?? 'GATEWAY_HTTP_ERROR',
      error?.message ?? `Gateway HTTP ${response.status}`,
      { riskLevel: error?.riskLevel },
    );
  }
  return await response.json() as T;
}

async function getGatewaySessions(): Promise<ActiveSession[]> {
  const status = await gatewayRequest<GatewayStatus>('/api/status');
  if (!gatewayMatchesConfig(status.serverUrl)) {
    throw new NexDeskClientError('GATEWAY_SERVER_CHANGED', 'Gateway 已切换到其他信令服');
  }
  gatewayServerUrl = status.serverUrl;
  return status.activeSessions;
}

function log(message: string): void {
  // MCP stdio 模式下 stdout 专用于协议，所有日志必须走 stderr。
  console.error(`[nexdesk-mcp] ${message}`);
}

function createClient(): NexDeskClient {
  const instance = new NexDeskClient({
    serverUrl: config.serverUrl,
    ownerToken: config.ownerToken,
    controllerLabel: config.controllerLabel,
    controllerId: config.controllerId,
    defaultActor: AI_ACTOR,
  });

  instance.on('sessionClosed', (info) => {
    sessions.delete(info.sessionId);
    if (lastSessionId === info.sessionId) {
      const remaining = [...sessions.keys()];
      lastSessionId = remaining.length > 0 ? (remaining[remaining.length - 1] ?? null) : null;
    }
    log(`会话已关闭: ${info.sessionId} (${info.reason})`);
  });
  instance.on('trust.granted', (grant) => {
    upsertSavedHost({
      deviceId: grant.deviceId,
      name: grant.deviceName,
      hostname: grant.hostname,
      trustId: grant.trustId,
      trustToken: grant.trustToken,
      scopes: grant.scopes,
      pinnedAt: grant.grantedAt,
      serverUrl: instance.serverUrl,
    });
  });
  instance.on('audit', (event) => {
    log(
      `audit ${event.status} ${event.method} actor=${event.actor} risk=${event.riskLevel} ${event.summary}`,
    );
  });
  instance.on('disconnected', (info) => {
    log(`信令连接断开: code=${info.code} reason=${info.reason || '(none)'}`);
  });
  instance.on('error', (error) => {
    log(`客户端错误: ${error.message}`);
  });

  return instance;
}

async function getClient(): Promise<NexDeskClient> {
  if (client?.connected) {
    return client;
  }
  if (connecting) {
    return connecting;
  }
  if (!client) {
    client = createClient();
  }
  const pending = client.connect().then(() => client as NexDeskClient);
  connecting = pending;
  try {
    return await pending;
  } catch (error) {
    await client?.close().catch(() => undefined);
    throw error;
  } finally {
    connecting = null;
  }
}

async function resolveSessionId(explicit?: string, activeSessions?: ActiveSession[]): Promise<string> {
  const cleaned = explicit?.trim();
  if (cleaned) return cleaned;

  const available = activeSessions ?? (gatewayUrl ? await getGatewaySessions() : [...sessions.values()]);
  if (lastSessionId && available.some((session) => session.sessionId === lastSessionId)) {
    return lastSessionId;
  }
  if (available.length === 1) return available[0]!.sessionId;
  if (available.length === 0) {
    throw new Error('当前没有活跃的 NexDesk 会话。请先连接设备。');
  }
  throw new Error(
    `存在多个活跃会话，请显式传 sessionId。可用会话: ${available.map(({ sessionId }) => sessionId).join(', ')}`,
  );
}

async function rpc<M extends RpcMethod>(
  sessionId: string,
  method: M,
  params: RpcMethodMap[M]['params'],
  timeoutMs?: number,
): Promise<RpcMethodMap[M]['result']> {
  if (gatewayUrl) {
    return gatewayRequest('/api/rpc', { sessionId, method, params, actor: AI_ACTOR, timeoutMs },
      (timeoutMs ?? DEFAULT_RPC_TIMEOUT_MS) + 10_000);
  }
  return (await getClient()).rpc(sessionId, method, params, AI_ACTOR, timeoutMs);
}

function savedHostsForServer(): SavedHostRecord[] {
  return listSavedHosts().filter((host) => !host.serverUrl || host.serverUrl === config.serverUrl);
}

async function getSavedHosts(): Promise<SavedHostView[]> {
  if (gatewayUrl) return (await gatewayRequest<{ hosts: SavedHostView[] }>('/api/saved-hosts')).hosts;

  const hosts = savedHostsForServer();
  if (hosts.length === 0) return [];
  const credentials = hosts.map(({ deviceId, trustToken }) => ({ deviceId, trustToken }));
  const devices = await getClient().then((instance) => instance.queryTrustedDevices(credentials)).catch(() => []);
  const devicesById = new Map(devices.map((device) => [device.deviceId, device]));
  return hosts.map((host) => {
    const device = devicesById.get(host.deviceId);
    return { ...host, online: device?.online ?? false, ...(device ? { device } : {}) };
  });
}

function connectedResult(session: ActiveSession, reused = false): CallToolResult {
  if (!gatewayUrl) sessions.set(session.sessionId, session);
  lastSessionId = session.sessionId;
  return textResult({ connected: true, session: summarizeSession(session), ...(reused ? { reused: true } : {}) });
}

async function connectDevice(
  kind: 'owned' | 'trusted',
  deviceId: string,
  scopes?: PermissionScope[],
): Promise<CallToolResult> {
  const available = gatewayUrl ? await getGatewaySessions() : [...sessions.values()];
  const existing = available.find((session) => session.device.deviceId === deviceId &&
    scopes?.every((scope) => session.grantedScopes.includes(scope)) !== false);
  if (existing) return connectedResult(existing, true);

  if (gatewayUrl) {
    const session = await gatewayRequest<ActiveSession & { reused?: boolean }>(
      '/api/connect/' + kind, { deviceId, scopes, reuse: true });
    return connectedResult(session, session.reused);
  }

  if (kind === 'owned') {
    return connectedResult(await (await getClient()).connectOwned(deviceId, scopes));
  }

  const host = savedHostsForServer().find((entry) => entry.deviceId === deviceId);
  if (!host) throw new NexDeskClientError('SAVED_HOST_NOT_FOUND', '此设备没有保存的信任凭据');
  return connectedResult(await (await getClient()).connectTrusted(deviceId, host.trustToken, scopes));
}

function summarizeSession(session: ActiveSession): Record<string, unknown> {
  return {
    sessionId: session.sessionId,
    mode: session.mode,
    deviceId: session.device.deviceId,
    deviceName: session.device.name,
    hostname: session.device.hostname,
    platform: session.device.platform,
    grantedScopes: session.grantedScopes,
    ...(session.directControlUrl ? { directControlUrl: session.directControlUrl } : {}),
  };
}

function formatError(error: unknown): string {
  if (error instanceof NexDeskClientError) {
    const risk = error.riskLevel ? ` (risk=${error.riskLevel})` : '';
    return `${error.code}${risk}: ${error.message}`;
  }
  return error instanceof Error ? error.message : String(error);
}

function textResult(value: unknown, isError = false): CallToolResult {
  const text = typeof value === 'string' ? value : JSON.stringify(value, null, 2);
  return {
    content: [{ type: 'text', text }],
    ...(isError ? { isError: true } : {}),
  };
}

function errorResult(error: unknown): CallToolResult {
  return textResult(`ERROR: ${formatError(error)}`, true);
}

type ToolHandler<Args> = (args: Args) => Promise<CallToolResult>;

function withToolErrors<Args>(handler: ToolHandler<Args>): ToolHandler<Args> {
  return async (args: Args): Promise<CallToolResult> => {
    try {
      return await handler(args);
    } catch (error) {
      return errorResult(error);
    }
  };
}

const scopeSchema = z.enum([
  'view_screen',
  'input_control',
  'file_transfer',
  'shell_exec',
  'ai_automation',
]);

const sessionIdSchema = z
  .string()
  .min(1)
  .optional()
  .describe('目标会话 ID。省略时使用最近一次连接的会话，或 Gateway 中唯一的活跃会话。');

function registerTools(server: McpServer): void {
  server.registerTool(
    'nexdesk_mesh_status',
    {
      title: 'NexDesk 联机状态',
      description: '读取本机 NexDesk Mesh 联机状态，包括房间、虚拟 IPv4、NAT 和节点列表。',
      inputSchema: {},
      annotations: { readOnlyHint: true },
    },
    withToolErrors(async () => textResult(await getMeshStatus())),
  );

  // ------------------------------------------------------------
  // 会话与设备
  // ------------------------------------------------------------
  server.registerTool(
    'nexdesk_list_devices',
    {
      title: 'NexDesk 设备列表',
      description:
        '列出信令服上注册的 NexDesk 设备（在线状态、平台、权限与会话占用情况）。用于发现可连接的 deviceId 或协助码。',
      inputSchema: {},
    },
    withToolErrors(async () => {
      const result = gatewayUrl
        ? await gatewayRequest<{ devices: DeviceInfo[] }>('/api/devices')
        : { devices: await (await getClient()).listDevices() };
      return textResult(result);
    }),
  );

  server.registerTool(
    'nexdesk_connect_owned',
    {
      title: '连接自有设备',
      description:
        '使用自有设备（owned）模式连接一台已注册的 NexDesk 设备，并返回 sessionId。连接成功后，后续工具可省略 sessionId。',
      inputSchema: {
        deviceId: z.string().min(1).describe('nexdesk_list_devices 返回的 deviceId'),
        scopes: z
          .array(scopeSchema)
          .optional()
          .describe(
            '可选：请求的权限范围。AI 自动化 RPC 需要包含 ai_automation；省略时由服务端授予默认范围。',
          ),
      },
    },
    withToolErrors(async ({ deviceId, scopes }) =>
      connectDevice('owned', deviceId.trim(), coercePermissionScopes(scopes))),
  );

  server.registerTool(
    'nexdesk_saved_hosts',
    {
      title: '长期信任设备列表',
      description: '列出本机已保存的长期信任设备及其在线状态和已授权权限。',
      inputSchema: {},
      annotations: { readOnlyHint: true },
    },
    withToolErrors(async () => {
      const hosts = await getSavedHosts();
      return textResult({ hosts: hosts.map(({ trustToken: _trustToken, ...host }) => host) });
    }),
  );

  server.registerTool(
    'nexdesk_connect_trusted',
    {
      title: '连接长期信任设备',
      description: '连接已保存长期信任的设备，或复用该设备已有且满足所需权限的会话。',
      inputSchema: {
        deviceId: z.string().min(1).describe('nexdesk_saved_hosts 返回的 deviceId'),
        scopes: z.array(scopeSchema).optional().describe('可选的权限范围，省略时使用信任授权范围。'),
      },
    },
    withToolErrors(async ({ deviceId, scopes }) =>
      connectDevice('trusted', deviceId.trim(), scopes)),
  );

  server.registerTool(
    'nexdesk_connect_assist',
    {
      title: '连接临时协助会话',
      description:
        '使用 9 位协助码 + 6 位 PIN 发起临时协助会话。被控端必须人工授权后才会返回 sessionId。',
      inputSchema: {
        assistCode: z.string().min(1).describe('9 位协助码，例如 123-456-789'),
        pin: z.string().min(1).describe('6 位动态 PIN'),
        scopes: z
          .array(scopeSchema)
          .optional()
          .describe(
            '可选：请求的权限范围。AI 自动化 RPC 需要 ai_automation；最终以被控端人工授权为准。',
          ),
      },
    },
    withToolErrors(async ({ assistCode, pin, scopes }) => {
      const session = gatewayUrl
        ? await gatewayRequest<ActiveSession>('/api/connect/assist', { assistCode, pin, scopes }, 105_000)
        : await (await getClient()).connectAssist(assistCode, pin, coercePermissionScopes(scopes));
      return connectedResult(session);
    }),
  );

  server.registerTool(
    'nexdesk_disconnect',
    {
      title: '断开会话',
      description: '断开指定 NexDesk 会话；省略 sessionId 时断开最近一次连接的会话。',
      inputSchema: {
        sessionId: sessionIdSchema,
        reason: z.string().optional().describe('断开原因（会写入审计日志）'),
      },
    },
    withToolErrors(async ({ sessionId, reason }) => {
      const target = await resolveSessionId(sessionId);
      const message = reason ?? 'AI 通过 MCP 主动断开';
      if (gatewayUrl) {
        await gatewayRequest('/api/disconnect', { sessionId: target, reason: message });
        if (lastSessionId === target) lastSessionId = null;
      } else {
        await (await getClient()).disconnect(target, message);
      }
      return textResult({ disconnected: true, sessionId: target });
    }),
  );

  // ------------------------------------------------------------
  // 系统与命令执行
  // ------------------------------------------------------------
  server.registerTool(
    'nexdesk_sys_info',
    {
      title: '远端系统信息',
      description: '读取远端设备的基础信息、CPU/内存占用、显示器列表与 uptime。',
      inputSchema: { sessionId: sessionIdSchema },
    },
    withToolErrors(async ({ sessionId }) => {
      const result = await rpc(await resolveSessionId(sessionId), 'sys.info', {});
      return textResult(result);
    }),
  );

  server.registerTool(
    'nexdesk_exec',
    {
      title: '远端执行命令',
      description:
        '在远端 Windows 上执行 PowerShell / CMD 命令并返回退出码、stdout、stderr。受 NexDesk 安全护栏约束：高危命令会被拦截或要求被控端确认。',
      inputSchema: {
        command: z.string().min(1).describe('要执行的命令'),
        shell: z.enum(['pwsh', 'powershell', 'cmd']).optional().describe('使用的 shell，默认由远端决定'),
        cwd: z.string().optional().describe('工作目录'),
        timeoutMs: z.number().int().min(1000).max(600000).optional().describe('命令超时（毫秒）'),
        env: z.record(z.string()).optional().describe('附加环境变量'),
        sessionId: sessionIdSchema,
      },
    },
    withToolErrors(async ({ command, shell, cwd, timeoutMs, env, sessionId }) => {
      const executionTimeout = timeoutMs ?? 120_000;
      const result = await rpc(
        await resolveSessionId(sessionId),
        'shell.exec',
        {
          command,
          ...(shell ? { shell } : {}),
          ...(cwd ? { cwd } : {}),
          ...(timeoutMs ? { timeoutMs } : {}),
          ...(env ? { env } : {}),
        },
        executionTimeout + 10_000,
      );
      return textResult(result, result.exitCode !== 0);
    }),
  );

  // ------------------------------------------------------------
  // 文件系统
  // ------------------------------------------------------------
  server.registerTool(
    'nexdesk_fs_list',
    {
      title: '远端列目录',
      description: '列出远端目录内容（名称、大小、修改时间、是否目录）。',
      inputSchema: {
        path: z.string().min(1).describe('远端目录路径'),
        includeHidden: z.boolean().optional().describe('是否包含隐藏文件'),
        sessionId: sessionIdSchema,
      },
    },
    withToolErrors(async ({ path, includeHidden, sessionId }) => {
      const result = await rpc(
        await resolveSessionId(sessionId),
        'fs.list',
        { path, ...(includeHidden !== undefined ? { includeHidden } : {}) },
      );
      return textResult(result);
    }),
  );

  server.registerTool(
    'nexdesk_fs_read',
    {
      title: '远端读文件',
      description: '读取远端文本/二进制文件。二进制可指定 encoding=base64；大文件建议用 nexdesk_fs_pull。',
      inputSchema: {
        path: z.string().min(1).describe('远端文件路径'),
        encoding: z.enum(['utf8', 'base64']).optional().describe('读取编码，默认 utf8'),
        maxBytes: z.number().int().min(1).optional().describe('最多读取字节数，超出会被截断'),
        sessionId: sessionIdSchema,
      },
    },
    withToolErrors(async ({ path, encoding, maxBytes, sessionId }) => {
      const result = await rpc(
        await resolveSessionId(sessionId),
        'fs.read',
        {
          path,
          ...(encoding ? { encoding } : {}),
          ...(maxBytes ? { maxBytes } : {}),
        },
        120_000,
      );
      return textResult(result);
    }),
  );

  server.registerTool(
    'nexdesk_fs_write',
    {
      title: '远端写文件',
      description: '向远端写入文本内容（可 base64），支持创建父目录与追加写入。',
      inputSchema: {
        path: z.string().min(1).describe('远端文件路径'),
        content: z.string().describe('写入内容；encoding=base64 时传 base64 字符串'),
        encoding: z.enum(['utf8', 'base64']).optional().describe('内容编码，默认 utf8'),
        createDirs: z.boolean().optional().describe('是否自动创建父目录，默认 true'),
        append: z.boolean().optional().describe('是否追加写入，默认 false'),
        sessionId: sessionIdSchema,
      },
    },
    withToolErrors(async ({ path, content, encoding, createDirs, append, sessionId }) => {
      const result = await rpc(
        await resolveSessionId(sessionId),
        'fs.write',
        {
          path,
          content,
          ...(encoding ? { encoding } : {}),
          ...(createDirs !== undefined ? { createDirs } : {}),
          ...(append !== undefined ? { append } : {}),
        },
        120_000,
      );
      return textResult(result);
    }),
  );

  server.registerTool(
    'nexdesk_fs_push',
    {
      title: '上传文件到远端',
      description:
        '把本机文件分片上传到远端（256 KiB/片），自动计算并校验整文件 SHA-256。适合大文件。',
      inputSchema: {
        localPath: z.string().min(1).describe('本机文件路径（MCP 所在机器）'),
        remotePath: z.string().min(1).describe('远端目标路径'),
        sessionId: sessionIdSchema,
      },
    },
    withToolErrors(async ({ localPath, remotePath, sessionId }) => {
      const target = await resolveSessionId(sessionId);
      const result = await pushFile(localPath, remotePath, (params) =>
        rpc(target, 'fs.upload_chunk', params, TRANSFER_TIMEOUT_MS));
      return textResult(result);
    }),
  );

  server.registerTool(
    'nexdesk_fs_pull',
    {
      title: '从远端下载文件',
      description:
        '从远端分片下载文件到本机（256 KiB/片），并校验整文件 SHA-256。适合大文件。',
      inputSchema: {
        remotePath: z.string().min(1).describe('远端文件路径'),
        localPath: z.string().min(1).describe('本机保存路径（MCP 所在机器）'),
        sessionId: sessionIdSchema,
      },
    },
    withToolErrors(async ({ remotePath, localPath, sessionId }) => {
      const target = await resolveSessionId(sessionId);
      const result = await pullFile(remotePath, localPath, (params) =>
        rpc(target, 'fs.download_chunk', params, TRANSFER_TIMEOUT_MS));
      return textResult(result);
    }),
  );

  // ------------------------------------------------------------
  // 屏幕与 UI
  // ------------------------------------------------------------
  server.registerTool(
    'nexdesk_screenshot',
    {
      title: '远端截屏',
      description: '截取远端指定显示器的画面，返回标准 MCP image 内容块（PNG/JPEG）。',
      inputSchema: {
        displayIndex: z.number().int().min(0).optional().describe('显示器索引，默认 0'),
        format: z.enum(['png', 'jpeg']).optional().describe('图片格式，默认 png'),
        quality: z.number().int().min(1).max(100).optional().describe('JPEG 质量'),
        maxWidth: z.number().int().min(64).optional().describe('最大宽度（等比缩放）'),
        sessionId: sessionIdSchema,
      },
    },
    withToolErrors(async ({ displayIndex, format, quality, maxWidth, sessionId }) => {
      const result = await rpc(
        await resolveSessionId(sessionId),
        'screen.capture',
        {
          ...(displayIndex !== undefined ? { displayIndex } : {}),
          ...(format ? { format } : {}),
          ...(quality !== undefined ? { quality } : {}),
          ...(maxWidth !== undefined ? { maxWidth } : {}),
        },
        60_000,
      ) as ScreenCaptureResult | {
        width: number;
        height: number;
        format: 'png' | 'jpeg';
        dataBase64: string;
      };
      const mimeType = 'mimeType' in result ? result.mimeType : `image/${result.format}`;
      const data = 'base64' in result ? result.base64 : result.dataBase64;
      const display = 'displayIndex' in result ? `display=${result.displayIndex}, ` : '';
      return {
        content: [
          {
            type: 'image',
            data,
            mimeType,
          },
          {
            type: 'text',
            text: `远端屏幕截图: ${display}${result.width}x${result.height}, ${mimeType}`,
          },
        ],
      };
    }),
  );

  server.registerTool(
    'nexdesk_ui_windows',
    {
      title: '远端窗口列表',
      description: '列出远端所有顶层窗口（句柄、标题、进程、位置尺寸、是否激活/最小化）。',
      inputSchema: { sessionId: sessionIdSchema },
    },
    withToolErrors(async ({ sessionId }) => {
      const result = await rpc(
        await resolveSessionId(sessionId),
        'ui.windows',
        {},
      );
      return textResult(result);
    }),
  );

  server.registerTool(
    'nexdesk_ui_tree',
    {
      title: '远端 UI 控件树',
      description:
        '读取 Windows UI Automation 或 Android Accessibility 控件树，用于定位界面元素。Windows 可用窗口句柄限定范围。',
      inputSchema: {
        windowHandle: z.string().optional().describe('目标窗口句柄（来自 nexdesk_ui_windows）'),
        maxDepth: z.number().int().min(1).max(50).optional().describe('最大递归深度'),
        sessionId: sessionIdSchema,
      },
    },
    withToolErrors(async ({ windowHandle, maxDepth, sessionId }) => {
      const result = await rpc(
        await resolveSessionId(sessionId),
        'ui.tree',
        {
          ...(windowHandle ? { windowHandle } : {}),
          ...(maxDepth ? { maxDepth } : {}),
        },
      );
      return textResult(result);
    }),
  );

  // ------------------------------------------------------------
  // 键鼠输入
  // ------------------------------------------------------------
  server.registerTool(
    'nexdesk_input_click',
    {
      title: '远端鼠标点击',
      description: '在远端屏幕坐标 (x, y) 处点击鼠标，可指定按键与双击。',
      inputSchema: {
        x: z.number().int().min(0),
        y: z.number().int().min(0),
        button: z.enum(['left', 'right', 'middle']).optional(),
        doubleClick: z.boolean().optional(),
        sessionId: sessionIdSchema,
      },
    },
    withToolErrors(async ({ x, y, button, doubleClick, sessionId }) => {
      const result = await rpc(
        await resolveSessionId(sessionId),
        'input.click',
        {
          x,
          y,
          ...(button ? { button } : {}),
          ...(doubleClick !== undefined ? { doubleClick } : {}),
        },
      );
      return textResult(result);
    }),
  );

  server.registerTool(
    'nexdesk_input_scroll',
    {
      title: '远端鼠标滚动',
      description: '在远端屏幕滚动鼠标，可指定滚动量与屏幕坐标。',
      inputSchema: {
        deltaY: z.number().int().describe('垂直滚动量'),
        deltaX: z.number().int().optional().describe('水平滚动量'),
        x: z.number().int().min(0).optional().describe('远端屏幕 X 坐标'),
        y: z.number().int().min(0).optional().describe('远端屏幕 Y 坐标'),
        sessionId: sessionIdSchema,
      },
    },
    withToolErrors(async ({ deltaY, deltaX, x, y, sessionId }) => {
      const result = await rpc(
        await resolveSessionId(sessionId),
        'input.scroll',
        {
          deltaY,
          ...(deltaX !== undefined ? { deltaX } : {}),
          ...(x !== undefined ? { x } : {}),
          ...(y !== undefined ? { y } : {}),
        },
      );
      return textResult(result);
    }),
  );

  server.registerTool(
    'nexdesk_input_type',
    {
      title: '远端键盘输入',
      description: '向远端当前焦点窗口输入文本，可选择输入后回车。',
      inputSchema: {
        text: z.string().describe('要输入的文本'),
        pressEnter: z.boolean().optional().describe('输入完成后是否按回车'),
        sessionId: sessionIdSchema,
      },
    },
    withToolErrors(async ({ text, pressEnter, sessionId }) => {
      const result = await rpc(
        await resolveSessionId(sessionId),
        'input.type',
        { text, ...(pressEnter !== undefined ? { pressEnter } : {}) },
      );
      return textResult(result);
    }),
  );

  server.registerTool(
    'nexdesk_input_hotkey',
    {
      title: '远端热键',
      description: '向远端发送组合键，例如 ["ctrl", "shift", "s"]。',
      inputSchema: {
        keys: z.array(z.string().min(1)).min(1).describe('按键序列，例如 ["ctrl", "c"]'),
        sessionId: sessionIdSchema,
      },
    },
    withToolErrors(async ({ keys, sessionId }) => {
      const result = await rpc(
        await resolveSessionId(sessionId),
        'input.hotkey',
        { keys },
      );
      return textResult(result);
    }),
  );

  // ------------------------------------------------------------
  // Android 极速语义操控（零截图闭环）
  // ------------------------------------------------------------
  server.registerTool(
    'nexdesk_ui_summary',
    {
      title: '远端紧凑交互界面摘要',
      description:
        '（Android 推荐优先使用）仅提取可见、可交互或带文字的控件紧凑摘要与中心坐标，体积小、无需截图即可快速认出按钮与输入框。',
      inputSchema: {
        windowHandle: z.string().optional().describe('可选窗口句柄'),
        maxNodes: z.number().int().min(1).max(300).optional().describe('最大返回控件数，默认 120'),
        sessionId: sessionIdSchema,
      },
    },
    withToolErrors(async ({ windowHandle, maxNodes, sessionId }) => {
      const result = await rpc(
        await resolveSessionId(sessionId),
        'ui.summary',
        {
          ...(windowHandle ? { windowHandle } : {}),
          ...(maxNodes !== undefined ? { maxNodes } : {}),
        },
      );
      return textResult(result);
    }),
  );

  server.registerTool(
    'nexdesk_ui_wait',
    {
      title: '等待目标控件或文本出现',
      description: '在远端本地轮询等待指定文字、描述、resourceId 或包名出现（零网络开销），并带回最新界面摘要。',
      inputSchema: {
        text: z.string().optional().describe('要等待的控件文字'),
        description: z.string().optional().describe('要等待的 contentDescription'),
        resourceId: z.string().optional().describe('要等待的 viewIdResourceName'),
        packageName: z.string().optional().describe('要等待的前台应用包名'),
        exact: z.boolean().optional().describe('是否精确匹配（默认模糊包含）'),
        timeoutMs: z.number().int().min(200).max(15000).optional().describe('超时毫秒，默认 5000'),
        intervalMs: z.number().int().min(100).max(1000).optional().describe('本地轮询间隔毫秒，默认 250'),
        maxNodes: z.number().int().min(1).max(300).optional(),
        windowHandle: z.string().optional(),
        sessionId: sessionIdSchema,
      },
    },
    withToolErrors(async ({ text, description, resourceId, packageName, exact, timeoutMs, intervalMs, maxNodes, windowHandle, sessionId }) => {
      const result = await rpc(
        await resolveSessionId(sessionId),
        'ui.wait',
        {
          ...(text ? { text } : {}),
          ...(description ? { description } : {}),
          ...(resourceId ? { resourceId } : {}),
          ...(packageName ? { packageName } : {}),
          ...(exact !== undefined ? { exact } : {}),
          ...(timeoutMs !== undefined ? { timeoutMs } : {}),
          ...(intervalMs !== undefined ? { intervalMs } : {}),
          ...(maxNodes !== undefined ? { maxNodes } : {}),
          ...(windowHandle ? { windowHandle } : {}),
        },
        (timeoutMs ?? 5000) + 5000,
      );
      return textResult(result);
    }),
  );

  server.registerTool(
    'nexdesk_tap_target',
    {
      title: '按语义直接点击控件',
      description:
        '按文字、contentDescription 或 resourceId 直接定位并点击/长按远端控件，默认等待动画稳态后带回新界面摘要（一轮闭环，无需再截图）。',
      inputSchema: {
        text: z.string().optional().describe('目标控件文字'),
        description: z.string().optional().describe('目标 contentDescription'),
        resourceId: z.string().optional().describe('目标 resourceId'),
        exact: z.boolean().optional().describe('是否精确匹配（默认模糊包含）'),
        index: z.number().int().min(0).optional().describe('第几个匹配项（从 0 开始）'),
        doubleClick: z.boolean().optional(),
        longPress: z.boolean().optional(),
        observe: z.boolean().optional().describe('是否在操作后带回最新界面摘要，默认 true'),
        waitMs: z.number().int().min(0).max(3000).optional().describe('操作后等待毫秒，默认 350'),
        maxNodes: z.number().int().min(1).max(300).optional(),
        windowHandle: z.string().optional(),
        sessionId: sessionIdSchema,
      },
    },
    withToolErrors(async ({ text, description, resourceId, exact, index, doubleClick, longPress, observe, waitMs, maxNodes, windowHandle, sessionId }) => {
      const result = await rpc(
        await resolveSessionId(sessionId),
        'input.tap_target',
        {
          ...(text ? { text } : {}),
          ...(description ? { description } : {}),
          ...(resourceId ? { resourceId } : {}),
          ...(exact !== undefined ? { exact } : {}),
          ...(index !== undefined ? { index } : {}),
          ...(doubleClick !== undefined ? { doubleClick } : {}),
          ...(longPress !== undefined ? { longPress } : {}),
          ...(observe !== undefined ? { observe } : {}),
          ...(waitMs !== undefined ? { waitMs } : {}),
          ...(maxNodes !== undefined ? { maxNodes } : {}),
          ...(windowHandle ? { windowHandle } : {}),
        },
      );
      return textResult(result);
    }),
  );

  server.registerTool(
    'nexdesk_input_target',
    {
      title: '定位输入框并输入文本',
      description: '自动查找匹配或已聚焦的输入框，可选清空原文后输入文本与回车，并默认带回最新界面摘要。',
      inputSchema: {
        text: z.string().describe('要输入的文本'),
        targetText: z.string().optional().describe('用于匹配输入框的文字或提示词'),
        description: z.string().optional().describe('用于匹配输入框的 contentDescription'),
        resourceId: z.string().optional().describe('用于匹配输入框的 resourceId'),
        clear: z.boolean().optional().describe('输入前是否清空原内容'),
        pressEnter: z.boolean().optional().describe('输入后是否按回车/搜索'),
        observe: z.boolean().optional().describe('是否带回最新界面摘要，默认 true'),
        waitMs: z.number().int().min(0).max(3000).optional(),
        maxNodes: z.number().int().min(1).max(300).optional(),
        windowHandle: z.string().optional(),
        sessionId: sessionIdSchema,
      },
    },
    withToolErrors(async ({ text, targetText, description, resourceId, clear, pressEnter, observe, waitMs, maxNodes, windowHandle, sessionId }) => {
      const result = await rpc(
        await resolveSessionId(sessionId),
        'input.type_target',
        {
          text,
          ...(targetText ? { targetText } : {}),
          ...(description ? { description } : {}),
          ...(resourceId ? { resourceId } : {}),
          ...(clear !== undefined ? { clear } : {}),
          ...(pressEnter !== undefined ? { pressEnter } : {}),
          ...(observe !== undefined ? { observe } : {}),
          ...(waitMs !== undefined ? { waitMs } : {}),
          ...(maxNodes !== undefined ? { maxNodes } : {}),
          ...(windowHandle ? { windowHandle } : {}),
        },
      );
      return textResult(result);
    }),
  );

  server.registerTool(
    'nexdesk_launch_app',
    {
      title: '直接启动远端应用',
      description: '按包名或应用显示名称直接拉起 Android 应用（无需翻页找图标），默认等待启动后带回界面摘要。',
      inputSchema: {
        packageName: z.string().optional().describe('应用包名，例如 com.tencent.mm'),
        appName: z.string().optional().describe('应用名称，例如 微信、设置、VoiceBridgeSync'),
        observe: z.boolean().optional().describe('是否带回最新界面摘要，默认 true'),
        waitMs: z.number().int().min(0).max(3000).optional(),
        maxNodes: z.number().int().min(1).max(300).optional(),
        sessionId: sessionIdSchema,
      },
    },
    withToolErrors(async ({ packageName, appName, observe, waitMs, maxNodes, sessionId }) => {
      const result = await rpc(
        await resolveSessionId(sessionId),
        'app.launch',
        {
          ...(packageName ? { packageName } : {}),
          ...(appName ? { appName } : {}),
          ...(observe !== undefined ? { observe } : {}),
          ...(waitMs !== undefined ? { waitMs } : {}),
          ...(maxNodes !== undefined ? { maxNodes } : {}),
        },
      );
      return textResult(result);
    }),
  );

  server.registerTool(
    'nexdesk_act_and_observe',
    {
      title: '批量执行动作并返回新界面',
      description:
        '在一次 RPC 中按顺序执行 1~20 个动作步骤（click / tap_target / type / type_target / scroll / hotkey / wait / launch_app），最后统一返回最新界面摘要，大幅减少 AI 往返轮次。',
      inputSchema: {
        actions: z
          .array(
            z
              .object({
                type: z.enum([
                  'click',
                  'tap_target',
                  'type',
                  'type_target',
                  'scroll',
                  'hotkey',
                  'wait',
                  'launch_app',
                ]),
              })
              .passthrough(),
          )
          .min(1)
          .max(20)
          .describe('动作序列，每项包含 type 及对应参数'),
        waitMs: z.number().int().min(0).max(3000).optional().describe('整批动作完成后等待稳态的毫秒数，默认 350'),
        maxNodes: z.number().int().min(1).max(300).optional(),
        windowHandle: z.string().optional(),
        sessionId: sessionIdSchema,
      },
    },
    withToolErrors(async ({ actions, waitMs, maxNodes, windowHandle, sessionId }) => {
      const result = await rpc(
        await resolveSessionId(sessionId),
        'act.and_observe',
        {
          actions,
          ...(waitMs !== undefined ? { waitMs } : {}),
          ...(maxNodes !== undefined ? { maxNodes } : {}),
          ...(windowHandle ? { windowHandle } : {}),
        },
        45_000,
      );
      return textResult(result);
    }),
  );

  // ------------------------------------------------------------
  // 剪贴板
  // ------------------------------------------------------------
  server.registerTool(
    'nexdesk_clipboard_get',
    {
      title: '读取远端剪贴板',
      description: '读取远端剪贴板文本。',
      inputSchema: { sessionId: sessionIdSchema },
    },
    withToolErrors(async ({ sessionId }) => {
      const result = await rpc(
        await resolveSessionId(sessionId),
        'clipboard.get',
        {},
      );
      return textResult(result.text);
    }),
  );

  server.registerTool(
    'nexdesk_clipboard_set',
    {
      title: '写入远端剪贴板',
      description: '把文本写入远端剪贴板。',
      inputSchema: {
        text: z.string().describe('要写入的文本'),
        sessionId: sessionIdSchema,
      },
    },
    withToolErrors(async ({ text, sessionId }) => {
      const result = await rpc(
        await resolveSessionId(sessionId),
        'clipboard.set',
        { text },
      );
      return textResult(result);
    }),
  );

  // ------------------------------------------------------------
  // 串流
  // ------------------------------------------------------------
  server.registerTool(
    'nexdesk_stream_prepare',
    {
      title: '准备 Moonlight 串流',
      description:
        '让远端准备 Apollo 串流（可开虚拟屏、4:4:4、HDR、隐私黑屏），返回推荐节点、Moonlight 启动参数和就绪状态。',
      inputSchema: {
        width: z.number().int().min(320).max(16384).optional(),
        height: z.number().int().min(200).max(16384).optional(),
        fps: z.number().int().min(1).max(480).optional(),
        bitrateKbps: z.number().int().min(500).max(500000).optional(),
        chroma444: z.boolean().optional(),
        hdr: z.boolean().optional(),
        useVirtualDisplay: z.boolean().optional(),
        privacyScreen: z.boolean().optional(),
        sessionId: sessionIdSchema,
      },
    },
    withToolErrors(async (args) => {
      const result = await rpc(
        await resolveSessionId(args.sessionId),
        'stream.prepare',
        {
          ...(args.width !== undefined ? { width: args.width } : {}),
          ...(args.height !== undefined ? { height: args.height } : {}),
          ...(args.fps !== undefined ? { fps: args.fps } : {}),
          ...(args.bitrateKbps !== undefined ? { bitrateKbps: args.bitrateKbps } : {}),
          ...(args.chroma444 !== undefined ? { chroma444: args.chroma444 } : {}),
          ...(args.hdr !== undefined ? { hdr: args.hdr } : {}),
          ...(args.useVirtualDisplay !== undefined
            ? { useVirtualDisplay: args.useVirtualDisplay }
            : {}),
          ...(args.privacyScreen !== undefined ? { privacyScreen: args.privacyScreen } : {}),
          clientName: 'nexdesk-mcp',
        },
        120_000,
      );
      return textResult(result);
    }),
  );

  server.registerTool(
    'nexdesk_stream_status',
    {
      title: '查询串流状态',
      description: '读取远端 Apollo、显示器、网络端点与防火墙状态。',
      inputSchema: { sessionId: sessionIdSchema },
    },
    withToolErrors(async ({ sessionId }) => {
      return textResult(await rpc(await resolveSessionId(sessionId), 'stream.status', {}));
    }),
  );

  server.registerTool(
    'nexdesk_stream_privacy',
    {
      title: '设置串流隐私屏幕',
      description: '开启或关闭远端隐私屏幕。',
      inputSchema: { enabled: z.boolean(), sessionId: sessionIdSchema },
    },
    withToolErrors(async ({ enabled, sessionId }) => {
      return textResult(await rpc(await resolveSessionId(sessionId), 'stream.privacy', { enabled }));
    }),
  );

  server.registerTool(
    'nexdesk_wol',
    {
      title: '发送 Wake-on-LAN 魔术包',
      description: '让会话所在设备向指定 MAC 地址发送 Wake-on-LAN 魔术包。',
      inputSchema: { mac: z.string().min(1), broadcast: z.string().optional(), port: z.number().int().min(1).max(65535).optional(), sessionId: sessionIdSchema },
    },
    withToolErrors(async ({ mac, broadcast, port, sessionId }) => {
      return textResult(await rpc(await resolveSessionId(sessionId), 'power.wol', { mac, ...(broadcast ? { broadcast } : {}), ...(port ? { port } : {}) }));
    }),
  );

  server.registerTool(
    'nexdesk_transport_info',
    {
      title: '查询会话传输路径',
      description: '查看会话当前使用中继、IPv6、局域网或 mesh 直连，以及直连端点和往返延迟。',
      inputSchema: { sessionId: sessionIdSchema },
    },
    withToolErrors(async ({ sessionId }) => {
      const available = gatewayUrl ? await getGatewaySessions() : [...sessions.values()];
      const resolved = await resolveSessionId(sessionId, available);
      const session = available.find((candidate) => candidate.sessionId === resolved);
      if (!session) throw new Error(`会话不存在或已关闭: ${resolved}`);
      return textResult({ sessionId: session.sessionId, transport: session.transport, ...(session.directEndpoint ? { directEndpoint: session.directEndpoint } : {}), ...(session.directRttMs !== undefined ? { directRttMs: session.directRttMs } : {}) });
    }),
  );
}

async function shutdown(server: McpServer, signal: string): Promise<void> {
  log(`收到 ${signal}，正在关闭...`);
  try {
    if (client) {
      for (const session of sessions.values()) {
        await client.disconnect(session.sessionId, 'MCP 服务关闭').catch(() => undefined);
      }
      await client.close().catch(() => undefined);
    }
  } finally {
    await server.close().catch(() => undefined);
    process.exit(0);
  }
}

async function main(): Promise<void> {
  gatewayUrl = await probeGateway();
  const server = new McpServer({ name: 'nexdesk-mcp', version: MCP_VERSION });
  registerTools(server);

  const transport = new StdioServerTransport();
  await server.connect(transport);
  log(`NexDesk MCP Server 已启动，信令服: ${config.serverUrl}`);

  process.on('SIGINT', () => {
    void shutdown(server, 'SIGINT');
  });
  process.on('SIGTERM', () => {
    void shutdown(server, 'SIGTERM');
  });
  process.on('uncaughtException', (error) => {
    log(`未捕获异常: ${error.stack ?? error.message}`);
  });
  process.on('unhandledRejection', (reason) => {
    log(`未处理的 Promise 拒绝: ${formatError(reason)}`);
  });
}

main().catch((error: unknown) => {
  log(`启动失败: ${formatError(error)}`);
  process.exitCode = 1;
});
