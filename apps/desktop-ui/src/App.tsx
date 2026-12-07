import React, { useEffect, useMemo, useState } from 'react';
import {
  Activity,
  Bot,
  Camera,
  Check,
  Copy,
  Cpu,
  ExternalLink,
  EyeOff,
  FolderOpen,
  Gamepad2,
  Globe,
  MonitorPlay,
  Network,
  Package,
  Power,
  Radio,
  RefreshCw,
  Settings,
  ShieldAlert,
  ShieldCheck,
  Smartphone,
  Terminal,
  Wifi,
  Zap,
} from 'lucide-react';
import type { AuditEvent, DeviceInfo, FsEntry, StreamStatusReport } from '@nexdesk/protocol';
import {
  DEFAULT_GATEWAY_URL,
  GatewayApi,
  LocalAgentApi,
  type ActiveSessionView,
  type GatewayStatus,
  type LocalAgentStatus,
  type MeshLocalStatus,
  type MobileConnectInfo,
} from './api';

type NavView = 'console' | 'mesh' | 'assist-host' | 'ai-mcp' | 'mobile-deploy' | 'telemetry';
type SessionTab = 'stream' | 'terminal' | 'screen' | 'files';

interface StreamPreset {
  id: string;
  title: string;
  desc: string;
  width: number;
  height: number;
  fps: number;
  bitrateKbps: number;
  chroma444: boolean;
  hdr: boolean;
  useVirtualDisplay: boolean;
  privacyScreen: boolean;
}

const STREAM_PRESETS: StreamPreset[] = [
  {
    id: 'code-444',
    title: '写代码 / 办公锐利 4:4:4',
    desc: '2560×1440 · 60fps · YUV 4:4:4 · 虚拟屏无黑边',
    width: 2560,
    height: 1440,
    fps: 60,
    bitrateKbps: 35000,
    chroma444: true,
    hdr: false,
    useVirtualDisplay: true,
    privacyScreen: true,
  },
  {
    id: 'game-144',
    title: '高刷游戏串流 144Hz',
    desc: '1920×1080 · 144fps · 低延迟 · 虚拟屏 + HDR',
    width: 1920,
    height: 1080,
    fps: 144,
    bitrateKbps: 55000,
    chroma444: false,
    hdr: true,
    useVirtualDisplay: true,
    privacyScreen: false,
  },
  {
    id: 'uhd-120',
    title: '4K 旗舰全能模式',
    desc: '3840×2160 · 120fps · 80Mbps · IPv6 直连推荐',
    width: 3840,
    height: 2160,
    fps: 120,
    bitrateKbps: 80000,
    chroma444: true,
    hdr: true,
    useVirtualDisplay: true,
    privacyScreen: false,
  },
];

const gatewayApi = new GatewayApi();
const localAgentApi = new LocalAgentApi();

function formatTransportBadge(session: ActiveSessionView): { label: string; tone: 'cyan' | 'blue' | 'amber' } {
  const rtt = typeof session.directRttMs === 'number' ? ` · ${session.directRttMs}ms` : '';
  switch (session.transport) {
    case 'direct-ipv6':
      return { label: `IPv6 点对点直连${rtt}`, tone: 'cyan' };
    case 'direct-lan':
      return { label: `局域网直连${rtt}`, tone: 'cyan' };
    case 'direct-mesh':
      return { label: `组网直连${rtt}`, tone: 'blue' };
    default:
      return { label: '信令控路中继', tone: 'amber' };
  }
}

export function App() {
  const [view, setView] = useState<NavView>('console');
  const [gatewayStatus, setGatewayStatus] = useState<GatewayStatus | null>(null);
  const [gatewayError, setGatewayError] = useState<string | null>(null);
  const [devices, setDevices] = useState<DeviceInfo[]>([]);
  const [auditEvents, setAuditEvents] = useState<AuditEvent[]>([]);
  const [localAgent, setLocalAgent] = useState<LocalAgentStatus | null>(null);
  const [meshStatus, setMeshStatus] = useState<MeshLocalStatus | null>(null);
  const [launchingMesh, setLaunchingMesh] = useState(false);
  const [mcpConfigJson, setMcpConfigJson] = useState<string>('');
  const [mobileInfo, setMobileInfo] = useState<MobileConnectInfo | null>(null);
  const [copiedKey, setCopiedKey] = useState<string | null>(null);

  // Signaling config editor
  const [showServerConfig, setShowServerConfig] = useState(false);
  const [serverUrlDraft, setServerUrlDraft] = useState('');
  const [ownerTokenDraft, setOwnerTokenDraft] = useState('');

  // Assist connect form
  const [assistCodeInput, setAssistCodeInput] = useState('');
  const [assistPinInput, setAssistPinInput] = useState('');
  const [connecting, setConnecting] = useState(false);
  const [notice, setNotice] = useState<string | null>(null);

  // Active session workspace
  const [selectedSessionId, setSelectedSessionId] = useState<string | null>(null);
  const [sessionTab, setSessionTab] = useState<SessionTab>('stream');
  const [selectedPreset, setSelectedPreset] = useState<string>('code-444');
  const [streamInfo, setStreamInfo] = useState<string>('');
  const [streamReport, setStreamReport] = useState<StreamStatusReport | null>(null);
  const [privacyEnabled, setPrivacyEnabled] = useState(false);

  // Terminal state
  const [shellKind, setShellKind] = useState<'pwsh' | 'powershell' | 'cmd'>('pwsh');
  const [cmdInput, setCmdInput] = useState('Get-ComputerInfo | Select-Object CsName, OsName, OsVersion');
  const [terminalLog, setTerminalLog] = useState<string>('');
  const [runningCmd, setRunningCmd] = useState(false);

  // Screen preview
  const [screenShotSrc, setScreenShotSrc] = useState<string | null>(null);
  const [screenMeta, setScreenMeta] = useState<string>('');
  const [capturing, setCapturing] = useState(false);

  // File explorer
  const [remoteDir, setRemoteDir] = useState('C:\\Users');
  const [remoteEntries, setRemoteEntries] = useState<FsEntry[]>([]);
  const [loadingFiles, setLoadingFiles] = useState(false);

  const activeSessions = gatewayStatus?.activeSessions ?? [];
  const activeSession: ActiveSessionView | undefined = useMemo(
    () => activeSessions.find((s) => s.sessionId === selectedSessionId) ?? activeSessions[0],
    [activeSessions, selectedSessionId],
  );

  async function refreshAll() {
    try {
      const [status, devRes, audRes, meshRes] = await Promise.all([
        gatewayApi.getStatus(),
        gatewayApi.listDevices().catch(() => ({ devices: [] })),
        gatewayApi.getAudit().catch(() => ({ events: [] })),
        gatewayApi.getMeshStatus().catch(() => null),
      ]);
      setGatewayStatus(status);
      if (!serverUrlDraft && status.serverUrl) setServerUrlDraft(status.serverUrl);
      setDevices(devRes.devices);
      setAuditEvents(audRes.events);
      if (meshRes) setMeshStatus(meshRes);
      setGatewayError(null);
      if (!selectedSessionId && status.activeSessions.length > 0) {
        setSelectedSessionId(status.activeSessions[0].sessionId);
      }
    } catch (err) {
      setGatewayError(err instanceof Error ? err.message : String(err));
    }

    try {
      const agentStatus = await localAgentApi.getStatus();
      setLocalAgent(agentStatus);
    } catch {
      setLocalAgent(null);
    }
  }

  useEffect(() => {
    void refreshAll();
    void gatewayApi
      .getMcpConfig()
      .then((res) => setMcpConfigJson(JSON.stringify(res, null, 2)))
      .catch(() => {});
    void gatewayApi
      .getMobileConnectInfo()
      .then((res) => setMobileInfo(res))
      .catch(() => {});

    const timer = window.setInterval(() => {
      void refreshAll();
    }, 5000);

    let es: EventSource | null = null;
    try {
      es = new EventSource(`${DEFAULT_GATEWAY_URL}/api/events`);
      es.onmessage = (ev) => {
        try {
          const payload = JSON.parse(ev.data) as { type?: string; event?: AuditEvent };
          if (payload.type === 'audit' && payload.event) {
            setAuditEvents((prev) => [payload.event!, ...prev].slice(0, 200));
          } else if (
            payload.type === 'session.closed' ||
            payload.type === 'transport' ||
            payload.type === 'transport.changed'
          ) {
            void refreshAll();
          }
        } catch {
          // ignore malformed event
        }
      };
    } catch {
      // ignore SSE failure when gateway offline
    }

    return () => {
      window.clearInterval(timer);
      es?.close();
    };
  }, []);

  function copyText(key: string, text: string) {
    void navigator.clipboard.writeText(text);
    setCopiedKey(key);
    window.setTimeout(() => setCopiedKey(null), 1600);
  }

  async function handleSaveServerConfig(e: React.FormEvent) {
    e.preventDefault();
    if (!serverUrlDraft.trim()) return;
    try {
      await gatewayApi.updateConfig(serverUrlDraft.trim(), ownerTokenDraft.trim());
      setShowServerConfig(false);
      setNotice(`信令中心已切换至 ${serverUrlDraft.trim()}`);
      await refreshAll();
    } catch (err) {
      setNotice(`切换信令中心失败：${err instanceof Error ? err.message : String(err)}`);
    }
  }

  async function handleConnectOwned(deviceId: string) {
    setConnecting(true);
    setNotice(null);
    try {
      const session = await gatewayApi.connectOwned(deviceId);
      setSelectedSessionId(session.sessionId);
      setNotice(`已连接自有设备 ${session.device.name}`);
      await refreshAll();
    } catch (err) {
      setNotice(`连接失败：${err instanceof Error ? err.message : String(err)}`);
    } finally {
      setConnecting(false);
    }
  }

  async function handleWakeOfflineDevice(dev: DeviceInfo) {
    const mac = dev.macAddresses?.[0];
    if (!mac) {
      setNotice(`设备 ${dev.name} 尚未记录 MAC 地址，无法发送 WOL 魔术包。`);
      return;
    }
    const relaySession = activeSessions.find((s) => s.device.online && s.device.deviceId !== dev.deviceId);
    if (!relaySession) {
      setNotice(`请先连接同局域网内的任意一台在线主机，再点击唤醒 ${dev.name} (${mac})。`);
      return;
    }
    try {
      const res = await gatewayApi.sendWol(relaySession.sessionId, mac);
      setNotice(`已通过 ${relaySession.device.name} 向 ${dev.name} (${res.mac}) 发送 WOL 唤醒包 (${res.broadcast}:${res.port})`);
    } catch (err) {
      setNotice(`WOL 发送失败：${err instanceof Error ? err.message : String(err)}`);
    }
  }

  async function handleConnectAssist(e: React.FormEvent) {
    e.preventDefault();
    if (!assistCodeInput.trim() || !assistPinInput.trim()) return;
    setConnecting(true);
    setNotice('已发送临时协助请求，等待对方在屏幕上勾选权限并点同意...');
    try {
      const session = await gatewayApi.connectAssist(assistCodeInput.trim(), assistPinInput.trim());
      setSelectedSessionId(session.sessionId);
      setNotice(`协助已获批准：${session.device.name}（授权：${session.grantedScopes.join(', ')}）`);
      setAssistCodeInput('');
      setAssistPinInput('');
      await refreshAll();
    } catch (err) {
      setNotice(`协助连接被拒或失败：${err instanceof Error ? err.message : String(err)}`);
    } finally {
      setConnecting(false);
    }
  }

  async function handleDisconnect(sessionId: string) {
    try {
      await gatewayApi.disconnect(sessionId);
      if (selectedSessionId === sessionId) setSelectedSessionId(null);
      setStreamReport(null);
      await refreshAll();
    } catch (err) {
      setNotice(`断开失败：${err instanceof Error ? err.message : String(err)}`);
    }
  }

  async function handleLaunchStream() {
    if (!activeSession) return;
    const preset = STREAM_PRESETS.find((p) => p.id === selectedPreset) ?? STREAM_PRESETS[0];
    setStreamInfo('正在探测 IPv6 候选路径与 Apollo 虚拟屏...');
    try {
      const res = await gatewayApi.launchStream(activeSession.sessionId, {
        width: preset.width,
        height: preset.height,
        fps: preset.fps,
        bitrateKbps: preset.bitrateKbps,
        chroma444: preset.chroma444,
        hdr: preset.hdr,
        useVirtualDisplay: preset.useVirtualDisplay,
        privacyScreen: preset.privacyScreen,
      });
      const artemisLine = res.prepare.artemisProfile
        ? `Android Artemis DeepLink:\n${res.prepare.artemisProfile.deepLink}`
        : '';
      setStreamInfo(
        [
          `状态: ${res.launched ? '已拉起本机 Moonlight-QT' : '已生成最优连接方案（本机未检测到 Moonlight-QT，可手动执行以下命令）'}`,
          `优选通道: ${res.prepare.recommendedEndpoint ? `${res.prepare.recommendedEndpoint.kind.toUpperCase()} -> ${res.prepare.recommendedEndpoint.host}:${res.prepare.recommendedEndpoint.port}` : '未发现直连端点（需 EasyTier/中继）'}`,
          `Apollo 服务: ${res.prepare.stream.apolloRunning ? '运行中' : res.prepare.stream.apolloInstalled ? '已安装未启动' : '未安装'}`,
          `虚拟屏驱动: ${res.prepare.stream.virtualDisplayAvailable ? '就绪' : '待安装 Apollo / SudoVDA'}`,
          `Moonlight 启动命令:\n${res.command}`,
          artemisLine,
        ]
          .filter(Boolean)
          .join('\n\n'),
      );
    } catch (err) {
      setStreamInfo(`串流准备失败：${err instanceof Error ? err.message : String(err)}`);
    }
  }

  async function handleInspectStreamStatus() {
    if (!activeSession) return;
    try {
      const report = await gatewayApi.getStreamStatus(activeSession.sessionId);
      setStreamReport(report);
      setPrivacyEnabled(Boolean(report.stream.privacyScreenActive));
    } catch (err) {
      setNotice(`串流体检失败：${err instanceof Error ? err.message : String(err)}`);
    }
  }

  async function handleTogglePrivacy() {
    if (!activeSession) return;
    try {
      const next = !privacyEnabled;
      const res = await gatewayApi.setPrivacyScreen(activeSession.sessionId, next);
      setPrivacyEnabled(res.enabled);
      setNotice(`隐私屏状态已更新：${res.message}`);
    } catch (err) {
      setNotice(`切换隐私屏失败：${err instanceof Error ? err.message : String(err)}`);
    }
  }

  async function handleExec(e: React.FormEvent) {
    e.preventDefault();
    if (!activeSession || !cmdInput.trim()) return;
    setRunningCmd(true);
    const cmd = cmdInput.trim();
    setTerminalLog((prev) => `${prev}\n$ [${shellKind}] ${cmd}\n`);
    try {
      const res = await gatewayApi.rpc(activeSession.sessionId, 'shell.exec', {
        command: cmd,
        shell: shellKind,
      });
      setTerminalLog(
        (prev) =>
          `${prev}${res.stdout}${res.stderr ? `\n[stderr]\n${res.stderr}` : ''}\n--- exit=${res.exitCode} (${res.durationMs}ms) ---\n`,
      );
    } catch (err) {
      setTerminalLog((prev) => `${prev}[ERROR] ${err instanceof Error ? err.message : String(err)}\n`);
    } finally {
      setRunningCmd(false);
    }
  }

  async function handleCaptureScreen() {
    if (!activeSession) return;
    setCapturing(true);
    try {
      const shot = await gatewayApi.rpc(activeSession.sessionId, 'screen.capture', {
        format: 'jpeg',
        quality: 80,
        maxWidth: 1600,
      });
      setScreenShotSrc(`data:${shot.mimeType};base64,${shot.base64}`);
      setScreenMeta(`Display #${shot.displayIndex} · ${shot.width}×${shot.height} · ${shot.mimeType}`);
    } catch (err) {
      setScreenMeta(`截屏失败：${err instanceof Error ? err.message : String(err)}`);
    } finally {
      setCapturing(false);
    }
  }

  async function handleListFiles(targetPath = remoteDir) {
    if (!activeSession) return;
    setLoadingFiles(true);
    try {
      const res = await gatewayApi.rpc(activeSession.sessionId, 'fs.list', { path: targetPath });
      setRemoteDir(res.path);
      setRemoteEntries(res.entries);
    } catch (err) {
      setNotice(`列目录失败：${err instanceof Error ? err.message : String(err)}`);
    } finally {
      setLoadingFiles(false);
    }
  }

  async function handleLaunchMeshUi() {
    setLaunchingMesh(true);
    setNotice(null);
    try {
      const res = await gatewayApi.launchMeshUi();
      setNotice(res.message);
      window.setTimeout(() => void refreshAll(), 1500);
    } catch (err) {
      setNotice(`启动 NexDesk 联机桌面客户端失败：${err instanceof Error ? err.message : String(err)}`);
    } finally {
      setLaunchingMesh(false);
    }
  }

  const navItems: Array<{ id: NavView; label: string; short: string; icon: React.ReactNode }> = [
    { id: 'console', label: '远程控制台', short: '远控', icon: <MonitorPlay size={16} /> },
    { id: 'mesh', label: '异地联机 / 组网', short: '联机', icon: <Gamepad2 size={16} /> },
    { id: 'assist-host', label: '本机被控 / 协助码', short: '协助', icon: <ShieldCheck size={16} /> },
    { id: 'ai-mcp', label: 'AI / MCP 接入', short: 'AI', icon: <Bot size={16} /> },
    { id: 'mobile-deploy', label: '移动联动 / 分发', short: '分发', icon: <Smartphone size={16} /> },
    { id: 'telemetry', label: '操控审计流', short: '审计', icon: <Activity size={16} /> },
  ];

  return (
    <div className="shell">
      <aside className="rail">
        <div className="brand">
          <div className="brand-mark">
            <Zap size={18} />
          </div>
          <div>
            <div className="brand-title">NEXDESK</div>
            <div className="brand-sub">IPv6 串流 · AI 远控台</div>
          </div>
        </div>

        <nav className="nav">
          {navItems.map((item) => (
            <button
              key={item.id}
              className={`nav-item ${view === item.id ? 'active' : ''}`}
              onClick={() => setView(item.id)}
            >
              {item.icon}
              {item.label}
            </button>
          ))}
        </nav>

        <div className="rail-footer">
          <div className="health-row">
            <span>
              <span className={`dot ${gatewayStatus?.connectedToSignaling ? 'ok' : 'off'}`} />
              信令网关
            </span>
            <span className="mono">{gatewayStatus?.connectedToSignaling ? 'ONLINE' : 'OFFLINE'}</span>
          </div>
          <div className="health-row">
            <span>
              <span className={`dot ${localAgent?.online ? 'ok' : 'off'}`} />
              本机 Agent
            </span>
            <span className="mono">{localAgent ? localAgent.mode.toUpperCase() : 'STOPPED'}</span>
          </div>
          <div className="health-row">
            <span>
              <span className={`dot ${meshStatus?.running ? 'ok' : 'off'}`} />
              异地联机
            </span>
            <span className="mono">{meshStatus?.running ? meshStatus.virtualIpv4 || 'MESH' : 'IDLE'}</span>
          </div>
          <button className="btn" onClick={() => void refreshAll()}>
            <RefreshCw size={13} />
            刷新遥测
          </button>
        </div>
      </aside>

      <main className="main">
        <header className="topbar">
          <div className="topbar-left">
            <span className="topbar-title">
              {view === 'console' && '远程控制与双平面作业台'}
              {view === 'mesh' && '异地游戏联机与虚拟局域网 (EasyTier)'}
              {view === 'assist-host' && '本机被控状态与临时协助授权'}
              {view === 'ai-mcp' && '本机 AI 命令行与 MCP 桥接'}
              {view === 'mobile-deploy' && 'Android 联动 · 绿色协助包 · 自有域名部署'}
              {view === 'telemetry' && '实时操作审计与安全护栏日志'}
            </span>
            <button
              className="pill mono clickable"
              onClick={() => setShowServerConfig((v) => !v)}
              title="点击切换自有域名信令中心地址与密钥"
            >
              <Globe size={12} />
              {gatewayStatus?.serverUrl || '未配置信令中心'}
              <Settings size={11} />
            </button>
          </div>
          <div style={{ display: 'flex', gap: 8, alignItems: 'center' }}>
            <span className="pill cyan mono">在线 {devices.filter((d) => d.online).length}/{devices.length}</span>
            <span className="pill blue mono">会话 {activeSessions.length}</span>
          </div>
        </header>

        <div className="content">
          {showServerConfig && (
            <section className="panel">
              <div className="panel-head">
                <div className="panel-title">
                  <Settings size={15} color="#34e8c6" />
                  切换自有域名信令中心
                </div>
                <span className="muted">支持 wss://ctrl.你的域名/ws（IPv6 优先）与本地 ws://127.0.0.1:18790/ws</span>
              </div>
              <form className="config-bar" onSubmit={handleSaveServerConfig}>
                <input
                  className="input mono"
                  placeholder="wss://ctrl.your-domain.com/ws"
                  value={serverUrlDraft}
                  onChange={(e) => setServerUrlDraft(e.target.value)}
                />
                <input
                  className="input mono"
                  type="password"
                  placeholder="Owner Token（留空保持当前）"
                  value={ownerTokenDraft}
                  onChange={(e) => setOwnerTokenDraft(e.target.value)}
                />
                <button className="btn primary" type="submit">
                  应用并重连
                </button>
                <button className="btn" type="button" onClick={() => setShowServerConfig(false)}>
                  取消
                </button>
              </form>
            </section>
          )}

          {gatewayError && (
            <div className="banner-error">
              未连接到本机控制网关（<span className="mono">{DEFAULT_GATEWAY_URL}</span>）：{gatewayError}。请先运行{' '}
              <span className="mono">pnpm --filter @nexdesk/cli-mcp cli -- gateway</span>
            </div>
          )}
          {notice && <div className="banner-info">{notice}</div>}

          {view === 'console' && (
            <>
              <section className="panel">
                <div className="panel-head">
                  <div className="panel-title">
                    <Radio size={15} color="#34e8c6" />
                    快速接入他人电脑（临时协助模式）
                  </div>
                  <span className="muted">对方解压双击绿色协助包后，输入 9 位协助码与 6 位 PIN，经屏幕弹窗勾选同意即可人控 + AI 控</span>
                </div>
                <form className="assist-connect-bar" onSubmit={handleConnectAssist}>
                  <input
                    className="input mono"
                    placeholder="9 位协助码，例如 482-910-374"
                    value={assistCodeInput}
                    onChange={(e) => setAssistCodeInput(e.target.value)}
                  />
                  <input
                    className="input mono"
                    placeholder="6 位动态 PIN"
                    value={assistPinInput}
                    onChange={(e) => setAssistPinInput(e.target.value)}
                  />
                  <button className="btn primary" type="submit" disabled={connecting}>
                    <ShieldCheck size={15} />
                    {connecting ? '等待对方授权...' : '发起协助连接'}
                  </button>
                </form>
              </section>

              <div className="console-split">
                <section className="panel">
                  <div className="panel-head">
                    <div className="panel-title">
                      <Cpu size={15} color="#4ea1ff" />
                      设备矩阵（在线 & 可 WOL 离线主机）
                    </div>
                    <span className="muted mono">{devices.length} 台</span>
                  </div>
                  <div className="device-list">
                    {devices.length === 0 && (
                      <div className="muted" style={{ padding: '20px 6px' }}>
                        暂无已注册设备。可在本机运行{' '}
                        <span className="mono">pnpm --filter @nexdesk/agent dev -- --mode owned</span> 测试直连。
                      </div>
                    )}
                    {devices.map((dev) => {
                      const ipv6 = dev.endpoints.find((e) => e.kind === 'ipv6');
                      const existingSession = activeSessions.find((s) => s.device.deviceId === dev.deviceId);
                      const hasMac = Boolean(dev.macAddresses && dev.macAddresses.length > 0);
                      return (
                        <div
                          key={dev.deviceId}
                          className={`device-card ${existingSession ? 'connected' : ''}`}
                        >
                          <div className="device-card-top">
                            <div>
                              <div className="device-name">{dev.name}</div>
                              <div className="device-meta mono">
                                {dev.hostname} · {dev.platform}/{dev.arch} · {dev.mode}
                              </div>
                            </div>
                            <span className={`pill ${dev.online ? 'cyan' : ''}`}>
                              {dev.online ? 'ONLINE' : 'OFFLINE'}
                            </span>
                          </div>
                          <div className="badge-row">
                            {ipv6 && <span className="pill cyan mono">IPv6 直连就绪</span>}
                            {dev.stream.apolloRunning ? (
                              <span className="pill blue">Apollo 4K/144Hz</span>
                            ) : (
                              <span className="pill">控路 Agent</span>
                            )}
                            {dev.stream.virtualDisplayAvailable && <span className="pill amber">虚拟屏</span>}
                            {dev.stream.easyTierRunning && <span className="pill blue">EasyTier</span>}
                            {existingSession && (
                              <span className={`pill ${formatTransportBadge(existingSession).tone} mono`}>
                                <Wifi size={11} />
                                {formatTransportBadge(existingSession).label}
                              </span>
                            )}
                          </div>
                          <div style={{ display: 'flex', gap: 8 }}>
                            {existingSession ? (
                              <>
                                <button
                                  className="btn primary"
                                  style={{ flex: 1 }}
                                  onClick={() => setSelectedSessionId(existingSession.sessionId)}
                                >
                                  进入工作台
                                </button>
                                <button
                                  className="btn danger"
                                  onClick={() => void handleDisconnect(existingSession.sessionId)}
                                >
                                  <Power size={14} />
                                  断开
                                </button>
                              </>
                            ) : !dev.online && dev.mode === 'owned' && hasMac ? (
                              <button
                                className="btn amber"
                                style={{ flex: 1 }}
                                onClick={() => void handleWakeOfflineDevice(dev)}
                              >
                                <Power size={14} />
                                WOL 一键远程开机 ({dev.macAddresses?.[0]})
                              </button>
                            ) : (
                              <button
                                className="btn"
                                style={{ flex: 1 }}
                                disabled={!dev.online || connecting || dev.mode !== 'owned'}
                                onClick={() => void handleConnectOwned(dev.deviceId)}
                              >
                                {dev.mode === 'owned' ? '连接此自有设备' : '临时协助设备（请用协助码接入）'}
                              </button>
                            )}
                          </div>
                        </div>
                      );
                    })}
                  </div>
                </section>

                <section className="panel">
                  <div className="panel-head">
                    <div className="panel-title">
                      <Terminal size={15} color="#34e8c6" />
                      {activeSession ? `会话工作台 · ${activeSession.device.name}` : '会话工作台'}
                    </div>
                    {activeSession && (
                      <div style={{ display: 'flex', gap: 6, alignItems: 'center', flexWrap: 'wrap' }}>
                        <span className={`pill ${formatTransportBadge(activeSession).tone} mono`}>
                          <Wifi size={11} />
                          {formatTransportBadge(activeSession).label}
                        </span>
                        <span className="pill mono">{activeSession.sessionId.slice(0, 8)}</span>
                        <button
                          className="btn danger"
                          onClick={() => void handleDisconnect(activeSession.sessionId)}
                        >
                          <Power size={13} />
                          断开会话
                        </button>
                      </div>
                    )}
                  </div>

                  {!activeSession ? (
                    <div className="muted" style={{ padding: '44px 12px', textAlign: 'center' }}>
                      从左侧连接一台自有设备，或在上方输入对方 9 位临时协助码建立会话。建立后将自动尝试升级至 IPv6 点对点直连控路，并支持一键拉起 4K/144Hz/4:4:4 虚拟屏画面、远端终端与 AI 自动化接管。
                    </div>
                  ) : (
                    <>
                      <div className="badge-row" style={{ marginBottom: 14 }}>
                        {activeSession.grantedScopes.map((s) => (
                          <span key={s} className="pill blue mono">
                            {s}
                          </span>
                        ))}
                      </div>

                      <div className="workspace-tabs">
                        <button
                          className={`tab-btn ${sessionTab === 'stream' ? 'active' : ''}`}
                          onClick={() => setSessionTab('stream')}
                        >
                          <MonitorPlay size={14} />
                          高刷串流 & 虚拟屏
                        </button>
                        <button
                          className={`tab-btn ${sessionTab === 'terminal' ? 'active' : ''}`}
                          onClick={() => setSessionTab('terminal')}
                        >
                          <Terminal size={14} />
                          远程命令行
                        </button>
                        <button
                          className={`tab-btn ${sessionTab === 'screen' ? 'active' : ''}`}
                          onClick={() => setSessionTab('screen')}
                        >
                          <Camera size={14} />
                          低开销截屏
                        </button>
                        <button
                          className={`tab-btn ${sessionTab === 'files' ? 'active' : ''}`}
                          onClick={() => {
                            setSessionTab('files');
                            if (remoteEntries.length === 0) void handleListFiles();
                          }}
                        >
                          <FolderOpen size={14} />
                          文件浏览
                        </button>
                      </div>

                      {sessionTab === 'stream' && (
                        <div>
                          <div className="preset-grid">
                            {STREAM_PRESETS.map((p) => (
                              <button
                                key={p.id}
                                className={`preset-card ${selectedPreset === p.id ? 'selected' : ''}`}
                                onClick={() => setSelectedPreset(p.id)}
                              >
                                <div style={{ fontSize: 13, fontWeight: 600 }}>{p.title}</div>
                                <div className="muted" style={{ marginTop: 6 }}>
                                  {p.desc}
                                </div>
                              </button>
                            ))}
                          </div>
                          <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap' }}>
                            <button className="btn primary" onClick={() => void handleLaunchStream()}>
                              <MonitorPlay size={15} />
                              优选 IPv6 直连并拉起高刷画面
                            </button>
                            <button className="btn" onClick={() => void handleInspectStreamStatus()}>
                              <Activity size={14} />
                              远端串流体检
                            </button>
                            <button
                              className={`btn ${privacyEnabled ? 'amber' : ''}`}
                              onClick={() => void handleTogglePrivacy()}
                            >
                              <EyeOff size={14} />
                              {privacyEnabled ? '关闭隐私黑屏' : '开启隐私黑屏'}
                            </button>
                          </div>

                          {streamReport && (
                            <div className="status-grid">
                              <div className="status-tile">
                                <div className="code-label">串流底座与虚拟屏</div>
                                <div className="badge-row" style={{ marginTop: 8 }}>
                                  <span className={`pill ${streamReport.stream.apolloRunning ? 'cyan' : 'amber'}`}>
                                    Apollo: {streamReport.stream.apolloRunning ? '运行中' : streamReport.stream.apolloInstalled ? '已装未启' : '未装'}
                                  </span>
                                  <span className={`pill ${streamReport.stream.virtualDisplayAvailable ? 'cyan' : 'amber'}`}>
                                    虚拟屏: {streamReport.stream.virtualDisplayAvailable ? '就绪' : '待装'}
                                  </span>
                                  <span className={`pill ${streamReport.firewallReady ? 'cyan' : 'amber'}`}>
                                    防火墙: {streamReport.firewallReady ? '已放行' : '待配置'}
                                  </span>
                                </div>
                              </div>
                              <div className="status-tile">
                                <div className="code-label">建议操作</div>
                                <ul style={{ margin: '8px 0 0 16px', padding: 0, fontSize: 12, color: '#cfe4ff' }}>
                                  {streamReport.recommendations.length > 0 ? (
                                    streamReport.recommendations.map((r, i) => <li key={i}>{r}</li>)
                                  ) : (
                                    <li>串流与直连环境全部就绪，可直接开 4K/144Hz！</li>
                                  )}
                                </ul>
                              </div>
                            </div>
                          )}

                          {streamInfo && (
                            <pre className="code-block mono" style={{ marginTop: 14 }}>
                              {streamInfo}
                            </pre>
                          )}
                        </div>
                      )}

                      {sessionTab === 'terminal' && (
                        <div>
                          <div className="terminal-box mono">
                            {terminalLog || '已接入远端受控 Shell（经 NexDesk 安全护栏与审计记录）。在下方输入命令回车执行。'}
                          </div>
                          <form className="cmd-row" onSubmit={handleExec}>
                            <select
                              className="input mono"
                              value={shellKind}
                              onChange={(e) => setShellKind(e.target.value as 'pwsh' | 'powershell' | 'cmd')}
                            >
                              <option value="pwsh">pwsh</option>
                              <option value="powershell">powershell</option>
                              <option value="cmd">cmd</option>
                            </select>
                            <input
                              className="input mono"
                              value={cmdInput}
                              onChange={(e) => setCmdInput(e.target.value)}
                              placeholder="输入 PowerShell 或 CMD 命令..."
                            />
                            <button className="btn primary" type="submit" disabled={runningCmd}>
                              {runningCmd ? '执行中...' : '执行'}
                            </button>
                          </form>
                        </div>
                      )}

                      {sessionTab === 'screen' && (
                        <div>
                          <div style={{ display: 'flex', alignItems: 'center', gap: 10, marginBottom: 12 }}>
                            <button className="btn primary" onClick={() => void handleCaptureScreen()} disabled={capturing}>
                              <Camera size={14} />
                              {capturing ? '抓取中...' : '抓取远端实时画面'}
                            </button>
                            <span className="muted mono">{screenMeta}</span>
                          </div>
                          <div className="screen-frame">
                            {screenShotSrc ? (
                              <img src={screenShotSrc} alt="Remote screen capture" />
                            ) : (
                              <span className="muted">点击上方按钮通过 NexDesk.WinBridge 抓取高清屏幕快照</span>
                            )}
                          </div>
                        </div>
                      )}

                      {sessionTab === 'files' && (
                        <div>
                          <div style={{ display: 'flex', gap: 8, marginBottom: 12 }}>
                            <input
                              className="input mono"
                              value={remoteDir}
                              onChange={(e) => setRemoteDir(e.target.value)}
                            />
                            <button className="btn primary" onClick={() => void handleListFiles()} disabled={loadingFiles}>
                              {loadingFiles ? '读取中...' : '打开目录'}
                            </button>
                          </div>
                          <table className="audit-table mono">
                            <thead>
                              <tr>
                                <th>名称</th>
                                <th>类型</th>
                                <th>大小</th>
                              </tr>
                            </thead>
                            <tbody>
                              {remoteEntries.map((entry) => (
                                <tr
                                  key={entry.path}
                                  style={{ cursor: entry.isDir ? 'pointer' : 'default' }}
                                  onClick={() => entry.isDir && void handleListFiles(entry.path)}
                                >
                                  <td style={{ color: entry.isDir ? '#4ea1ff' : '#edf3fb' }}>{entry.name}</td>
                                  <td>{entry.isDir ? 'DIR' : 'FILE'}</td>
                                  <td>{entry.isDir ? '-' : `${(entry.size / 1024).toFixed(1)} KB`}</td>
                                </tr>
                              ))}
                            </tbody>
                          </table>
                        </div>
                      )}
                    </>
                  )}
                </section>
              </div>
            </>
          )}

          {view === 'mesh' && (
            <>
              <section className="panel mesh-hero-panel">
                <div className="mesh-hero-top">
                  <div>
                    <div className="mesh-hero-kicker">
                      <span className={`pill ${meshStatus?.running ? 'cyan' : ''}`}>
                        {meshStatus?.running ? '虚拟局域网在线' : '待命 · 未加入房间'}
                      </span>
                      {meshStatus?.roomTitle && (
                        <span className="pill blue">房间：{meshStatus.roomTitle}</span>
                      )}
                      {meshStatus?.natType && (
                        <span className="pill mono">NAT: {meshStatus.natType}</span>
                      )}
                    </div>
                    <h2 className="mesh-hero-title">
                      {meshStatus?.running
                        ? `本机虚拟 IP：${meshStatus.virtualIpv4 || '分配中...'}`
                        : 'NexDesk 联机 — 专为异地游戏打造的低延迟虚拟局域网'}
                    </h2>
                    <p className="muted" style={{ margin: '6px 0 0', lineHeight: 1.6 }}>
                      {meshStatus?.running
                        ? `虚拟网卡 ${meshStatus.deviceName ?? 'NexDeskMesh'} 已就绪；NexDesk 串流与局域网游戏（Minecraft / 泰拉瑞亚 / 饥荒 / 魔兽 / 帕鲁）均可直接通过虚拟 IP 互通。`
                        : '底层集成 EasyTier + WinDivert 局域网广播转发 + KCP 抗丢包 + 自动网卡跃点/防火墙放行；支持一键生成 NXM1- 邀请码，好友粘贴即可直连开黑。'}
                    </p>
                  </div>
                  <div className="mesh-hero-actions">
                    <button
                      className="btn primary"
                      disabled={launchingMesh}
                      onClick={() => void handleLaunchMeshUi()}
                    >
                      <ExternalLink size={15} />
                      {launchingMesh ? '正在拉起桌面端...' : '打开桌面联机客户端 (NexDesk.Mesh)'}
                    </button>
                    {meshStatus?.running && meshStatus.virtualIpv4 && (
                      <button
                        className="btn"
                        onClick={() => copyText('mesh-ip', meshStatus.virtualIpv4!)}
                      >
                        {copiedKey === 'mesh-ip' ? <Check size={14} /> : <Copy size={14} />}
                        {copiedKey === 'mesh-ip' ? '已复制虚拟 IP' : `复制 ${meshStatus.virtualIpv4}`}
                      </button>
                    )}
                    <button className="btn" onClick={() => void refreshAll()}>
                      <RefreshCw size={14} />
                      刷新状态
                    </button>
                  </div>
                </div>

                <div className="mesh-stat-grid">
                  <div className="mesh-stat-card">
                    <div className="mesh-stat-label">桌面客户端 (NexDesk.Mesh)</div>
                    <div className="mesh-stat-value mono">
                      {meshStatus?.executablePath ? '已构建就绪' : '待构建 (pnpm build:mesh)'}
                    </div>
                  </div>
                  <div className="mesh-stat-card">
                    <div className="mesh-stat-label">EasyTier 核心引擎</div>
                    <div className="mesh-stat-value mono">
                      {meshStatus?.easyTierPath ? '已就绪' : '客户端首次启动自动下载'}
                    </div>
                  </div>
                  <div className="mesh-stat-card">
                    <div className="mesh-stat-label">当前房间成员</div>
                    <div className="mesh-stat-value mono">
                      {meshStatus?.running
                        ? `${meshStatus.peers.length} 人（${meshStatus.peers.filter((p) => !p.isLocal && p.isP2P).length} 直连）`
                        : '未连接'}
                    </div>
                  </div>
                </div>
              </section>

              {meshStatus?.running ? (
                <section className="panel">
                  <div className="panel-head">
                    <div className="panel-title">
                      <Network size={16} color="#34e8c6" />
                      房间成员实时路由与延迟
                    </div>
                    <span className="muted mono">
                      网络 {meshStatus.networkName} · RPC {meshStatus.rpcPortal}
                    </span>
                  </div>
                  <table className="audit-table">
                    <thead>
                      <tr>
                        <th>玩家 / 设备</th>
                        <th>虚拟局域网 IP</th>
                        <th>连接方式</th>
                        <th>延迟</th>
                        <th>丢包</th>
                        <th>协议</th>
                        <th>流量</th>
                      </tr>
                    </thead>
                    <tbody className="mono">
                      {meshStatus.peers.map((peer) => {
                        const latClass =
                          peer.latencyMs == null
                            ? ''
                            : peer.latencyMs < 40
                              ? 'cyan'
                              : peer.latencyMs < 90
                                ? 'amber'
                                : 'danger';
                        return (
                          <tr key={peer.id || `${peer.hostname}-${peer.ipv4}`}>
                            <td>
                              <strong>{peer.hostname}</strong>{' '}
                              {peer.isLocal && <span className="pill blue">本机</span>}
                            </td>
                            <td>
                              {peer.ipv4 ? (
                                <button
                                  className="pill clickable mono"
                                  onClick={() => copyText(`peer-${peer.id}`, peer.ipv4)}
                                  title="点击复制该成员虚拟 IP"
                                >
                                  {peer.ipv4}
                                  {copiedKey === `peer-${peer.id}` ? <Check size={11} /> : <Copy size={11} />}
                                </button>
                              ) : (
                                <span className="muted">分配中...</span>
                              )}
                            </td>
                            <td>
                              <span className={`pill ${peer.isLocal ? 'blue' : peer.isP2P ? 'cyan' : 'amber'}`}>
                                {peer.isLocal ? '本机' : peer.isP2P ? 'P2P 直连' : peer.cost || '中继'}
                              </span>
                            </td>
                            <td>
                              <span className={`pill ${latClass}`}>
                                {peer.latencyMs == null ? (peer.isLocal ? '—' : '-') : `${peer.latencyMs.toFixed(1)} ms`}
                              </span>
                            </td>
                            <td>{peer.lossRate}</td>
                            <td>{peer.tunnel.toUpperCase()}</td>
                            <td className="muted">
                              {peer.rxBytes === '-' ? '-' : `↓ ${peer.rxBytes} / ↑ ${peer.txBytes}`}
                            </td>
                          </tr>
                        );
                      })}
                    </tbody>
                  </table>
                </section>
              ) : (
                <section className="panel">
                  <div className="panel-head">
                    <div className="panel-title">
                      <Gamepad2 size={16} color="#4ea1ff" />
                      3 步开始异地局域网游戏开黑
                    </div>
                  </div>
                  <div className="mesh-steps-grid">
                    <div className="mesh-step-card">
                      <div className="mesh-step-num mono">01</div>
                      <div className="mesh-step-title">启动 NexDesk 联机桌面端</div>
                      <p className="muted">
                        点击上方「打开桌面联机客户端」（需管理员权限创建 WinTun 虚拟网卡与 WinDivert 局域网广播转发）。
                      </p>
                    </div>
                    <div className="mesh-step-card">
                      <div className="mesh-step-num mono">02</div>
                      <div className="mesh-step-title">开房并把 NXM1 邀请码发好友</div>
                      <p className="muted">
                        房主一键创建房间并复制邀请文字，好友打开便携联机包粘贴整段即可自动加入并尝试 P2P 直连。
                      </p>
                    </div>
                    <div className="mesh-step-card">
                      <div className="mesh-step-num mono">03</div>
                      <div className="mesh-step-title">游戏内搜房或直连虚拟 IP</div>
                      <p className="muted">
                        客户端会自动拉高虚拟网卡优先级并放行防火墙，局域网广播自动透传；也可直接输入房主 10.144.x.x 地址连接。
                      </p>
                    </div>
                  </div>
                  <pre className="code-block mono" style={{ marginTop: 14 }}>
{`# 本机直接启动图形桌面端
powershell -ExecutionPolicy Bypass -File scripts/start-mesh.ps1

# 打包发给好友解压即用的独立游戏联机包（含 EasyTier 引擎 + WinTun + WinDivert）
powershell -ExecutionPolicy Bypass -File scripts/package-mesh.ps1 -SelfContained

# 命令行查询当前虚拟局域网与成员延迟
pnpm --filter @nexdesk/cli-mcp cli -- mesh status`}
                  </pre>
                </section>
              )}
            </>
          )}

          {view === 'assist-host' && (
            <section className="panel">
              <div className="panel-head">
                <div className="panel-title">
                  <ShieldAlert size={16} color="#f5b947" />
                  本机被控端 / 临时协助凭据
                </div>
                <div style={{ display: 'flex', gap: 8 }}>
                  {localAgent?.mode === 'assist' && (
                    <button className="btn" onClick={() => void localAgentApi.refreshAssist().then(refreshAll)}>
                      <RefreshCw size={13} />
                      刷新一次性协助码
                    </button>
                  )}
                  {localAgent?.activeController && (
                    <button className="btn danger" onClick={() => void localAgentApi.revoke().then(refreshAll)}>
                      <Power size={13} />
                      立即急停断开
                    </button>
                  )}
                </div>
              </div>

              {!localAgent ? (
                <div className="muted">
                  本机 Agent 尚未运行。如需把本机作为协助被控端分享给主控/AI，请运行：
                  <pre className="code-block mono" style={{ marginTop: 10 }}>
                    pnpm --filter @nexdesk/agent dev -- --mode assist
                  </pre>
                </div>
              ) : (
                <>
                  <div className="badge-row">
                    <span className="pill cyan mono">MODE: {localAgent.mode.toUpperCase()}</span>
                    <span className="pill mono">ID: {localAgent.deviceId}</span>
                    {localAgent.directPort && (
                      <span className="pill blue mono">直连端口 :{localAgent.directPort}</span>
                    )}
                    {localAgent.endpoints.some((e) => e.kind === 'ipv6') && (
                      <span className="pill cyan">公网 IPv6 已探测</span>
                    )}
                  </div>

                  {localAgent.assistCode && (
                    <div className="assist-code-hero">
                      <div className="code-vault">
                        <div className="code-label">9 位临时协助码（发给对方即可）</div>
                        <div className="code-value mono">{localAgent.assistCode}</div>
                      </div>
                      <div className="code-vault">
                        <div className="code-label">6 位动态 PIN</div>
                        <div className="code-value pin mono">{localAgent.pin ?? '------'}</div>
                      </div>
                    </div>
                  )}

                  {localAgent.assistCode && localAgent.pin && (
                    <button
                      className="btn primary"
                      onClick={() =>
                        copyText(
                          'assist-share',
                          `NexDesk 临时协助码：${localAgent.assistCode}  PIN：${localAgent.pin}`,
                        )
                      }
                    >
                      {copiedKey === 'assist-share' ? <Check size={14} /> : <Copy size={14} />}
                      {copiedKey === 'assist-share' ? '已复制分享信息' : '一键复制协助码和 PIN 发给协助方'}
                    </button>
                  )}

                  <div style={{ marginTop: 18 }}>
                    <div className="panel-title" style={{ marginBottom: 8 }}>
                      当前接入状态
                    </div>
                    {localAgent.activeController ? (
                      <div className="banner-info">
                        正在被 <strong>{localAgent.activeController.label}</strong> 协助 · 授权范围：
                        <span className="mono"> {localAgent.activeController.scopes.join(', ')}</span>
                      </div>
                    ) : (
                      <div className="muted">当前无外部主控接入，处于安全待命状态。</div>
                    )}
                  </div>
                </>
              )}
            </section>
          )}

          {view === 'ai-mcp' && (
            <section className="panel">
              <div className="panel-head">
                <div className="panel-title">
                  <Bot size={16} color="#34e8c6" />
                  让本机 AI 直接操控另一台电脑（25 个 MCP 工具 + CLI）
                </div>
                {mcpConfigJson && (
                  <button className="btn primary" onClick={() => copyText('mcp', mcpConfigJson)}>
                    {copiedKey === 'mcp' ? <Check size={14} /> : <Copy size={14} />}
                    {copiedKey === 'mcp' ? '已复制 MCP 配置' : '复制 MCP 配置 JSON'}
                  </button>
                )}
              </div>
              <p className="muted" style={{ marginTop: 0, lineHeight: 1.65 }}>
                将下方配置加入你的 T3 Code / Antigravity / Claude Code / Codex 的 MCP 设置后，你只需告诉 AI：
                「用 nexdesk 连上协助码 482-910-374（PIN 123456），看一眼对方屏幕并用命令行帮他修好网络/装好环境」，AI
                就会在对方点击屏幕弹窗同意后自动接管执行（并自动尝试升级至 IPv6 点对点直连），全程受高危命令护栏保护。
              </p>
              <pre className="code-block mono">
                {mcpConfigJson || '启动本机控制网关 (nexdesk gateway) 后自动生成精确到当前本机路径的 MCP 配置。'}
              </pre>
              <div className="panel-title" style={{ marginTop: 18, marginBottom: 8 }}>
                命令行直控与体检速查
              </div>
              <pre className="code-block mono">
{`# 一键体检本机 IPv6、信令服、Apollo/Moonlight/EasyTier 与 WinBridge
pnpm --filter @nexdesk/cli-mcp cli -- doctor

# 查看自有在线/离线设备、MAC 与 IPv6 状态
pnpm --filter @nexdesk/cli-mcp cli -- devices

# 用临时协助码执行远端 PowerShell 命令
pnpm --filter @nexdesk/cli-mcp cli -- exec 482-910-374 "ipconfig /all" --pin 123456

# 通过同网在线节点唤醒关机主机 (WOL)
pnpm --filter @nexdesk/cli-mcp cli -- wol AA:BB:CC:DD:EE:FF --via <onlineDeviceId>

# 准备 4K/120Hz/4:4:4 虚拟屏串流参数或开关隐私黑屏
pnpm --filter @nexdesk/cli-mcp cli -- stream status <deviceId>
pnpm --filter @nexdesk/cli-mcp cli -- stream privacy <deviceId> --on`}
              </pre>
            </section>
          )}

          {view === 'mobile-deploy' && (
            <>
              <section className="panel">
                <div className="panel-head">
                  <div className="panel-title">
                    <Smartphone size={16} color="#34e8c6" />
                    Android 主控端（Artemis 联动 + 手机浏览器直控）
                  </div>
                  <button
                    className="btn"
                    onClick={() =>
                      void gatewayApi
                        .getMobileConnectInfo()
                        .then((res) => setMobileInfo(res))
                        .catch((err) => setNotice(String(err)))
                    }
                  >
                    <RefreshCw size={13} />
                    刷新移动接入信息
                  </button>
                </div>
                <p className="muted" style={{ marginTop: 0, lineHeight: 1.65 }}>
                  支持两种 Android 使用方式：① 在手机安装配套工程 <span className="mono">apps/android-companion</span> +{' '}
                  <strong>Artemis</strong>（一键 IPv6 直连 120Hz 虚拟屏串流 + WOL + 发 AI 指令）；② 运行{' '}
                  <span className="mono">nexdesk gateway --host :: --mobile-access --access-pin 8899</span>，手机浏览器直接打开本控制台。
                </p>
                <pre className="code-block mono">
                  {mobileInfo ? JSON.stringify(mobileInfo, null, 2) : '网关离线或尚未获取到移动端接入信息。'}
                </pre>
              </section>

              <section className="panel">
                <div className="panel-head">
                  <div className="panel-title">
                    <Package size={16} color="#4ea1ff" />
                    发给别人用：绿色便携协助包 & 串流环境一键引导
                  </div>
                </div>
                <pre className="code-block mono">
{`# 1. 一键打包发给朋友的绿色免配置协助包 (附 SHA256SUMS.txt；加 -BundleNode 可实现目标机零 Node 依赖)
powershell -ExecutionPolicy Bypass -File scripts/package-portable.ps1 -BundleNode

# 2. 高刷串流环境体检（只读检查 GPU / IPv6 / Apollo / SudoVDA 虚拟屏 / Moonlight / EasyTier / 防火墙）
powershell -ExecutionPolicy Bypass -File scripts/setup-streaming.ps1 -CheckOnly

# 3. 挂载自有域名信令中心（详见 deploy/DEPLOY.md，支持 Lucky / Caddy / Docker / Windows WMI 常驻）
powershell -ExecutionPolicy Bypass -File deploy/start-signaling-detached.ps1`}
                </pre>
              </section>
            </>
          )}

          {view === 'telemetry' && (
            <section className="panel">
              <div className="panel-head">
                <div className="panel-title">
                  <Activity size={16} color="#4ea1ff" />
                  实时操作审计流
                </div>
                <span className="muted mono">共 {auditEvents.length} 条</span>
              </div>
              <table className="audit-table">
                <thead>
                  <tr>
                    <th>时间</th>
                    <th>执行者</th>
                    <th>方法</th>
                    <th>摘要</th>
                    <th>风险</th>
                    <th>状态</th>
                  </tr>
                </thead>
                <tbody className="mono">
                  {auditEvents.map((ev) => (
                    <tr key={ev.id}>
                      <td>{new Date(ev.timestamp).toLocaleTimeString()}</td>
                      <td>
                        <span className={`pill ${ev.actor.startsWith('ai:') ? 'cyan' : 'blue'}`}>{ev.actor}</span>
                      </td>
                      <td>{ev.method}</td>
                      <td style={{ maxWidth: 420, overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>
                        {ev.summary}
                      </td>
                      <td>
                        <span
                          className={`pill ${
                            ev.riskLevel === 'blocked' ? 'danger' : ev.riskLevel === 'confirm' ? 'amber' : ''
                          }`}
                        >
                          {ev.riskLevel}
                        </span>
                      </td>
                      <td>
                        <span className={`pill ${ev.status === 'ok' ? 'cyan' : 'danger'}`}>{ev.status}</span>
                      </td>
                    </tr>
                  ))}
                  {auditEvents.length === 0 && (
                    <tr>
                      <td colSpan={6} className="muted" style={{ textAlign: 'center', padding: 24 }}>
                        暂无审计记录。发起任意命令行、文件或截屏操控后将实时显示在这里。
                      </td>
                    </tr>
                  )}
                </tbody>
              </table>
            </section>
          )}
        </div>
      </main>

      <nav className="mobile-dock">
        {navItems.map((item) => (
          <button
            key={item.id}
            className={view === item.id ? 'active' : ''}
            onClick={() => setView(item.id)}
          >
            {item.icon}
            <span>{item.short}</span>
          </button>
        ))}
      </nav>
    </div>
  );
}
