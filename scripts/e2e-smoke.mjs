import assert from 'node:assert/strict';
import fs from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { createRequire } from 'node:module';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { createSignalingServer } from '../apps/signaling-server/dist/server.js';
import { createNexDeskAgent } from '../apps/agent/dist/agent.js';
import { ProcessDesktopBridge } from '../apps/agent/dist/winbridge.js';
import { NexDeskClient } from '../apps/cli-mcp/dist/client.js';
import { createLocalGateway } from '../apps/cli-mcp/dist/gateway.js';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(__dirname, '..');
const mcpEntry = path.join(repoRoot, 'apps', 'cli-mcp', 'dist', 'mcp.js');
const OWNER_TOKEN = 'e2e-smoke-secret-token';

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

class HeadlessTrustedHostBridge extends HeadlessStatusBarBridge {
  async showAssistDialog({ requestedScopes }) {
    return { approved: true, grantedScopes: requestedScopes, trustController: true };
  }
}

async function openMcp(serverUrl, gatewayUrl) {
  const client = new Client({ name: 'nexdesk-e2e', version: '0.2.0' });
  await client.connect(new StdioClientTransport({
    command: process.execPath,
    args: [mcpEntry],
    env: {
      ...process.env,
      NEXDESK_SERVER: serverUrl,
      NEXDESK_OWNER_TOKEN: OWNER_TOKEN,
      NEXDESK_CONTROLLER_LABEL: 'E2E-AI-Tester',
      NEXDESK_MCP_NO_GATEWAY: gatewayUrl ? '0' : '1',
      ...(gatewayUrl ? { NEXDESK_GATEWAY_URL: gatewayUrl } : {}),
    },
  }));
  return client;
}

async function callMcp(client, name, args = {}) {
  const result = await client.callTool({ name, arguments: args });
  const text = result.content.find((item) => item.type === 'text')?.text;
  assert(!result.isError && text, text ?? 'MCP returned no result for ' + name);
  return JSON.parse(text);
}

async function main() {
  const stateDir = await fs.mkdtemp(path.join(os.tmpdir(), 'nexdesk-e2e-'));
  process.env.NEXDESK_CONFIG_DIR = path.join(stateDir, 'controller');
  console.log('[E2E] 1/7 启动真实信令服（含直连票据与离线留存）...');
  const signaling = createSignalingServer({
    host: '127.0.0.1',
    port: 0,
    ownerToken: OWNER_TOKEN,
    dataDir: path.join(stateDir, 'signaling'),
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
    dataDir: path.join(stateDir, 'owned'),
    directPort: 0,
    localApiPort: 0,
    bridge: new HeadlessStatusBarBridge(),
  });

  const assistAgent = createNexDeskAgent({
    mode: 'assist',
    deviceId: 'dev-e2e-assist',
    serverUrl,
    deviceName: 'E2E-Assist-Guest',
    dataDir: path.join(stateDir, 'assist'),
    directPort: 0,
    localApiPort: 0,
    autoApprove: false,
    bridge: new HeadlessTrustedHostBridge(),
  });

  let mcpClient;
  let sharedMcp;
  let assistController;
  let gateway;

  try {
    console.log('[E2E] 2/7 启动真实 owned Agent 与 assist Agent（双栈 /direct + 真实 WinBridge）...');
    await Promise.all([ownedAgent.start(), assistAgent.start()]);
    await new Promise((r) => setTimeout(r, 700));

    const ownedStatus = ownedAgent.getStatus();
    assert(ownedStatus.directPort > 0, `Expected real directPort > 0, got ${ownedStatus.directPort}`);
    console.log(`[E2E] Owned Agent 直连控路端口已监听: ${ownedStatus.directPort}`);

    console.log('[E2E] 3/7 启动独立 MCP Server (stdio) 并验证 IPv6/LAN 直连升级...');
    mcpClient = await openMcp(serverUrl);

    const toolsRes = await mcpClient.listTools();
    const expectedTools = [
      'nexdesk_act_and_observe',
      'nexdesk_clipboard_get',
      'nexdesk_clipboard_set',
      'nexdesk_connect_assist',
      'nexdesk_connect_owned',
      'nexdesk_connect_trusted',
      'nexdesk_disconnect',
      'nexdesk_exec',
      'nexdesk_fs_list',
      'nexdesk_fs_pull',
      'nexdesk_fs_push',
      'nexdesk_fs_read',
      'nexdesk_fs_write',
      'nexdesk_input_click',
      'nexdesk_input_hotkey',
      'nexdesk_input_scroll',
      'nexdesk_input_target',
      'nexdesk_input_type',
      'nexdesk_launch_app',
      'nexdesk_list_devices',
      'nexdesk_mesh_status',
      'nexdesk_saved_hosts',
      'nexdesk_screenshot',
      'nexdesk_stream_prepare',
      'nexdesk_stream_privacy',
      'nexdesk_stream_status',
      'nexdesk_sys_info',
      'nexdesk_tap_target',
      'nexdesk_transport_info',
      'nexdesk_ui_summary',
      'nexdesk_ui_tree',
      'nexdesk_ui_wait',
      'nexdesk_ui_windows',
      'nexdesk_wol',
    ];
    assert.deepEqual(toolsRes.tools.map(tool => tool.name).sort(), expectedTools);
    console.log(`[E2E] MCP 工具注册通过: ${toolsRes.tools.length} 个`);

    const meshToolRes = await mcpClient.callTool({ name: 'nexdesk_mesh_status', arguments: {} });
    assert(!meshToolRes.isError, `nexdesk_mesh_status failed: ${JSON.stringify(meshToolRes)}`);
    const meshToolText = meshToolRes.content.find((c) => c.type === 'text')?.text ?? '';
    assert(meshToolText.includes('"peers"'), `Expected mesh status JSON, got: ${meshToolText}`);

    const listRes = await mcpClient.callTool({ name: 'nexdesk_list_devices', arguments: {} });
    const listText = listRes.content.find((c) => c.type === 'text')?.text ?? '';
    assert(listText.includes('E2E-Owned-Host'), `Expected owned host in devices list: ${listText}`);

    const connRes = await mcpClient.callTool({
      name: 'nexdesk_connect_owned',
      arguments: { deviceId: 'dev-e2e-owned' },
    });
    assert(!connRes.isError, `Connect owned failed: ${JSON.stringify(connRes)}`);

    const deadline = Date.now() + 6000;
    let transportText = '';
    do {
      const transportRes = await mcpClient.callTool({ name: 'nexdesk_transport_info', arguments: {} });
      assert(!transportRes.isError, 'transport_info failed');
      transportText = transportRes.content.find((c) => c.type === 'text')?.text ?? '';
      if (transportText.includes('direct-')) break;
      await new Promise(resolve => setTimeout(resolve, 100));
    } while (Date.now() < deadline);
    assert(
      transportText.includes('direct-'),
      `Expected P2P direct upgrade (direct-ipv6/direct-lan), got: ${transportText}`,
    );
    console.log('[E2E] MCP 点对点直连控路自动升级验证通过:', transportText.replace(/\s+/g, ' ').slice(0, 180));

    // Real PowerShell execution over upgraded direct channel
    const execRes = await mcpClient.callTool({
      name: 'nexdesk_exec',
      arguments: { command: 'Write-Output ("NEXDESK_MCP_OK_" + $env:COMPUTERNAME)', shell: 'powershell' },
    });
    const execText = execRes.content.find((c) => c.type === 'text')?.text ?? '';
    assert(execText.includes('NEXDESK_MCP_OK_'), `Unexpected exec output: ${execText}`);
    console.log('[E2E] MCP 远程 PowerShell 执行通过（直连通道）');

    // Safety guard test via MCP
    const blockedRes = await mcpClient.callTool({
      name: 'nexdesk_exec',
      arguments: { command: 'echo format C: /fs:ntfs', shell: 'cmd' },
    });
    assert(blockedRes.isError, 'Expected format C: to be blocked by safety guard');
    console.log('[E2E] MCP 高危命令护栏拦截通过 (format C: -> blocked)');

    // Real WinBridge system/display/windows inspection via MCP
    const sysRes = await mcpClient.callTool({ name: 'nexdesk_sys_info', arguments: {} });
    assert(!sysRes.isError, `sys_info failed: ${JSON.stringify(sysRes)}`);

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
      assert(errText.includes('desktop_unavailable'), `Unexpected screenshot failure: ${errText}`);
      console.log('[E2E] MCP 真实桌面截屏触发预期锁屏诊断 (desktop_unavailable)，接口链路正常');
    } else {
      const imgBlock = shotRes.content.find((c) => c.type === 'image');
      assert(imgBlock && imgBlock.data.length > 1000, 'Expected valid base64 image block from WinBridge');
      console.log(`[E2E] MCP 真实桌面截屏通过 (${imgBlock.mimeType}, base64=${imgBlock.data.length} chars)`);
    }

    // Stream status + Artemis profile + IPv6 preferred routing
    const statusRes = await mcpClient.callTool({ name: 'nexdesk_stream_status', arguments: {} });
    assert(!statusRes.isError, `stream_status failed: ${JSON.stringify(statusRes)}`);
    const streamRes = await mcpClient.callTool({
      name: 'nexdesk_stream_prepare',
      arguments: { width: 2560, height: 1440, fps: 120, chroma444: true, useVirtualDisplay: true },
    });
    assert(!streamRes.isError, `stream_prepare failed: ${JSON.stringify(streamRes)}`);
    const streamText = streamRes.content.find((c) => c.type === 'text')?.text ?? '';
    const streamPayload = JSON.parse(streamText);
    assert(streamPayload.recommendedEndpoint?.host, `Expected recommendedEndpoint in stream prepare: ${streamText}`);
    assert(
      Array.isArray(streamPayload.candidates) && streamPayload.candidates.length > 0,
      `Expected at least one endpoint candidate in stream prepare: ${streamText}`,
    );
    const hasRoutableIpv6 = Object.values(os.networkInterfaces())
      .flat()
      .some(
        (iface) =>
          iface &&
          !iface.internal &&
          iface.family === 'IPv6' &&
          !iface.address.toLowerCase().startsWith('fe80:'),
      );
    if (hasRoutableIpv6) {
      assert(streamText.includes('ipv6'), `Expected IPv6 endpoint in stream prepare: ${streamText}`);
    }
    assert(streamText.includes('artemis://connect'), `Expected Artemis profile in stream prepare: ${streamText}`);
    console.log(
      `[E2E] MCP 串流体检 + ${hasRoutableIpv6 ? 'IPv6 首选' : 'IPv4 LAN 回退'}路由 (${streamPayload.recommendedEndpoint.kind}) + Android Artemis 配置生成通过`,
    );

    console.log('[E2E] 4/7 验证临时协助码接入 + AI 执行 + 本机 API 一键急停撤销...');
    const assistStatus = assistAgent.getStatus();
    assert(assistStatus.assistCode && assistStatus.pin, 'Assist invite missing');
    assert(assistStatus.localApiPort > 0, 'Local API port missing');

    assistController = new NexDeskClient({
      serverUrl,
      controllerLabel: 'E2E-Helper',
      controllerId: 'e2e-assist-controller',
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

    const revokeResp = await fetch(`http://127.0.0.1:${assistStatus.localApiPort}/api/agent/revoke`, {
      method: 'POST',
    });
    assert.equal(revokeResp.status, 200);
    await new Promise((r) => setTimeout(r, 200));

    await assert.rejects(
      () =>
        assistController.rpc(
          session.sessionId,
          'shell.exec',
          { command: 'echo SHOULD_FAIL', shell: 'cmd' },
          'ai:mcp',
        ),
      /closed|not found|invalid|session|revoked|disconnected/i,
    );
    console.log('[E2E] 临时协助模式 + 一键急停撤销（含直连同步断联）验收通过');

    console.log('[E2E] 5/7 验证本地 Gateway 静态前端托管 + 移动端接入信息 API...');
    gateway = await createLocalGateway({
      host: '127.0.0.1',
      port: 0,
      config: {
        serverUrl,
        ownerToken: OWNER_TOKEN,
      },
    });
    const gwBase = gateway.url;

    const htmlRes = await fetch(`${gwBase}/`);
    assert.equal(htmlRes.status, 200, 'Expected Gateway to serve desktop-ui index.html');
    const htmlBody = await htmlRes.text();
    assert(htmlBody.includes('<title>NexDesk'), 'Expected NexDesk SPA HTML from Gateway');

    const mobileRes = await fetch(`${gwBase}/api/mobile/connect-info`);
    assert.equal(mobileRes.status, 200);
    const mobileJson = await mobileRes.json();
    assert(mobileJson.serverUrl, 'Expected serverUrl in /api/mobile/connect-info');

    const meshRes = await fetch(`${gwBase}/api/mesh/status`);
    assert.equal(meshRes.status, 200);
    const meshJson = await meshRes.json();
    assert(Array.isArray(meshJson.peers), 'Expected peers array in /api/mesh/status');
    console.log(`[E2E] Gateway 静态前端托管 + /api/mobile/connect-info + /api/mesh/status 验收通过 (port=${gateway.port})`);

    console.log('[E2E] 6/7 验证桌面与 MCP 共享 Gateway、并发连接和信任重连...');
    const ownedArgs = { deviceId: 'dev-e2e-owned', scopes: ['view_screen', 'ai_automation'] };
    const desktop = await fetch(gwBase + '/api/connect/owned', {
      method: 'POST',
      body: JSON.stringify(ownedArgs),
    });
    assert.equal(desktop.status, 200);
    const desktopSession = await desktop.json();
    sharedMcp = await openMcp(serverUrl, gwBase);
    assert.equal((await callMcp(sharedMcp, 'nexdesk_transport_info')).sessionId, desktopSession.sessionId);
    assert.equal((await callMcp(sharedMcp, 'nexdesk_sys_info')).device.deviceId, ownedArgs.deviceId);
    const shared = await callMcp(sharedMcp, 'nexdesk_connect_owned', ownedArgs);
    assert.equal(shared.reused, true);
    assert.equal(shared.session.sessionId, desktopSession.sessionId);
    const expandedScopes = { ...ownedArgs, scopes: [...ownedArgs.scopes, 'input_control'] };
    const [expanded, equivalent] = await Promise.all([
      callMcp(sharedMcp, 'nexdesk_connect_owned', expandedScopes),
      callMcp(sharedMcp, 'nexdesk_connect_owned', expandedScopes),
    ]);
    assert.notEqual(expanded.session.sessionId, desktopSession.sessionId);
    assert.equal(expanded.session.sessionId, equivalent.session.sessionId);
    assert.equal([expanded, equivalent].filter((item) => item.reused).length, 1);
    await callMcp(sharedMcp, 'nexdesk_disconnect', { sessionId: expanded.session.sessionId });

    const invite = assistAgent.getStatus();
    const assisted = await callMcp(sharedMcp, 'nexdesk_connect_assist', {
      assistCode: invite.assistCode, pin: invite.pin, scopes: ['view_screen', 'ai_automation'],
    });
    const { hosts } = await callMcp(sharedMcp, 'nexdesk_saved_hosts');
    const saved = hosts.find(({ deviceId }) => deviceId === assisted.session.deviceId);
    assert(saved?.online);
    assert.equal(saved.trustToken, undefined);
    await callMcp(sharedMcp, 'nexdesk_disconnect', { sessionId: assisted.session.sessionId });
    const trustedArgs = { deviceId: saved.deviceId, scopes: ['view_screen', 'ai_automation'] };
    const trusted = await callMcp(sharedMcp, 'nexdesk_connect_trusted', trustedArgs);
    assert.notEqual(trusted.session.sessionId, assisted.session.sessionId);

    await sharedMcp.close();
    const statusAfterExit = await (await fetch(gwBase + '/api/status')).json();
    assert.deepEqual(statusAfterExit.activeSessions.map(({ sessionId }) => sessionId).sort(),
      [desktopSession.sessionId, trusted.session.sessionId].sort());
    sharedMcp = await openMcp(serverUrl, gwBase);
    const reuseTrusted = await callMcp(sharedMcp, 'nexdesk_connect_trusted', trustedArgs);
    assert.equal(reuseTrusted.reused, true);
    assert.equal(reuseTrusted.session.sessionId, trusted.session.sessionId);
    assert.equal((await callMcp(sharedMcp, 'nexdesk_sys_info')).device.deviceId, saved.deviceId);
    console.log('[E2E] Gateway 共用会话、按权限复用、MCP 退出保留及免码重连通过');

    console.log('[E2E] 7/7 检查审计记录完整性...');
    const audit = signaling.getAuditEvents();
    assert(audit.some((event) => event.sessionId === desktopSession.sessionId && event.actor === 'ai:mcp'));
    assert(audit.length >= 4, `Expected >=4 audit events, got ${audit.length}`);
    console.log(`[E2E] 全部 Phase 1 + 2 + 3 全链路端到端验收通过！累计记录审计事件 ${audit.length} 条。`);
  } finally {
    await sharedMcp?.close().catch(() => {});
    await gateway?.close().catch(() => {});
    await mcpClient?.close().catch(() => {});
    await assistController?.close().catch(() => {});
    await ownedAgent.stop().catch(() => {});
    await assistAgent.stop().catch(() => {});
    await signaling.stop().catch(() => {});
    await fs.rm(stateDir, { recursive: true, force: true });
  }
}

main().catch((err) => {
  console.error('[E2E FAILED]', err);
  process.exit(1);
});
