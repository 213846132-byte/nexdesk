import React, { useEffect, useMemo, useState } from 'react';
import {
  Activity,
  Bot,
  Camera,
  Check,
  Copy,
  Cpu,
  FolderOpen,
  Globe,
  MonitorPlay,
  Power,
  Radio,
  RefreshCw,
  ShieldAlert,
  ShieldCheck,
  Terminal,
  Zap,
} from 'lucide-react';
import type { AuditEvent, DeviceInfo, FsEntry } from '@nexdesk/protocol';
import {
  DEFAULT_GATEWAY_URL,
  GatewayApi,
  LocalAgentApi,
  type ActiveSessionView,
  type GatewayStatus,
  type LocalAgentStatus,
} from './api';

type NavView = 'console' | 'assist-host' | 'ai-mcp' | 'telemetry';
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

export function App() {
  const [view, setView] = useState<NavView>('console');
  const [gatewayStatus, setGatewayStatus] = useState<GatewayStatus | null>(null);
  const [gatewayError, setGatewayError] = useState<string | null>(null);
  const [devices, setDevices] = useState<DeviceInfo[]>([]);
  const [auditEvents, setAuditEvents] = useState<AuditEvent[]>([]);
  const [localAgent, setLocalAgent] = useState<LocalAgentStatus | null>(null);
  const [mcpConfigJson, setMcpConfigJson] = useState<string>('');
  const [copiedKey, setCopiedKey] = useState<string | null>(null);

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
      const [status, devRes, audRes] = await Promise.all([
        gatewayApi.getStatus(),
        gatewayApi.listDevices().catch(() => ({ devices: [] })),
        gatewayApi.getAudit().catch(() => ({ events: [] })),
      ]);
      setGatewayStatus(status);
      setDevices(devRes.devices);
      setAuditEvents(audRes.events);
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
          } else if (payload.type === 'session.closed') {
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
      setStreamInfo(
        [
          `状态: ${res.launched ? '已拉起本机 Moonlight-QT' : '已生成最优连接方案（本机未检测到 Moonlight-QT，可手动执行以下命令）'}`,
          `优选通道: ${res.prepare.recommendedEndpoint ? `${res.prepare.recommendedEndpoint.kind.toUpperCase()} -> ${res.prepare.recommendedEndpoint.host}:${res.prepare.recommendedEndpoint.port}` : '未发现直连端点（需 EasyTier/中继）'}`,
          `Apollo 服务: ${res.prepare.stream.apolloRunning ? '运行中' : res.prepare.stream.apolloInstalled ? '已安装未启动' : '未安装'}`,
          `虚拟屏驱动: ${res.prepare.stream.virtualDisplayAvailable ? '就绪' : '待安装 SudoVDA / Apollo'}`,
          `启动命令:\n${res.command}`,
        ].join('\n'),
      );
    } catch (err) {
      setStreamInfo(`串流准备失败：${err instanceof Error ? err.message : String(err)}`);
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
          <button
            className={`nav-item ${view === 'console' ? 'active' : ''}`}
            onClick={() => setView('console')}
          >
            <MonitorPlay size={16} />
            远程控制台
          </button>
          <button
            className={`nav-item ${view === 'assist-host' ? 'active' : ''}`}
            onClick={() => setView('assist-host')}
          >
            <ShieldCheck size={16} />
            本机被控 / 协助码
          </button>
          <button
            className={`nav-item ${view === 'ai-mcp' ? 'active' : ''}`}
            onClick={() => setView('ai-mcp')}
          >
            <Bot size={16} />
            AI / MCP 接入
          </button>
          <button
            className={`nav-item ${view === 'telemetry' ? 'active' : ''}`}
            onClick={() => setView('telemetry')}
          >
            <Activity size={16} />
            操控审计流
          </button>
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
              {view === 'assist-host' && '本机被控状态与临时协助授权'}
              {view === 'ai-mcp' && '本机 AI 命令行与 MCP 桥接'}
              {view === 'telemetry' && '实时操作审计与安全护栏日志'}
            </span>
            {gatewayStatus?.serverUrl && (
              <span className="pill mono">
                <Globe size={12} />
                {gatewayStatus.serverUrl}
              </span>
            )}
          </div>
          <div style={{ display: 'flex', gap: 8, alignItems: 'center' }}>
            <span className="pill cyan mono">在线设备 {devices.filter((d) => d.online).length}</span>
            <span className="pill blue mono">活跃会话 {activeSessions.length}</span>
          </div>
        </header>

        <div className="content">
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
                  <span className="muted">对方运行 NexDesk 协助端后，输入 9 位协助码与 6 位 PIN，经对方屏幕勾选同意后立即可控</span>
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
                      在线设备列表
                    </div>
                    <span className="muted mono">{devices.length} 台</span>
                  </div>
                  <div className="device-list">
                    {devices.length === 0 && (
                      <div className="muted" style={{ padding: '20px 6px' }}>
                        暂无已注册在线设备。可在本机运行{' '}
                        <span className="mono">pnpm --filter @nexdesk/agent dev -- --mode owned</span> 测试直连。
                      </div>
                    )}
                    {devices.map((dev) => {
                      const ipv6 = dev.endpoints.find((e) => e.kind === 'ipv6');
                      const existingSession = activeSessions.find((s) => s.device.deviceId === dev.deviceId);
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
                              <span className="pill">控路 Agent 就绪</span>
                            )}
                            {dev.stream.virtualDisplayAvailable && <span className="pill amber">虚拟屏</span>}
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
                      <div style={{ display: 'flex', gap: 6, alignItems: 'center' }}>
                        <span className="pill cyan mono">{activeSession.sessionId.slice(0, 8)}</span>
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
                      从左侧连接一台自有设备，或在上方输入对方 9 位临时协助码建立会话。建立后可在此一键拉起高刷虚拟屏画面、跑远端终端、截屏或交给本机 AI 接管。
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
                          <button className="btn primary" onClick={() => void handleLaunchStream()}>
                            <MonitorPlay size={15} />
                            优选 IPv6 直连并拉起高刷画面
                          </button>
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
                  让本机 AI 直接操控另一台电脑（MCP + CLI）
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
                就会在对方点击屏幕弹窗同意后自动接管执行，并全程受高危命令护栏保护。
              </p>
              <pre className="code-block mono">
                {mcpConfigJson || '启动本机控制网关 (nexdesk gateway) 后自动生成精确到当前本机路径的 MCP 配置。'}
              </pre>
              <div className="panel-title" style={{ marginTop: 18, marginBottom: 8 }}>
                命令行直控速查
              </div>
              <pre className="code-block mono">
{`# 查看自有在线设备与 IPv6 / Apollo 状态
pnpm --filter @nexdesk/cli-mcp cli -- devices

# 用临时协助码执行远端 PowerShell 命令
pnpm --filter @nexdesk/cli-mcp cli -- exec 482-910-374 "ipconfig /all" --pin 123456

# 抓取对方高清屏幕并保存到本地
pnpm --filter @nexdesk/cli-mcp cli -- screen 482-910-374 --pin 123456 --out remote.jpg

# 准备 4K/120Hz/4:4:4 虚拟屏串流参数
pnpm --filter @nexdesk/cli-mcp cli -- stream prepare <deviceId> --fps 120 --444 --virtual`}
              </pre>
            </section>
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
    </div>
  );
}
