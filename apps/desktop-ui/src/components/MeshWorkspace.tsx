import React, { useEffect, useMemo, useState } from 'react';
import {
  Activity,
  BookOpen,
  Check,
  Copy,
  Download,
  ExternalLink,
  Gamepad2,
  Network,
  Play,
  Plus,
  Power,
  RefreshCw,
  Shield,
  Sliders,
  Trash2,
  Wrench,
} from 'lucide-react';
import type {
  GatewayApi,
  MeshCheckResult,
  MeshGameGuide,
  MeshLocalStatus,
  MeshPingResult,
  MeshSettingsDto,
} from '../api';

type MeshSubTab = 'lobby' | 'tuning' | 'games' | 'diag';

interface Props {
  api: GatewayApi;
  status: MeshLocalStatus | null;
  copiedKey: string | null;
  onCopy: (key: string, text: string, label?: string) => void;
  onRefresh: () => Promise<void>;
  onNotice: (message: string) => void;
}

function formatDuration(sec?: number): string {
  if (!sec || sec < 0) return '';
  const h = Math.floor(sec / 3600);
  const m = Math.floor((sec % 3600) / 60);
  const s = Math.floor(sec % 60);
  const pad = (n: number) => String(n).padStart(2, '0');
  return h > 0 ? `${h}:${pad(m)}:${pad(s)}` : `${pad(m)}:${pad(s)}`;
}

export function MeshWorkspace({ api, status, copiedKey, onCopy, onRefresh, onNotice }: Props) {
  const [subTab, setSubTab] = useState<MeshSubTab>('lobby');
  const [roomTitle, setRoomTitle] = useState('');
  const [joinCode, setJoinCode] = useState('');
  const [busy, setBusy] = useState(false);

  // Per-peer ping results
  const [pingMap, setPingMap] = useState<Record<string, MeshPingResult | { loading: true }>>({});

  // Settings drafts
  const [relayDraft, setRelayDraft] = useState('');
  const [nicknameDraft, setNicknameDraft] = useState('');
  const [subnetDraft, setSubnetDraft] = useState('');
  const [fixedIpDraft, setFixedIpDraft] = useState('');
  const [listenPortDraft, setListenPortDraft] = useState('11010');
  const [settingsSynced, setSettingsSynced] = useState(false);

  // Guides / Diagnostics / Logs
  const [games, setGames] = useState<MeshGameGuide[]>([]);
  const [gameQuery, setGameQuery] = useState('');
  const [checks, setChecks] = useState<MeshCheckResult[]>([]);
  const [diagnosing, setDiagnosing] = useState(false);
  const [logLines, setLogLines] = useState<string[]>([]);

  const isEmbedded = Boolean(status?.embedded);

  useEffect(() => {
    if (status?.settings && !settingsSynced) {
      setRelayDraft((status.settings.relayPeers ?? []).join('\n'));
      setNicknameDraft(status.settings.nickname ?? '');
      setSubnetDraft(status.settings.subnet ?? '10.144.144.0/24');
      setFixedIpDraft(status.settings.fixedIpv4 ?? '');
      setListenPortDraft(String(status.settings.listenPort ?? 11010));
      setSettingsSynced(true);
    }
  }, [status?.settings, settingsSynced]);

  useEffect(() => {
    if (!isEmbedded) return;
    if (subTab === 'games' && games.length === 0) {
      void api
        .getMeshGames()
        .then((res) => setGames(res.games ?? []))
        .catch(() => {});
    }
    if (subTab === 'diag') {
      void api
        .getMeshLogs()
        .then((res) => setLogLines(res.lines ?? []))
        .catch(() => {});
      if (checks.length === 0) {
        void handleRunDiagnostics();
      }
      const logTimer = window.setInterval(() => {
        void api
          .getMeshLogs()
          .then((res) => setLogLines(res.lines ?? []))
          .catch(() => {});
      }, 2500);
      return () => window.clearInterval(logTimer);
    }
  }, [api, isEmbedded, subTab]);

  // Fast poll while connected in Lobby
  useEffect(() => {
    if (!isEmbedded || !status?.running) return;
    const t = window.setInterval(() => {
      void onRefresh();
    }, 2500);
    return () => window.clearInterval(t);
  }, [isEmbedded, status?.running, onRefresh]);

  const filteredGames = useMemo(() => {
    const q = gameQuery.trim().toLowerCase();
    if (!q) return games;
    return games.filter(
      (g) =>
        g.name.toLowerCase().includes(q) ||
        g.mode.toLowerCase().includes(q) ||
        g.ports.toLowerCase().includes(q),
    );
  }, [games, gameQuery]);

  async function runAction(fn: () => Promise<unknown>, okMsg?: string) {
    setBusy(true);
    try {
      await fn();
      if (okMsg) onNotice(okMsg);
      await onRefresh();
    } catch (err) {
      onNotice(`操作失败：${err instanceof Error ? err.message : String(err)}`);
    } finally {
      setBusy(false);
    }
  }

  async function handleCreateRoom(e: React.FormEvent) {
    e.preventDefault();
    const title = roomTitle.trim() || `${status?.settings?.nickname || '我'} 的开黑房间`;
    await runAction(async () => {
      await api.createMeshRoom(title);
      setRoomTitle('');
    }, `已创建并进入联机房间「${title}」`);
  }

  async function handleJoinRoom(e: React.FormEvent) {
    e.preventDefault();
    if (!joinCode.trim()) return;
    await runAction(async () => {
      await api.joinMeshRoom(joinCode.trim());
      setJoinCode('');
    }, '已解析邀请码并正在加入虚拟局域网');
  }

  async function handleCopyInvite(roomId?: string) {
    try {
      if (!roomId && status?.inviteText) {
        onCopy('mesh-invite', status.inviteText, '已复制房间邀请，直接发给微信/QQ 好友即可');
        return;
      }
      const res = await api.getMeshInvite(roomId);
      onCopy(`mesh-invite-${roomId ?? 'cur'}`, res.inviteText, '已复制房间邀请，直接发给好友即可');
    } catch (err) {
      onNotice(`获取邀请码失败：${err instanceof Error ? err.message : String(err)}`);
    }
  }

  async function handlePingPeer(ip: string) {
    if (!ip) return;
    setPingMap((prev) => ({ ...prev, [ip]: { loading: true } }));
    try {
      const res = await api.pingMeshPeer(ip);
      setPingMap((prev) => ({ ...prev, [ip]: res }));
    } catch (err) {
      setPingMap((prev) => ({
        ...prev,
        [ip]: {
          ip,
          reachable: false,
          avgMs: null,
          jitterMs: null,
          lossPct: 100,
          summary: err instanceof Error ? err.message : String(err),
        },
      }));
    }
  }

  async function handleToggleSetting(key: keyof MeshSettingsDto, value: boolean) {
    await runAction(async () => {
      await api.updateMeshSettings({ [key]: value });
    });
  }

  async function handleSaveIdentity(e: React.FormEvent) {
    e.preventDefault();
    const portNum = Number(listenPortDraft);
    await runAction(async () => {
      await api.updateMeshSettings({
        nickname: nicknameDraft.trim(),
        subnet: subnetDraft.trim() || '10.144.144.0/24',
        fixedIpv4: fixedIpDraft.trim(),
        ...(Number.isInteger(portNum) && portNum > 0 && portNum <= 65535 ? { listenPort: portNum } : {}),
      });
    }, '节点身份与网段配置已保存（重新进房后生效）');
  }

  async function handleSaveRelays() {
    const list = relayDraft
      .split(/[\r\n,;\s]+/)
      .map((s) => s.trim())
      .filter((s) => s.includes('://'));
    await runAction(async () => {
      const res = await api.updateMeshSettings({ relayPeers: list });
      if (res.settings) {
        setRelayDraft(res.settings.relayPeers.join('\n'));
      }
    }, `已保存 ${list.length} 个中继服务器`);
  }

  async function handleRelayPreset(preset: 'official' | 'community' | 'direct') {
    await runAction(async () => {
      const res = await api.applyRelayPreset(preset);
      if (res.settings) {
        setRelayDraft(res.settings.relayPeers.join('\n'));
      }
    }, '已切换中继预设并保存');
  }

  async function handleRunDiagnostics() {
    setDiagnosing(true);
    try {
      const res = await api.runMeshDiagnostics();
      setChecks(res.checks ?? []);
    } catch (err) {
      onNotice(`网络体检失败：${err instanceof Error ? err.message : String(err)}`);
    } finally {
      setDiagnosing(false);
    }
  }

  async function handleLaunchDesktopFallback() {
    setBusy(true);
    try {
      const res = await api.launchMeshUi();
      onNotice(res.message);
      window.setTimeout(() => void onRefresh(), 1800);
    } catch (err) {
      onNotice(`拉起桌面端失败：${err instanceof Error ? err.message : String(err)}`);
    } finally {
      setBusy(false);
    }
  }

  const peers = status?.peers ?? [];
  const p2pCount = peers.filter((p) => !p.isLocal && p.isP2P).length;
  const remoteCount = peers.filter((p) => !p.isLocal).length;
  const settings = status?.settings;

  return (
    <div className="mesh-workspace">
      {/* Sub-navigation bar */}
      <div className="mesh-subbar">
        <div className="tabs">
          <button className={`tab ${subTab === 'lobby' ? 'active' : ''}`} onClick={() => setSubTab('lobby')}>
            <Gamepad2 size={14} />
            联机大厅
          </button>
          <button
            className={`tab ${subTab === 'tuning' ? 'active' : ''}`}
            onClick={() => setSubTab('tuning')}
            disabled={!isEmbedded}
          >
            <Sliders size={14} />
            加速与中继
          </button>
          <button
            className={`tab ${subTab === 'games' ? 'active' : ''}`}
            onClick={() => setSubTab('games')}
            disabled={!isEmbedded}
          >
            <BookOpen size={14} />
            热门游戏指南
          </button>
          <button
            className={`tab ${subTab === 'diag' ? 'active' : ''}`}
            onClick={() => setSubTab('diag')}
            disabled={!isEmbedded}
          >
            <Activity size={14} />
            一键体检与日志
          </button>
        </div>

        <div style={{ display: 'flex', gap: 8, alignItems: 'center' }}>
          {status?.engineVersion && <span className="pill mono">EasyTier {status.engineVersion}</span>}
          {isEmbedded && status?.isAdministrator === false && (
            <span className="pill danger">缺少管理员权限</span>
          )}
          <button className="btn" onClick={() => void onRefresh()}>
            <RefreshCw size={13} />
            刷新
          </button>
        </div>
      </div>

      {/* Standalone browser fallback notice */}
      {!isEmbedded && (
        <section className="panel mesh-hero-panel">
          <div className="mesh-hero-top">
            <div>
              <div className="mesh-hero-kicker">
                <span className="pill amber">当前为纯浏览器模式</span>
              </div>
              <h2 className="mesh-hero-title">在统一桌面端 NexDesk.exe 中可直接内置开房、提权组网与局域网广播转发</h2>
              <p className="muted" style={{ margin: '6px 0 0', lineHeight: 1.6 }}>
                虚拟网卡（WinTun）与游戏广播转发（WinDivert）需要本机桌面引擎托管。直接双击启动统一桌面软件{' '}
                <span className="mono">NexDesk.exe</span> 后，本页面将自动解锁完整的一键开房、邀请码入房与加速体检功能。
              </p>
            </div>
            <button className="btn primary" disabled={busy} onClick={() => void handleLaunchDesktopFallback()}>
              <ExternalLink size={15} />
              打开桌面端
            </button>
          </div>
        </section>
      )}

      {/* ════════════ SUB-TAB 1: LOBBY ════════════ */}
      {subTab === 'lobby' && (
        <>
          {status?.running || status?.state === 'Starting' ? (
            <>
              {/* Active Room Cockpit */}
              <section className="panel mesh-hero-panel">
                <div className="mesh-hero-top">
                  <div>
                    <div className="mesh-hero-kicker">
                      <span className="pill cyan">
                        {status.state === 'Starting' ? '正在建立虚拟局域网…' : '虚拟局域网在线'}
                      </span>
                      <span className="pill blue">
                        {remoteCount === 0 ? '等待好友加入' : `${peers.length} 人在线 · ${p2pCount}/${remoteCount} 直连`}
                      </span>
                      {status.uptimeSec ? (
                        <span className="pill mono">{formatDuration(status.uptimeSec)}</span>
                      ) : null}
                    </div>
                    <h2 className="mesh-hero-title">{status.roomTitle || status.networkName || '联机房间'}</h2>
                    <p className="muted" style={{ margin: '5px 0 0', fontSize: 12.5 }}>
                      虚拟网卡 <span className="mono">{status.deviceName || 'NexDeskMesh'}</span> · 游戏内直接搜索局域网房间，或输入下方虚拟 IP 直连
                    </p>
                  </div>
                  <div className="mesh-hero-actions">
                    <button
                      className="btn primary"
                      disabled={busy}
                      onClick={() => void handleCopyInvite()}
                    >
                      {copiedKey === 'mesh-invite' ? <Check size={14} /> : <Copy size={14} />}
                      {copiedKey === 'mesh-invite' ? '已复制房间邀请' : '一键复制邀请发好友'}
                    </button>
                    {isEmbedded && (
                      <>
                        <button
                          className="btn"
                          disabled={busy}
                          onClick={() => void runAction(() => api.tuneMeshNetwork(), '已完成虚拟网卡优先级与防火墙优化')}
                        >
                          <Wrench size={14} />
                          立即优化网络
                        </button>
                        <button
                          className="btn danger"
                          disabled={busy}
                          onClick={() => void runAction(() => api.disconnectMeshRoom(), '已断开联机房间')}
                        >
                          <Power size={14} />
                          断开房间
                        </button>
                      </>
                    )}
                  </div>
                </div>

                <div className="mesh-stat-grid">
                  <button
                    className="mesh-stat-card clickable-card"
                    onClick={() =>
                      status.virtualIpv4 &&
                      onCopy('mesh-my-ip', status.virtualIpv4, `已复制本机虚拟 IP：${status.virtualIpv4}`)
                    }
                    title="点击复制本机虚拟局域网 IP"
                  >
                    <div className="mesh-stat-label">我的虚拟局域网 IP（点击复制）</div>
                    <div className="mesh-stat-value mono" style={{ fontSize: 20, color: '#34e8c6' }}>
                      {status.virtualIpv4 || '分配中…'}
                    </div>
                  </button>
                  <div className="mesh-stat-card">
                    <div className="mesh-stat-label">本机 NAT 类型</div>
                    <div className="mesh-stat-value">{status.natType || '检测中…'}</div>
                  </div>
                  <div className="mesh-stat-card">
                    <div className="mesh-stat-label">网卡与防火墙状态</div>
                    <div className="mesh-stat-value" style={{ fontSize: 12.5 }}>
                      {status.tuningStatus || '等待虚拟网卡就绪后自动优化…'}
                    </div>
                  </div>
                </div>

                {status.routeHint && (
                  <div className="banner-info" style={{ marginTop: 12 }}>
                    {status.routeHint}
                  </div>
                )}
              </section>

              {/* Live Peer Latency Table */}
              <section className="panel">
                <div className="panel-head">
                  <div className="panel-title">
                    <Network size={16} color="#34e8c6" />
                    房间成员实时路由与延迟
                  </div>
                  <span className="muted mono">点击 IP 直接复制 · 支持 ICMP 实测抖动与丢包</span>
                </div>
                <table className="audit-table">
                  <thead>
                    <tr>
                      <th>玩家 / 设备</th>
                      <th>虚拟 IP</th>
                      <th>路由方式</th>
                      <th>延迟</th>
                      <th>丢包</th>
                      <th>协议 / 流量</th>
                      <th>操作</th>
                    </tr>
                  </thead>
                  <tbody className="mono">
                    {peers.map((peer) => {
                      const latTone =
                        peer.latencyMs == null
                          ? ''
                          : peer.latencyMs < 40
                            ? 'cyan'
                            : peer.latencyMs < 90
                              ? 'amber'
                              : 'danger';
                      const pingState = peer.ipv4 ? pingMap[peer.ipv4] : undefined;
                      return (
                        <React.Fragment key={peer.id || `${peer.hostname}-${peer.ipv4}`}>
                          <tr>
                            <td>
                              <strong>{peer.hostname}</strong>{' '}
                              {peer.isLocal && <span className="pill blue">本机</span>}
                              {peer.natType && (
                                <div className="muted" style={{ fontSize: 11, marginTop: 2 }}>
                                  {peer.natType}
                                </div>
                              )}
                            </td>
                            <td>
                              {peer.ipv4 ? (
                                <button
                                  className="pill clickable mono"
                                  onClick={() => onCopy(`peer-ip-${peer.ipv4}`, peer.ipv4, `已复制 ${peer.ipv4}`)}
                                >
                                  {peer.ipv4}
                                  {copiedKey === `peer-ip-${peer.ipv4}` ? <Check size={11} /> : <Copy size={11} />}
                                </button>
                              ) : (
                                <span className="muted">分配中…</span>
                              )}
                            </td>
                            <td>
                              <span className={`pill ${peer.isLocal ? 'blue' : peer.isP2P ? 'cyan' : 'amber'}`}>
                                {peer.isLocal ? '本机' : peer.isP2P ? 'P2P 直连' : peer.cost || '中继'}
                              </span>
                            </td>
                            <td>
                              <span className={`pill ${latTone}`}>
                                {peer.latencyMs == null
                                  ? peer.isLocal
                                    ? '—'
                                    : '-'
                                  : `${peer.latencyMs < 10 ? peer.latencyMs.toFixed(1) : Math.round(peer.latencyMs)} ms`}
                              </span>
                            </td>
                            <td>{peer.lossRate}</td>
                            <td className="muted">
                              {peer.tunnel.toUpperCase()}
                              {peer.rxBytes !== '-' && ` · ↓${peer.rxBytes} ↑${peer.txBytes}`}
                            </td>
                            <td>
                              {!peer.isLocal && peer.ipv4 && isEmbedded && (
                                <button
                                  className="btn"
                                  style={{ padding: '5px 10px', fontSize: 11.5 }}
                                  onClick={() => void handlePingPeer(peer.ipv4)}
                                >
                                  Ping 实测
                                </button>
                              )}
                            </td>
                          </tr>
                          {pingState && (
                            <tr>
                              <td colSpan={7} style={{ paddingTop: 0, borderBottom: '1px solid var(--border-subtle)' }}>
                                <div className="pill cyan mono" style={{ marginTop: 4 }}>
                                  {'loading' in pingState ? '正在 Ping 测速…' : pingState.summary}
                                </div>
                              </td>
                            </tr>
                          )}
                        </React.Fragment>
                      );
                    })}
                    {peers.length === 0 && (
                      <tr>
                        <td colSpan={7} className="muted" style={{ textAlign: 'center', padding: 20 }}>
                          正在初始化虚拟网卡并握手节点…
                        </td>
                      </tr>
                    )}
                  </tbody>
                </table>
              </section>
            </>
          ) : (
            /* Idle Lobby: Create + Join + Saved Rooms */
            <div className="mesh-lobby-grid">
              <div style={{ display: 'flex', flexDirection: 'column', gap: 16 }}>
                <section className="panel mesh-hero-panel">
                  <div className="panel-head" style={{ marginBottom: 8 }}>
                    <div className="panel-title">
                      <Plus size={16} color="#34e8c6" />
                      一键创建联机房间
                    </div>
                    <span className="pill cyan">EasyTier P2P + 广播转发</span>
                  </div>
                  <p className="muted" style={{ margin: '0 0 12px', fontSize: 12.5 }}>
                    自动生成加密虚拟局域网与 <span className="mono">NXM1-</span> 邀请码，好友粘贴即可加入开黑。
                  </p>
                  <form className="inline-form" onSubmit={handleCreateRoom}>
                    <input
                      className="input"
                      placeholder="输入房间名，例如：周五晚 Minecraft / 泰拉瑞亚开黑"
                      value={roomTitle}
                      onChange={(e) => setRoomTitle(e.target.value)}
                      disabled={!isEmbedded}
                    />
                    <button className="btn primary" type="submit" disabled={busy || !isEmbedded}>
                      <Play size={14} />
                      创建并开房
                    </button>
                  </form>
                </section>

                <section className="panel">
                  <div className="panel-head" style={{ marginBottom: 8 }}>
                    <div className="panel-title">
                      <Gamepad2 size={16} color="#4ea1ff" />
                      粘贴邀请码加入好友房间
                    </div>
                  </div>
                  <p className="muted" style={{ margin: '0 0 10px', fontSize: 12.5 }}>
                    直接粘贴整段微信/QQ 邀请文字（自动识别 <span className="mono">NXM1-</span>），也兼容{' '}
                    <span className="mono">网络名/密码</span>。
                  </p>
                  <form onSubmit={handleJoinRoom} style={{ display: 'flex', flexDirection: 'column', gap: 10 }}>
                    <textarea
                      className="input mono"
                      rows={3}
                      placeholder="粘贴好友发来的 NXM1- 邀请码..."
                      value={joinCode}
                      onChange={(e) => setJoinCode(e.target.value)}
                      disabled={!isEmbedded}
                    />
                    <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
                      <span className="muted" style={{ fontSize: 11.5 }}>
                        与标准 EasyTier 客户端完全互通
                      </span>
                      <button
                        className="btn primary"
                        type="submit"
                        disabled={busy || !isEmbedded || !joinCode.trim()}
                      >
                        加入并连接
                      </button>
                    </div>
                  </form>
                </section>
              </div>

              {/* Saved Rooms List */}
              <section className="panel">
                <div className="panel-head">
                  <div className="panel-title">
                    <Network size={16} color="#f5b947" />
                    最近联机房间
                  </div>
                  <span className="muted mono">{status?.rooms?.length ?? 0} 个</span>
                </div>
                <div className="device-list">
                  {(!status?.rooms || status.rooms.length === 0) && (
                    <div className="muted" style={{ padding: '24px 8px', textAlign: 'center' }}>
                      还没有保存过联机房间。创建或加入一次后会自动记住，下次一键重连。
                    </div>
                  )}
                  {(status?.rooms ?? []).map((room) => (
                    <div key={room.id} className="device-card">
                      <div className="device-card-top">
                        <div>
                          <div className="device-name">{room.title}</div>
                          <div className="device-meta mono">
                            {room.isOwner ? '我创建的' : '已加入'} · {room.networkName}
                          </div>
                        </div>
                        <div style={{ display: 'flex', gap: 6 }}>
                          <button
                            className="btn primary"
                            style={{ padding: '6px 12px', fontSize: 12 }}
                            disabled={busy || !isEmbedded}
                            onClick={() =>
                              void runAction(() => api.connectMeshRoom(room.id), `正在进入「${room.title}」`)
                            }
                          >
                            进入
                          </button>
                          <button
                            className="btn"
                            style={{ padding: '6px 9px' }}
                            title="复制房间邀请"
                            disabled={!isEmbedded}
                            onClick={() => void handleCopyInvite(room.id)}
                          >
                            <Copy size={13} />
                          </button>
                          <button
                            className="btn danger"
                            style={{ padding: '6px 9px' }}
                            title="删除记录"
                            disabled={busy || !isEmbedded}
                            onClick={() =>
                              void runAction(() => api.deleteMeshRoom(room.id), `已移除房间「${room.title}」`)
                            }
                          >
                            <Trash2 size={13} />
                          </button>
                        </div>
                      </div>
                    </div>
                  ))}
                </div>
              </section>
            </div>
          )}
        </>
      )}

      {/* ════════════ SUB-TAB 2: TUNING & RELAYS ════════════ */}
      {subTab === 'tuning' && settings && (
        <div className="mesh-lobby-grid">
          <section className="panel">
            <div className="panel-head">
              <div className="panel-title">
                <Sliders size={16} color="#34e8c6" />
                游戏联机专项加速
              </div>
              <span className="muted">即时保存，引擎参数重新进房后生效</span>
            </div>
            <div className="toggle-list">
              {(
                [
                  ['broadcastRelay', '局域网广播转发 (WinDivert)', '透传 255.255.255.255 广播，让 MC/饥荒/魔兽/帝国时代自动搜到房间'],
                  ['latencyFirst', '延迟优先路由 (Latency First)', '自动选择往返耗时最低路径而非最少跳数'],
                  ['kcpProxy', 'KCP 抗丢包代理', '跨运营商/晚高峰丢包时显著降低 TCP 游戏卡顿掉线'],
                  ['multiThread', '多线程转发引擎', '多核并行处理高吞吐联机与串流流量'],
                  ['tuneInterfaceMetric', '自动拉高虚拟网卡优先级 (跃点 = 1)', '防止游戏广播错误地从物理网卡或其他 VPN 发出'],
                  ['firewallAllow', '自动放行虚拟局域网防火墙', '仅放行 NexDeskMesh 虚拟网卡与 EasyTier 直连端口'],
                  ['shareDirectAddresses', '邀请码附带公网 IPv6 直连地址', '双方均有公网 IPv6 时直接点对点握手，绕过中继'],
                  ['magicDns', 'MagicDNS (<昵称>.et.net)', '可选：通过主机名访问虚拟局域网内队友'],
                  ['autoReconnect', '引擎异常退出自动重连', '掉线后自动退避重试'],
                  ['minimizeToTray', '关闭窗口最小化到系统托盘', '后台保持远控与虚拟局域网在线'],
                ] as Array<[keyof MeshSettingsDto, string, string]>
              ).map(([key, title, desc]) => (
                <label key={key} className="toggle-row">
                  <div>
                    <div className="toggle-title">{title}</div>
                    <div className="muted" style={{ fontSize: 11.5 }}>{desc}</div>
                  </div>
                  <input
                    type="checkbox"
                    checked={Boolean(settings[key])}
                    onChange={(e) => void handleToggleSetting(key, e.target.checked)}
                  />
                </label>
              ))}
            </div>
          </section>

          <div style={{ display: 'flex', flexDirection: 'column', gap: 16 }}>
            <section className="panel">
              <div className="panel-head">
                <div className="panel-title">节点身份与网段</div>
              </div>
              <form onSubmit={handleSaveIdentity} style={{ display: 'flex', flexDirection: 'column', gap: 10 }}>
                <div className="two-col">
                  <div>
                    <div className="field-label">房间昵称</div>
                    <input className="input" value={nicknameDraft} onChange={(e) => setNicknameDraft(e.target.value)} />
                  </div>
                  <div>
                    <div className="field-label">监听端口</div>
                    <input
                      className="input mono"
                      value={listenPortDraft}
                      onChange={(e) => setListenPortDraft(e.target.value)}
                    />
                  </div>
                </div>
                <div className="two-col">
                  <div>
                    <div className="field-label">虚拟网段 (DHCP)</div>
                    <input
                      className="input mono"
                      value={subnetDraft}
                      onChange={(e) => setSubnetDraft(e.target.value)}
                    />
                  </div>
                  <div>
                    <div className="field-label">固定虚拟 IP（留空自动）</div>
                    <input
                      className="input mono"
                      placeholder="如 10.144.144.1"
                      value={fixedIpDraft}
                      onChange={(e) => setFixedIpDraft(e.target.value)}
                    />
                  </div>
                </div>
                <div style={{ display: 'flex', justifyContent: 'space-between', marginTop: 4 }}>
                  <button
                    className="btn"
                    type="button"
                    onClick={() => void runAction(() => api.removeMeshFirewall(), '已清理 NexDesk 联机防火墙规则')}
                  >
                    <Shield size={13} />
                    清理防火墙规则
                  </button>
                  <button className="btn primary" type="submit" disabled={busy}>
                    保存节点配置
                  </button>
                </div>
              </form>
            </section>

            <section className="panel">
              <div className="panel-head" style={{ marginBottom: 8 }}>
                <div className="panel-title">中继 / 发现服务器</div>
              </div>
              <div className="badge-row" style={{ marginBottom: 10 }}>
                <button className="pill clickable" onClick={() => void handleRelayPreset('official')}>
                  官方默认
                </button>
                <button className="pill clickable" onClick={() => void handleRelayPreset('community')}>
                  社区公共备用
                </button>
                <button className="pill clickable" onClick={() => void handleRelayPreset('direct')}>
                  纯直连（清空）
                </button>
              </div>
              <textarea
                className="input mono"
                rows={4}
                placeholder="tcp://public.easytier.cn:11010"
                value={relayDraft}
                onChange={(e) => setRelayDraft(e.target.value)}
              />
              <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', marginTop: 10 }}>
                <span className="muted" style={{ fontSize: 11.5 }}>
                  有自建服务器可填专属中继，延迟更稳
                </span>
                <button className="btn primary" disabled={busy} onClick={() => void handleSaveRelays()}>
                  保存中继
                </button>
              </div>
            </section>
          </div>
        </div>
      )}

      {/* ════════════ SUB-TAB 3: GAME GUIDES ════════════ */}
      {subTab === 'games' && (
        <section className="panel">
          <div className="panel-head">
            <div className="panel-title">
              <BookOpen size={16} color="#34e8c6" />
              热门局域网游戏开黑速查
            </div>
            <input
              className="input"
              style={{ maxWidth: 260 }}
              placeholder="搜索游戏或端口，如 Minecraft / 7777"
              value={gameQuery}
              onChange={(e) => setGameQuery(e.target.value)}
            />
          </div>
          <div className="guide-list">
            {filteredGames.map((g) => (
              <div key={g.name} className="guide-card">
                <div className="device-card-top" style={{ marginBottom: 10 }}>
                  <strong style={{ fontSize: 14.5 }}>{g.name}</strong>
                  <div style={{ display: 'flex', gap: 6 }}>
                    <span className="pill cyan">{g.mode}</span>
                    <span className="pill mono">{g.ports}</span>
                  </div>
                </div>
                <div className="two-col">
                  <div className="mesh-stat-card">
                    <div className="mesh-stat-label" style={{ color: '#4ea1ff' }}>房主开房</div>
                    <div style={{ fontSize: 12.5, lineHeight: 1.55 }}>{g.host}</div>
                  </div>
                  <div className="mesh-stat-card">
                    <div className="mesh-stat-label" style={{ color: '#34e8c6' }}>队友加入</div>
                    <div style={{ fontSize: 12.5, lineHeight: 1.55 }}>{g.join}</div>
                  </div>
                </div>
              </div>
            ))}
          </div>
        </section>
      )}

      {/* ════════════ SUB-TAB 4: DIAGNOSTICS & LOGS ════════════ */}
      {subTab === 'diag' && (
        <div style={{ display: 'flex', flexDirection: 'column', gap: 16 }}>
          <section className="panel">
            <div className="panel-head">
              <div className="panel-title">
                <Activity size={16} color="#34e8c6" />
                游戏联机网络一键体检
              </div>
              <div style={{ display: 'flex', gap: 8 }}>
                <button className="btn primary" disabled={diagnosing} onClick={() => void handleRunDiagnostics()}>
                  <RefreshCw size={13} className={diagnosing ? 'spin' : ''} />
                  {diagnosing ? '体检中…' : '重新体检'}
                </button>
                <button
                  className="btn"
                  disabled={busy || status?.isDownloading}
                  onClick={() => void runAction(() => api.downloadMeshEngine(), '已开始下载/修复 EasyTier 引擎')}
                >
                  <Download size={13} />
                  下载/修复引擎
                </button>
              </div>
            </div>
            {status?.downloadProgress && <div className="banner-info" style={{ marginBottom: 10 }}>{status.downloadProgress}</div>}
            <div className="device-list">
              {checks.map((c, idx) => {
                const lv = c.level.toLowerCase();
                const tone = lv === 'ok' ? 'cyan' : lv === 'warn' ? 'amber' : lv === 'fail' ? 'danger' : 'blue';
                return (
                  <div key={`${c.title}-${idx}`} className="check-row">
                    <span className={`pill ${tone}`} style={{ minWidth: 64, justifyContent: 'center' }}>
                      {lv.toUpperCase()}
                    </span>
                    <strong style={{ minWidth: 130 }}>{c.title}</strong>
                    <span className="muted" style={{ flex: 1 }}>{c.detail}</span>
                  </div>
                );
              })}
              {checks.length === 0 && !diagnosing && (
                <div className="muted" style={{ padding: 12 }}>点击右上角「重新体检」检查网卡、防火墙、代理冲突与中继节点。</div>
              )}
            </div>
          </section>

          <section className="panel">
            <div className="panel-head">
              <div className="panel-title">EasyTier 实时引擎日志</div>
              <button
                className="btn"
                onClick={() =>
                  void api.clearMeshLogs().then(() => setLogLines([])).catch(() => {})
                }
              >
                清空日志
              </button>
            </div>
            <pre className="terminal-output mono" style={{ height: 240 }}>
              {logLines.length > 0 ? logLines.join('\n') : '暂无引擎日志。创建或加入联机房间后将实时输出。'}
            </pre>
          </section>
        </div>
      )}
    </div>
  );
}
