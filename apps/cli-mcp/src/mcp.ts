#!/usr/bin/env node
import { McpServer } from '@modelcontextprotocol/sdk/server/mcp.js';
import { StdioServerTransport } from '@modelcontextprotocol/sdk/server/stdio.js';
import type { CallToolResult } from '@modelcontextprotocol/sdk/types.js';
import { z } from 'zod';
import type { PermissionScope } from '@nexdesk/protocol';
import { loadConfig } from './config.js';
import {
  NexDeskClient,
  NexDeskClientError,
  coercePermissionScopes,
  type ActiveSession,
} from './client.js';
import { getMeshStatus } from './mesh.js';

const MCP_VERSION = '0.1.0';
const AI_ACTOR = 'ai:mcp';

const config = loadConfig();
const sessions = new Map<string, ActiveSession>();
let lastSessionId: string | null = null;
let client: NexDeskClient | null = null;
let connecting: Promise<NexDeskClient> | null = null;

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

function rememberSession(session: ActiveSession): void {
  sessions.set(session.sessionId, session);
  lastSessionId = session.sessionId;
}

function resolveSessionId(explicit?: string): string {
  const cleaned = explicit?.trim();
  if (cleaned) {
    return cleaned;
  }
  if (lastSessionId && sessions.has(lastSessionId)) {
    return lastSessionId;
  }
  if (sessions.size === 1) {
    const only = [...sessions.keys()][0];
    if (only) {
      return only;
    }
  }
  if (sessions.size === 0) {
    throw new Error(
      '当前没有活跃的 NexDesk 会话。请先调用 nexdesk_connect_owned 或 nexdesk_connect_assist。',
    );
  }
  throw new Error(
    `存在多个活跃会话，请显式传 sessionId。可用会话: ${[...sessions.keys()].join(', ')}`,
  );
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
  .describe('目标会话 ID。省略时使用最近一次连接的会话。');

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
      const instance = await getClient();
      const devices = await instance.listDevices();
      return textResult({ devices });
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
    withToolErrors(async ({ deviceId, scopes }) => {
      const instance = await getClient();
      const session = await instance.connectOwned(
        deviceId,
        scopes ? coercePermissionScopes(scopes) : undefined,
      );
      rememberSession(session);
      return textResult({ connected: true, session: summarizeSession(session) });
    }),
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
      const instance = await getClient();
      const session = await instance.connectAssist(
        assistCode,
        pin,
        scopes ? coercePermissionScopes(scopes) : undefined,
      );
      rememberSession(session);
      return textResult({ connected: true, session: summarizeSession(session) });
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
      const target = resolveSessionId(sessionId);
      const instance = await getClient();
      await instance.disconnect(target, reason ?? 'AI 通过 MCP 主动断开');
      sessions.delete(target);
      if (lastSessionId === target) {
        const remaining = [...sessions.keys()];
        lastSessionId = remaining.length > 0 ? (remaining[remaining.length - 1] ?? null) : null;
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
      const instance = await getClient();
      const result = await instance.rpc(resolveSessionId(sessionId), 'sys.info', {}, AI_ACTOR);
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
      const instance = await getClient();
      const executionTimeout = timeoutMs ?? 120_000;
      const result = await instance.rpc(
        resolveSessionId(sessionId),
        'shell.exec',
        {
          command,
          ...(shell ? { shell } : {}),
          ...(cwd ? { cwd } : {}),
          ...(timeoutMs ? { timeoutMs } : {}),
          ...(env ? { env } : {}),
        },
        AI_ACTOR,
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
      const instance = await getClient();
      const result = await instance.rpc(
        resolveSessionId(sessionId),
        'fs.list',
        { path, ...(includeHidden !== undefined ? { includeHidden } : {}) },
        AI_ACTOR,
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
      const instance = await getClient();
      const result = await instance.rpc(
        resolveSessionId(sessionId),
        'fs.read',
        {
          path,
          ...(encoding ? { encoding } : {}),
          ...(maxBytes ? { maxBytes } : {}),
        },
        AI_ACTOR,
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
      const instance = await getClient();
      const result = await instance.rpc(
        resolveSessionId(sessionId),
        'fs.write',
        {
          path,
          content,
          ...(encoding ? { encoding } : {}),
          ...(createDirs !== undefined ? { createDirs } : {}),
          ...(append !== undefined ? { append } : {}),
        },
        AI_ACTOR,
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
      const instance = await getClient();
      const result = await instance.pushFile(
        resolveSessionId(sessionId),
        localPath,
        remotePath,
        AI_ACTOR,
      );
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
      const instance = await getClient();
      const result = await instance.pullFile(
        resolveSessionId(sessionId),
        remotePath,
        localPath,
        AI_ACTOR,
      );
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
      const instance = await getClient();
      const result = await instance.rpc(
        resolveSessionId(sessionId),
        'screen.capture',
        {
          ...(displayIndex !== undefined ? { displayIndex } : {}),
          ...(format ? { format } : {}),
          ...(quality !== undefined ? { quality } : {}),
          ...(maxWidth !== undefined ? { maxWidth } : {}),
        },
        AI_ACTOR,
        60_000,
      );
      return {
        content: [
          {
            type: 'image',
            data: result.base64,
            mimeType: result.mimeType,
          },
          {
            type: 'text',
            text: `远端屏幕截图: display=${result.displayIndex}, ${result.width}x${result.height}, ${result.mimeType}`,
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
      const instance = await getClient();
      const result = await instance.rpc(
        resolveSessionId(sessionId),
        'ui.windows',
        {},
        AI_ACTOR,
      );
      return textResult(result);
    }),
  );

  server.registerTool(
    'nexdesk_ui_tree',
    {
      title: '远端 UI 控件树',
      description:
        '读取远端 Windows UI Automation 控件树，用于定位按钮/输入框等元素坐标。可用窗口句柄限定范围。',
      inputSchema: {
        windowHandle: z.string().optional().describe('目标窗口句柄（来自 nexdesk_ui_windows）'),
        maxDepth: z.number().int().min(1).max(50).optional().describe('最大递归深度'),
        sessionId: sessionIdSchema,
      },
    },
    withToolErrors(async ({ windowHandle, maxDepth, sessionId }) => {
      const instance = await getClient();
      const result = await instance.rpc(
        resolveSessionId(sessionId),
        'ui.tree',
        {
          ...(windowHandle ? { windowHandle } : {}),
          ...(maxDepth ? { maxDepth } : {}),
        },
        AI_ACTOR,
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
      const instance = await getClient();
      const result = await instance.rpc(
        resolveSessionId(sessionId),
        'input.click',
        {
          x,
          y,
          ...(button ? { button } : {}),
          ...(doubleClick !== undefined ? { doubleClick } : {}),
        },
        AI_ACTOR,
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
      const instance = await getClient();
      const result = await instance.rpc(
        resolveSessionId(sessionId),
        'input.type',
        { text, ...(pressEnter !== undefined ? { pressEnter } : {}) },
        AI_ACTOR,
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
      const instance = await getClient();
      const result = await instance.rpc(
        resolveSessionId(sessionId),
        'input.hotkey',
        { keys },
        AI_ACTOR,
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
      const instance = await getClient();
      const result = await instance.rpc(
        resolveSessionId(sessionId),
        'clipboard.get',
        {},
        AI_ACTOR,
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
      const instance = await getClient();
      const result = await instance.rpc(
        resolveSessionId(sessionId),
        'clipboard.set',
        { text },
        AI_ACTOR,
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
      const instance = await getClient();
      const result = await instance.rpc(
        resolveSessionId(args.sessionId),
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
        AI_ACTOR,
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
      const instance = await getClient();
      return textResult(await instance.rpc(resolveSessionId(sessionId), 'stream.status', {}, AI_ACTOR));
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
      const instance = await getClient();
      return textResult(await instance.rpc(resolveSessionId(sessionId), 'stream.privacy', { enabled }, AI_ACTOR));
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
      const instance = await getClient();
      return textResult(await instance.rpc(resolveSessionId(sessionId), 'power.wol', { mac, ...(broadcast ? { broadcast } : {}), ...(port ? { port } : {}) }, AI_ACTOR));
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
      const resolved = resolveSessionId(sessionId);
      const session = sessions.get(resolved) ?? client?.getSession(resolved);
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
