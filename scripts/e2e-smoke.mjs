import assert from 'node:assert/strict';
import path from 'node:path';
import { createRequire } from 'node:module';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { createSignalingServer } from '../apps/signaling-server/dist/server.js';
import { createNexDeskAgent } from '../apps/agent/dist/agent.js';
import { ProcessDesktopBridge } from '../apps/agent/dist/winbridge.js';
import { NexDeskClient } from '../apps/cli-mcp/dist/client.js';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(__dirname, '..');
const mcpEntry = path.join(repoRoot, 'apps', 'cli-mcp', 'dist', 'mcp.js');
const OWNER_TOKEN = 'e2e-smoke-secret-token';

// Resolve @modelcontextprotocol/sdk from apps/cli-mcp workspace package
const cliReq = createRequire(path.join(repoRoot, 'apps', 'cli-mcp', 'package.json'));
const sdkClientPath = cliReq.resolve('@modelcontextprotocol/sdk/client/index.js');
const sdkStdioPath = cliReq.resolve('@modelcontextprotocol/sdk/client/stdio.js');
const { Client } = await import(pathToFileURL(sdkClientPath).href);
const { StdioClientTransport } = await import(pathToFileURL(sdkStdioPath).href);

class HeadlessStatusBarBridge extends ProcessDesktopBridge {
  startStatusBar(_controllerLabel, _scopes, _onRevoke) {
    return {
      updateActivity() {},
      close() {},
    };
  }
}

async function main() {
  console.log('[E2E] 1/5 启动真实信令服...');
  const signaling = createSignalingServer({
    host: '127.0.0.1',
    port: 0,
    ownerToken: OWNER_TOKEN,
  });
  await signaling.start();
  const addr = signaling.server.address();
  assert(addr && typeof addr === 'object');
  const serverUrl = `ws://127.0.0.1:${addr.port}/ws`;
  console.log(`[E2E] 信令服就绪: ${serverUrl}`);

  const ownedAgent = createNexDeskAgent({
    mode: 'owned',
    deviceId: 'dev-e2e-owned',
    serverUrl,
    ownerToken: OWNER_TOKEN,
    deviceName: 'E2E-Owned-Host',
    localApiPort: 0,
    bridge: new HeadlessStatusBarBridge(),
  });

  const assistAgent = createNexDeskAgent({
    mode: 'assist',
    deviceId: 'dev-e2e-assist',
    serverUrl,
    deviceName: 'E2E-Assist-Guest',
    localApiPort: 0,
    autoApprove: true,
    bridge: new HeadlessStatusBarBridge(),
  });

  let mcpClient;
  let assistController;

  try {
    console.log('[E2E] 2/5 启动真实 owned Agent 与 assist Agent（挂载真实 NexDesk.WinBridge.exe）...');
    await Promise.all([ownedAgent.start(), assistAgent.start()]);
    await new Promise((r) => setTimeout(r, 700));

    console.log('[E2E] 3/5 启动真实 MCP Server (stdio) 并验证 AI 全链路操控...');
    const transport = new StdioClientTransport({
      command: process.execPath,
      args: [mcpEntry],
      env: {
        ...process.env,
        NEXDESK_SERVER: serverUrl,
        NEXDESK_OWNER_TOKEN: OWNER_TOKEN,
        NEXDESK_CONTROLLER_LABEL: 'E2E-AI-Tester',
      },
    });
    mcpClient = new Client({ name: 'nexdesk-e2e', version: '0.1.0' });
    await mcpClient.connect(transport);

    const toolsRes = await mcpClient.listTools();
    assert(toolsRes.tools.length >= 18, `Expected >=18 MCP tools, got ${toolsRes.tools.length}`);
    console.log(`[E2E] MCP 工具注册通过: ${toolsRes.tools.length} 个`);

    const listRes = await mcpClient.callTool({ name: 'nexdesk_list_devices', arguments: {} });
    const listText = listRes.content.find((c) => c.type === 'text')?.text ?? '';
    assert(listText.includes('E2E-Owned-Host'), `Expected owned host in devices list: ${listText}`);

    const devices = signaling.getDevices();
    const ownedDev = devices.find((d) => d.name === 'E2E-Owned-Host');
    assert(ownedDev, 'Owned device not found');

    const connRes = await mcpClient.callTool({
      name: 'nexdesk_connect_owned',
      arguments: { deviceId: ownedDev.deviceId },
    });
    assert(!connRes.isError, `Connect owned failed: ${JSON.stringify(connRes)}`);

    // Real PowerShell execution via MCP
    const execRes = await mcpClient.callTool({
      name: 'nexdesk_exec',
      arguments: { command: 'Write-Output ("NEXDESK_MCP_OK_" + $env:COMPUTERNAME)', shell: 'powershell' },
    });
    const execText = execRes.content.find((c) => c.type === 'text')?.text ?? '';
    assert(execText.includes('NEXDESK_MCP_OK_'), `Unexpected exec output: ${execText}`);
    console.log('[E2E] MCP 远程 PowerShell 执行通过');

    // Safety guard test via MCP
    const blockedRes = await mcpClient.callTool({
      name: 'nexdesk_exec',
      arguments: { command: 'format C: /fs:ntfs' },
    });
    assert(blockedRes.isError, 'Expected format C: to be blocked by safety guard');
    console.log('[E2E] MCP 高危命令护栏拦截通过 (format C: -> blocked)');

    // Real WinBridge system/display/windows inspection via MCP
    const sysRes = await mcpClient.callTool({ name: 'nexdesk_sys_info', arguments: {} });
    assert(!sysRes.isError, `sys_info failed: ${JSON.stringify(sysRes)}`);
    const sysText = sysRes.content.find((c) => c.type === 'text')?.text ?? '';
    assert(sysText.includes('displays'), `Expected displays in sys_info: ${sysText}`);

    const winRes = await mcpClient.callTool({ name: 'nexdesk_ui_windows', arguments: {} });
    assert(!winRes.isError, `ui_windows failed: ${JSON.stringify(winRes)}`);
    console.log('[E2E] MCP 真实 WinBridge displays + windows 探测通过');

    // Real WinBridge screenshot via MCP (tolerate desktop_unavailable when workstation is locked)
    const shotRes = await mcpClient.callTool({
      name: 'nexdesk_screenshot',
      arguments: { format: 'jpeg', quality: 65, maxWidth: 640 },
    });
    if (shotRes.isError) {
      const errText = shotRes.content.find((c) => c.type === 'text')?.text ?? '';
      assert(
        errText.includes('desktop_unavailable'),
        `Unexpected screenshot failure: ${errText}`,
      );
      console.log('[E2E] MCP 真实桌面截屏触发预期锁屏诊断 (desktop_unavailable)，接口链路正常');
    } else {
      const imgBlock = shotRes.content.find((c) => c.type === 'image');
      assert(imgBlock && imgBlock.data.length > 1000, 'Expected valid base64 image block from WinBridge');
      console.log(`[E2E] MCP 真实桌面截屏通过 (${imgBlock.mimeType}, base64=${imgBlock.data.length} chars)`);
    }

    // Real network probe + Apollo/Moonlight stream prepare via MCP
    const streamRes = await mcpClient.callTool({
      name: 'nexdesk_stream_prepare',
      arguments: { width: 2560, height: 1440, fps: 120, chroma444: true, useVirtualDisplay: true },
    });
    assert(!streamRes.isError, `Stream prepare failed: ${JSON.stringify(streamRes)}`);
    const streamText = streamRes.content.find((c) => c.type === 'text')?.text ?? '';
    assert(streamText.includes('ipv6'), `Expected IPv6 endpoint in stream prepare: ${streamText}`);
    console.log('[E2E] MCP 串流编排 + 公网 IPv6 首选路由通过');

    console.log('[E2E] 4/5 验证临时协助码接入 + AI 执行 + 本机 API 一键急停撤销...');
    const assistStatus = assistAgent.getStatus();
    assert(assistStatus.assistCode && assistStatus.pin, 'Assist invite missing');
    assert(assistStatus.localApiPort > 0, 'Local API port missing');

    assistController = new NexDeskClient({
      serverUrl,
      controllerLabel: 'E2E-Helper',
    });
    await assistController.connect();
    const session = await assistController.connectAssist(assistStatus.assistCode, assistStatus.pin);
    assert(session.sessionId, 'Assist session not created');

    const assistExec = await assistController.rpc(
      session.sessionId,
      'shell.exec',
      { command: 'echo ASSIST_TUNNEL_ALIVE', shell: 'cmd' },
      'ai:mcp',
    );
    assert(assistExec.stdout.includes('ASSIST_TUNNEL_ALIVE'));

    // Trigger host emergency revoke via loopback agent management API
    const revokeResp = await fetch(`http://127.0.0.1:${assistStatus.localApiPort}/api/agent/revoke`, {
      method: 'POST',
    });
    assert.equal(revokeResp.status, 200);
    await new Promise((r) => setTimeout(r, 150));

    await assert.rejects(
      () =>
        assistController.rpc(
          session.sessionId,
          'shell.exec',
          { command: 'echo SHOULD_FAIL', shell: 'cmd' },
          'ai:mcp',
        ),
      /closed|not found|invalid|session/i,
    );
    console.log('[E2E] 临时协助模式 + 一键急停撤销验收通过');

    console.log('[E2E] 5/5 检查审计记录完整性...');
    const audit = signaling.getAuditEvents();
    assert(audit.length >= 4, `Expected >=4 audit events, got ${audit.length}`);
    console.log(`[E2E] 全部全链路端到端验收通过！累计记录审计事件 ${audit.length} 条。`);
  } finally {
    await mcpClient?.close().catch(() => {});
    await assistController?.close().catch(() => {});
    await ownedAgent.stop().catch(() => {});
    await assistAgent.stop().catch(() => {});
    await signaling.stop().catch(() => {});
  }
}

main().catch((err) => {
  console.error('[E2E FAILED]', err);
  process.exit(1);
});
