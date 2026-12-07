#!/usr/bin/env node
import os from 'node:os';
import path from 'node:path';
import process from 'node:process';
import { pathToFileURL } from 'node:url';

import type { AgentMode } from '@nexdesk/protocol';

import { createNexDeskAgent } from './agent.js';

export { NexDeskAgent, createNexDeskAgent } from './agent.js';
export type { AgentStatusSnapshot, NexDeskAgentConfig } from './agent.js';

const AGENT_VERSION = '0.1.0';

/**
 * Only auto-start the daemon when this file is the process entry point.
 * Importing the package (for createNexDeskAgent) must not spawn a daemon.
 */
function isDirectExecution(): boolean {
  const entry = process.argv[1];
  if (!entry) {
    return false;
  }
  try {
    const current = pathToFileURL(path.resolve(entry)).href;
    return process.platform === 'win32'
      ? current.toLowerCase() === import.meta.url.toLowerCase()
      : current === import.meta.url;
  } catch {
    return false;
  }
}

interface CliOptions {
  mode: AgentMode;
  serverUrl: string;
  ownerToken?: string;
  deviceName: string;
  directPort: number;
  localApiPort: number;
  autoApprove: boolean;
  help: boolean;
}

function parsePort(value: string, flag: string, min = 0): number {
  const parsed = Number(value);
  if (!value.trim() || !Number.isInteger(parsed) || parsed < min || parsed > 65_535) {
    throw new Error(`${flag} 必须是 ${min} 到 65535 之间的整数，收到: ${value}`);
  }
  return parsed;
}

function expandEqualsArgs(argv: string[]): string[] {
  const expanded: string[] = [];
  for (const token of argv) {
    if (token.startsWith('--') && token.includes('=')) {
      const index = token.indexOf('=');
      expanded.push(token.slice(0, index), token.slice(index + 1));
    } else {
      expanded.push(token);
    }
  }
  return expanded;
}

function parseArgs(argv: string[]): CliOptions {
  const tokens = expandEqualsArgs(argv);
  const options: CliOptions = {
    mode: (process.env['NEXDESK_MODE'] as AgentMode | undefined) ?? 'assist',
    serverUrl: process.env['NEXDESK_SERVER_URL'] ?? 'ws://127.0.0.1:18790/ws',
    ownerToken: process.env['NEXDESK_OWNER_TOKEN'],
    deviceName: process.env['NEXDESK_NAME'] ?? os.hostname(),
    directPort: process.env['NEXDESK_DIRECT_PORT']
      ? parsePort(process.env['NEXDESK_DIRECT_PORT'] as string, 'NEXDESK_DIRECT_PORT', -1)
      : 18_791,
    localApiPort: process.env['NEXDESK_LOCAL_API_PORT']
      ? parsePort(process.env['NEXDESK_LOCAL_API_PORT'] as string, 'NEXDESK_LOCAL_API_PORT')
      : 18_794,
    autoApprove: /^(1|true|yes)$/i.test(process.env['NEXDESK_AUTO_APPROVE'] ?? ''),
    help: false,
  };

  for (let index = 0; index < tokens.length; index += 1) {
    const flag = tokens[index];
    if (!flag) {
      continue;
    }

    const readValue = (): string => {
      const value = tokens[index + 1];
      if (value === undefined) {
        throw new Error(`${flag} 缺少参数值`);
      }
      index += 1;
      return value;
    };

    switch (flag) {
      case '--mode': {
        const value = readValue();
        if (value !== 'owned' && value !== 'assist') {
          throw new Error(`--mode 仅支持 owned 或 assist，收到: ${value}`);
        }
        options.mode = value;
        break;
      }
      case '--server':
      case '--server-url':
        options.serverUrl = readValue();
        break;
      case '--owner-token':
        options.ownerToken = readValue();
        break;
      case '--name':
      case '--device-name':
        options.deviceName = readValue();
        break;
      case '--direct-port':
        options.directPort = parsePort(readValue(), '--direct-port', -1);
        break;
      case '--local-api-port':
        options.localApiPort = parsePort(readValue(), '--local-api-port');
        break;
      case '--auto-approve': {
        const next = tokens[index + 1];
        if (next === 'true' || next === 'false') {
          options.autoApprove = next === 'true';
          index += 1;
        } else {
          options.autoApprove = true;
        }
        break;
      }
      case '--help':
      case '-h':
        options.help = true;
        break;
      default:
        throw new Error(`未知参数: ${flag}`);
    }
  }

  return options;
}

function printHelp(): void {
  console.log(`NexDesk Agent ${AGENT_VERSION}

用法:
  nexdesk-agent [options]

选项:
  --mode <owned|assist>   运行模式（默认 assist）
  --server <ws-url>       信令服地址（默认 ws://127.0.0.1:18790/ws）
  --owner-token <token>   自有设备模式下的设备令牌
  --name <name>           设备显示名称（默认主机名）
    --direct-port <port>    直连控路端口（18791 默认，0 随机，-1 禁用）
  --local-api-port <port> 本地管理接口端口（默认 18794）
  --auto-approve          自动同意协助请求（仅自动化测试使用）
  --help, -h              显示帮助

环境变量:
  NEXDESK_MODE, NEXDESK_SERVER_URL, NEXDESK_OWNER_TOKEN, NEXDESK_NAME,
  NEXDESK_DIRECT_PORT, NEXDESK_LOCAL_API_PORT, NEXDESK_AUTO_APPROVE
`);
}

function printBanner(options: CliOptions): void {
  const modeLabel = options.mode === 'owned' ? '自有设备 (owned)' : '临时协助 (assist)';
  console.log('');
  console.log('==============================================================');
  console.log(`  NexDesk Agent ${AGENT_VERSION}`);
  console.log('--------------------------------------------------------------');
  console.log(`  模式       : ${modeLabel}`);
  console.log(`  信令服     : ${options.serverUrl}`);
  console.log(`  本机管理   : http://127.0.0.1:${options.localApiPort}`);
  console.log(`  直连端口   : ${options.directPort}`);
  console.log(`  设备名称   : ${options.deviceName}`);
  console.log(`  自动同意   : ${options.autoApprove ? '是（仅测试）' : '否'}`);
  console.log('==============================================================');
  console.log('');
}

async function main(): Promise<void> {
  const options = parseArgs(process.argv.slice(2));

  if (options.help) {
    printHelp();
    return;
  }

  printBanner(options);

  if (options.mode === 'owned' && !options.ownerToken) {
    console.warn('[agent] 警告: owned 模式未提供 --owner-token，信令服可能拒绝注册。');
  }

  const agent = createNexDeskAgent({
    mode: options.mode,
    serverUrl: options.serverUrl,
    ...(options.ownerToken ? { ownerToken: options.ownerToken } : {}),
    deviceName: options.deviceName,
    directPort: options.directPort,
    localApiPort: options.localApiPort,
    autoApprove: options.autoApprove,
  });

  await agent.start();

  const status = agent.getStatus();
  console.log(`[agent] 设备 ID: ${status.deviceId}`);
  console.log(`[agent] 本地状态页: http://127.0.0.1:${status.localApiPort}/api/agent/status`);

  if (status.mode === 'assist') {
    console.log('');
    console.log('  临时协助码: ' + (status.assistCode ?? '生成中…'));
    console.log('  PIN        : ' + (status.pin ?? '生成中…'));
    console.log(
      '  有效期至   : ' +
        (status.expiresAt ? new Date(status.expiresAt).toLocaleString() : '未知'),
    );
    console.log('  将协助码与 PIN 发给对方；对方发起请求后本机会弹窗确认权限。');
  } else {
    console.log('[agent] 自有设备模式已启动，等待已授权主控连接。');
  }

  console.log('[agent] 按 Ctrl+C 退出。');

  let shuttingDown = false;
  const shutdown = async (code: number): Promise<void> => {
    if (shuttingDown) {
      return;
    }
    shuttingDown = true;
    console.log('\n[agent] 正在关闭…');
    try {
      await agent.stop();
    } finally {
      process.exit(code);
    }
  };

  process.on('SIGINT', () => {
    void shutdown(0);
  });
  process.on('SIGTERM', () => {
    void shutdown(0);
  });
  process.on('unhandledRejection', (reason) => {
    console.error('[agent] 未处理的 Promise 拒绝:', reason);
  });
}

if (isDirectExecution()) {
  main().catch((error: unknown) => {
    console.error(
      '[agent] 启动失败:',
      error instanceof Error ? error.stack ?? error.message : error,
    );
    process.exit(1);
  });
}
