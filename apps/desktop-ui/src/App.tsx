import React, { useCallback, useEffect, useMemo, useState } from 'react';
import {
  Activity,
  Bot,
  Check,
  Copy,
  Cpu,
  FolderOpen,
  Gamepad2,
  Globe,
  KeyRound,
  MonitorPlay,
  Package,
  Pin,
  Power,
  Radio,
  RefreshCw,
  Settings,
  ShieldAlert,
  ShieldCheck,
  Smartphone,
  Terminal,
  Trash2,
  UserCheck,
  Wifi,
  Wrench,
  Zap,
} from 'lucide-react';
import type { AuditEvent, DeviceInfo, FsEntry, StreamStatusReport } from '@nexdesk/protocol';
import {
  DEFAULT_GATEWAY_URL,
  GatewayApi,
  type AccountServerStatus,
  type ActiveSessionView,
  type GatewayStatus,
  type LocalAgentStatus,
  type MeshLocalStatus,
  type MobileConnectInfo,
  type RemoteDiagnosticsResponse,
  type SavedHostView,
} from './api';
import { useDeviceOrganizer } from './components/DeviceOrganizer';
import { RemoteSystemAudio } from './components/RemoteSystemAudio';
import { AccountReminder, AccountSecurity } from './components/AccountSecurity';
import { ClipboardSync } from './components/ClipboardSync';
import { upload, download } from './transfers';
import { MeshWorkspace } from './components/MeshWorkspace';
import { RemoteDesktopCanvas } from './components/RemoteDesktopCanvas';
import { RemoteDiagnosticsPanel } from './components/RemoteDiagnosticsPanel';

type NavView = 'remote' | 'mesh' | 'ai-mcp' | 'mobile-deploy' | 'telemetry';
type SessionTab = 'desktop' | 'stream' | 'terminal' | 'files';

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
    desc: '2560×1440 · 60fps · YUV 4:4:4 · 优先虚拟屏',
    width: 2560,
    height: 1440,
    fps: 60,
    bitrateKbps: 35000,
    chroma444: true,
    hdr: false,
    useVirtualDisplay: true,
    privacyScreen: false,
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

function formatTransportBadge(session: ActiveSessionView): { label: string; tone: 'cyan' | 'blue' | 'amber' } {
  const rtt = typeof session.directRttMs === 'number' ? ` · ${session.directRttMs}ms` : '';
  switch (session.transport) {
    case 'direct-tcp':
      return { label: `TCP 直连${rtt}`, tone: 'cyan' };
    case 'direct-ipv6':
      return { label: `IPv6 直连${rtt}`, tone: 'cyan' };
    case 'direct-lan':
      return { label: `局域网直连${rtt}`, tone: 'cyan' };
    case 'direct-rtc':
      return { label: 'WebRTC 直连' + rtt, tone: 'cyan' };
    case 'direct-mesh':
      return { label: `组网直连${rtt}`, tone: 'blue' };
    default:
      return { label: '信令中继', tone: 'amber' };
  }
}

function previewQuickCode(raw: string): { code: string; pin: string } | null {
  const text = raw.trim();
  if (!text) return null;
  const dashed = text.match(/\b(\d{3}[-\s]?\d{3}[-\s]?\d{3})\b/);
  const stripped = dashed ? text.replace(dashed[0], ' ') : text;
  const pinMatch = stripped.match(/\b(\d{6})\b/);
  if (dashed && pinMatch) {
    const digits = dashed[1].replace(/\D/g, '');
    if (digits.length === 9) {
      return {
        code: `${digits.slice(0, 3)}-${digits.slice(3, 6)}-${digits.slice(6, 9)}`,
        pin: pinMatch[1],
      };
    }
  }
  const allDigits = text.replace(/\D/g, '');
  if (allDigits.length === 15) {
    return {
      code: `${allDigits.slice(0, 3)}-${allDigits.slice(3, 6)}-${allDigits.slice(6, 9)}`,
      pin: allDigits.slice(9, 15),
    };
  }
  return null;
}

export function App() {
  const [professional, setProfessional] = useState(() => localStorage.getItem('nexdesk.view') === 'pro');
  const [view, setView] = useState<NavView>('remote');
  const [gatewayStatus, setGatewayStatus] = useState<GatewayStatus | null>(null);
  const [gatewayError, setGatewayError] = useState<string | null>(null);
  const [devices, setDevices] = useState<DeviceInfo[]>([]);
  const [savedHosts, setSavedHosts] = useState<SavedHostView[]>([]);
  const [auditEvents, setAuditEvents] = useState<AuditEvent[]>([]);
  const [localAgent, setLocalAgent] = useState<LocalAgentStatus | null>(null);
  const [meshStatus, setMeshStatus] = useState<MeshLocalStatus | null>(null);
  const [mcpConfigJson, setMcpConfigJson] = useState<string>('');
  const [mobileInfo, setMobileInfo] = useState<MobileConnectInfo | null>(null);
  const [copiedKey, setCopiedKey] = useState<string | null>(null);

  // Signaling server config editor
  const [showServerConfig, setShowServerConfig] = useState(false);
  const [serverUrlDraft, setServerUrlDraft] = useState('');
  const [ownerTokenDraft, setOwnerTokenDraft] = useState('');

  // Tailscale-style account login & auto-binding
  const [showAccountPanel, setShowAccountPanel] = useState(false);
  const [accountServerStatus, setAccountServerStatus] = useState<AccountServerStatus | null>(null);
  const [accountMode, setAccountMode] = useState<'login' | 'register'>('login');
  const [accountUsername, setAccountUsername] = useState('');
  const [accountPassword, setAccountPassword] = useState('');
  const [accountDisplayName, setAccountDisplayName] = useState('');
  const [accountBusy, setAccountBusy] = useState(false);

  // Remote diagnostics & guided recovery
  const [showDiagnostics, setShowDiagnostics] = useState(false);
  const [remoteDiag, setRemoteDiag] = useState<RemoteDiagnosticsResponse | null>(null);
  const [diagLoading, setDiagLoading] = useState(false);

  // UU-style single-box quick connect + optional custom host PIN
  const [quickInput, setQuickInput] = useState('');
  const [splitMode, setSplitMode] = useState(false);
  const [assistCodeInput, setAssistCodeInput] = useState('');
  const [assistPinInput, setAssistPinInput] = useState('');
  const [renewingCode, setRenewingCode] = useState(false);
  const [customPinOpen, setCustomPinOpen] = useState(false);
  const [customPinDraft, setCustomPinDraft] = useState('');
  const [connecting, setConnecting] = useState(false);
  const [notice, setNotice] = useState<string | null>(null);

  // Active remote session workspace
  const [selectedSessionId, setSelectedSessionId] = useState<string | null>(null);
  const activeSessions = gatewayStatus?.connectedToSignaling ? gatewayStatus.activeSessions : [];
  const activeSession: ActiveSessionView | undefined = useMemo(
    () => activeSessions.find((s) => s.sessionId === selectedSessionId),
    [activeSessions, selectedSessionId],
  );

  const quickParsed = useMemo(() => previewQuickCode(quickInput), [quickInput]);

  // Reconnect only a deliberately selected account/trust session, never a one-time invitation.
  const targetRef = React.useRef<{session: ActiveSessionView; server: string; account?: string; controller?: string; gateway?: string} | null>(null);
  const [resume, setResume] = useState<(NonNullable<typeof targetRef.current> & {until: number; gatewayLost: boolean}) | null>(null);
  const resumeRef = React.useRef(resume);
  const reconnecting = React.useRef(false);
  const intent = React.useRef(0);
  const cancelResume = useCallback(() => {
    intent.current++;
    resumeRef.current = null;
    setResume(null);
  }, []);
  const selectSession = useCallback((id: string) => {
    cancelResume();
    setSelectedSessionId(id);
  }, [cancelResume]);
  useEffect(() => {
    targetRef.current = activeSession && gatewayStatus && (activeSession.trusted || activeSession.mode === 'owned')
      ? {session: activeSession, server: gatewayStatus.serverUrl, account: gatewayStatus.account?.userId,
          controller: gatewayStatus.controllerId, gateway: gatewayStatus.gatewayId}
      : null;
  }, [activeSession, gatewayStatus]);
  const queueResume = useCallback((id?: string, gatewayLost = false) => {
    const target = targetRef.current;
    if (!target || !target.session.grantedScopes.length || (id && target.session.sessionId !== id) || resumeRef.current) return;
    if (gatewayLost && (!target.gateway || !target.controller)) return;
    const job = {...target, gatewayLost, until: Date.now() + 180000};
    resumeRef.current = job;
    setResume(job);
  }, []);

  const refreshVersion = React.useRef(0);
  const lastDiagnosis = React.useRef(0);
  const [checkedAt, setCheckedAt] = useState(0);
  const bound = gatewayStatus?.connectedToSignaling && gatewayStatus.account && localAgent?.online &&
    localAgent.mode === 'owned' && localAgent.serverUrl === gatewayStatus.serverUrl &&
    devices.some(device => device.deviceId === localAgent.deviceId && device.online);
  const assistState = localAgent?.assistState;
  const codeReady = Boolean(!renewingCode && localAgent?.online && gatewayStatus?.connectedToSignaling &&
    (!assistState || assistState === 'ready') && !localAgent.activeController &&
    localAgent.serverUrl === gatewayStatus.serverUrl && localAgent.assistCode && localAgent.pin &&
    (!localAgent.expiresAt || localAgent.expiresAt > checkedAt));
  const assistPaused = localAgent?.online && (assistState === 'busy' || assistState === 'disabled' || !!localAgent.activeController);
  const assistMessage = renewingCode ? '正在等待连接服务确认新识别码。' : assistState === 'disabled' ? '此设备已关闭临时协助，仍可通过账号连接。'
    : assistState === 'locked' ? '验证码连续输错，原识别码已失效。核实请求人后，请手动刷新。'
    : assistState === 'busy' || localAgent?.activeController ? '当前有控制会话，暂不提供临时识别码。'
    : assistState === 'waiting' ? '正在等待连接服务签发有效识别码。' : null;
  const runRemoteDiag = useCallback(async () => {
    lastDiagnosis.current = Date.now();
    setDiagLoading(true);
    try {
      const res = await gatewayApi.runRemoteDiagnostics();
      if (!Array.isArray(res?.checks) || !Array.isArray(res?.trustPaths)) throw Error('诊断响应无效');
      setRemoteDiag(res);
    } catch {
      setRemoteDiag(null);
      setNotice('诊断服务暂时不可用，请通过桌面客户端检查本机服务。');
    } finally {
      setDiagLoading(false);
    }
  }, []);

  useEffect(() => {
    if (checkedAt && !renewingCode && !codeReady && !assistPaused && assistState !== 'locked' && !diagLoading && Date.now() - lastDiagnosis.current >= 30000) {
      void runRemoteDiag();
    }
  }, [checkedAt, renewingCode, codeReady, assistPaused, assistState, diagLoading, runRemoteDiag]);

  const showNotice = useCallback((msg: string) => {
    setNotice(msg);
  }, []);

  const refreshAll = useCallback(async () => {
    const version = ++refreshVersion.current;
    try {
      const [status, devRes, savedRes, audRes, meshRes, agentRes] = await Promise.all([
        gatewayApi.getStatus(),
        gatewayApi.listDevices().catch(() => ({ devices: [] })),
        gatewayApi.listSavedHosts().catch(() => ({ hosts: [] })),
        gatewayApi.getAudit().catch(() => ({ events: [] })),
        gatewayApi.getMeshStatus().catch(() => null),
        gatewayApi.getLocalAgentStatus().catch(() => null),
      ]);
      if (version !== refreshVersion.current) return;
      // A recovered gateway can bind the same port before the next poll, without an HTTP error.
      const prior = targetRef.current;
      if (prior?.gateway && status.gatewayId && prior.gateway !== status.gatewayId) {
        queueResume(prior.session.sessionId, true);
      } else if (!status.connectedToSignaling && prior) {
        queueResume(prior.session.sessionId);
      }
      setCheckedAt(Date.now());
      setGatewayStatus(status);
      setServerUrlDraft((prev) => prev || status.serverUrl || '');
      setDevices(status.connectedToSignaling ? devRes.devices : []);
      setSavedHosts(status.connectedToSignaling ? savedRes.hosts : savedRes.hosts.map(h => ({...h, online: false})));
      setAuditEvents(audRes.events);
      setMeshStatus(meshRes);
      setLocalAgent(agentRes);
      setGatewayError(null);
      setSelectedSessionId((prev) => {
        if (status.connectedToSignaling && prev && status.activeSessions.some((s) => s.sessionId === prev)) return prev;
        return null;
      });
    } catch (err) {
      if (version !== refreshVersion.current) return;
      queueResume(undefined, true);
      setCheckedAt(Date.now());
      setGatewayStatus(null);
      setLocalAgent(null);
      setDevices([]);
      setSavedHosts([]);
      setMeshStatus(null);
      setSelectedSessionId(null);
      setGatewayError(err instanceof Error ? err.message : String(err));
    }
  }, [queueResume]);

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

    const resumeCheck = () => { if (!document.hidden) void refreshAll(); };
    const timer = window.setInterval(() => { void refreshAll(); }, 5000);
    window.addEventListener('online', resumeCheck);
    window.addEventListener('pageshow', resumeCheck);
    document.addEventListener('visibilitychange', resumeCheck);

    let es: EventSource | null = null;
    try {
      es = new EventSource(`${DEFAULT_GATEWAY_URL}/api/events`);
      es.onopen = () => { void refreshAll(); };
      es.onmessage = (ev) => {
        try {
          const payload = JSON.parse(ev.data) as {
            type?: string;
            sessionId?: string;
            reason?: string;
            event?: AuditEvent;
            trustGrant?: { deviceName?: string };
          };
          if (payload.type === 'audit' && payload.event) {
            setAuditEvents((prev) => [payload.event!, ...prev].slice(0, 200));
          } else if (payload.type === 'trust.granted') {
            setNotice(
              `对方已将本次连接固定为长期信任（${payload.trustGrant?.deviceName ?? '远端主机'}），后续可免发码一键直连！`,
            );
            void refreshAll();
          } else if (
            payload.type === 'gateway.disconnected' ||
            payload.type === 'session.closed' ||
            payload.type === 'transport' ||
            payload.type === 'transport.changed'
          ) {
            if (payload.type === 'session.closed') {
              if (payload.reason === 'agent_disconnected' || payload.reason === '信令连接已断开，会话终止') {
                queueResume(payload.sessionId);
              }
              setSelectedSessionId(prev => prev === payload.sessionId ? null : prev);
            } else if (payload.type === 'gateway.disconnected') {
              queueResume();
              setSelectedSessionId(null);
              setGatewayStatus(null);
              setLocalAgent(null);
            }
            void refreshAll();
          }
        } catch {
          // ignore malformed SSE
        }
      };
    } catch {
      // ignore SSE failure when gateway offline
    }

    return () => {
      window.clearInterval(timer);
      window.removeEventListener('online', resumeCheck);
      window.removeEventListener('pageshow', resumeCheck);
      document.removeEventListener('visibilitychange', resumeCheck);
      es?.close();
    };
  }, [refreshAll, queueResume]);

  useEffect(() => {
    if (!codeReady || !localAgent?.expiresAt) return;
    const expiry = localAgent.expiresAt;
    const timer = window.setTimeout(() => {
      setCheckedAt(Date.now());
      void refreshAll();
    }, Math.min(2147483647, Math.max(0, expiry - Date.now() + 20)));
    return () => window.clearTimeout(timer);
  }, [codeReady, localAgent?.expiresAt, refreshAll]);

  useEffect(() => {
    if (!resume || reconnecting.current || connecting || selectedSessionId) return;
    if (checkedAt >= resume.until || (gatewayStatus?.connectedToSignaling &&
        (gatewayStatus.serverUrl !== resume.server || gatewayStatus.account?.userId !== resume.account ||
         gatewayStatus.controllerId !== resume.controller))) {
      cancelResume();
      setNotice('自动重连已停止，请确认设备后重新连接。');
      return;
    }
    if (!gatewayStatus?.connectedToSignaling) return;
    const {session} = resume;
    const existing = gatewayStatus.activeSessions.find(s => s.sessionId === session.sessionId);
    if (existing) {
      if (resume.gatewayLost && existing.device.deviceId === session.device.deviceId) selectSession(existing.sessionId);
      return;
    }
    if (resume.gatewayLost && (!gatewayStatus.gatewayId || gatewayStatus.gatewayId === resume.gateway)) {
      // A temporary HTTP outage must not override an intentional disconnect or revocation.
      cancelResume();
      return;
    }
    const id = session.device.deviceId;
    const listed = session.trusted ? savedHosts : devices;
    if (!listed.some(device => device.deviceId === id && device.online)) return;
    reconnecting.current = true;
    const connection = session.trusted ? gatewayApi.connectTrusted(id, session.grantedScopes)
      : gatewayApi.connectOwned(id, session.grantedScopes);
    void connection.then(async next => {
      if (resumeRef.current !== resume || Date.now() >= resume.until || next.device.deviceId !== id ||
          next.grantedScopes.some(scope => !session.grantedScopes.includes(scope))) {
        if (!next.reused) await gatewayApi.disconnect(next.sessionId);
        return;
      }
      selectSession(next.sessionId);
      setNotice('已重新连接 ' + next.device.name + '，此前的命令和输入不会重放。');
      await refreshAll();
    }).catch(() => {
      if (resumeRef.current === resume) setNotice('暂时无法连接 ' + session.device.name + '，正在等待设备恢复。');
    }).finally(() => { reconnecting.current = false; });
  }, [resume, connecting, selectedSessionId, checkedAt, gatewayStatus, devices, savedHosts, cancelResume, selectSession, refreshAll]);

  function copyText(key: string, text: string, toastMsg?: string) {
    void navigator.clipboard.writeText(text).then(() => {
      setCopiedKey(key);
      if (toastMsg) setNotice(toastMsg);
      window.setTimeout(() => setCopiedKey((cur) => (cur === key ? null : cur)), 1600);
    }).catch(() => setNotice('无法访问剪贴板，请检查权限。'));
  }

  async function handleSaveServerConfig(e: React.FormEvent) {
    e.preventDefault();
    if (!serverUrlDraft.trim()) return;
    try {
      cancelResume();
      targetRef.current = null;
      const result = await gatewayApi.updateConfig(serverUrlDraft.trim(), ownerTokenDraft.trim());
      setShowServerConfig(false);
      setOwnerTokenDraft('');
      setNotice(result.connectionError || result.agentError || !result.connectedToSignaling
        ? '设置已保存，连接尚未就绪，请打开诊断。' : '连接服务已切换');
      await refreshAll();
    } catch (err) {
      setNotice(`切换信令中心失败：${err instanceof Error ? err.message : String(err)}`);
    }
  }

  async function openAccountPanel() {
    const next = !showAccountPanel;
    setShowAccountPanel(next);
    if (next) {
      try {
        const status = await gatewayApi.getAccountStatus();
        setAccountServerStatus(status);
        if (!status.hasAccounts && status.registrationOpen) {
          setAccountMode('register');
        }
      } catch {
        // ignore if offline
      }
    }
  }

  async function handleAccountSubmit(e: React.FormEvent) {
    e.preventDefault();
    if (!accountUsername.trim() || !accountPassword) return;
    setAccountBusy(true);
    try {
      const res =
        accountMode === 'register'
          ? await gatewayApi.registerAccount(
              accountUsername.trim(),
              accountPassword,
              accountDisplayName.trim() || undefined,
            )
          : await gatewayApi.loginAccount(accountUsername.trim(), accountPassword);
      setAccountPassword('');
      setShowAccountPanel(false);
      setNotice('已登录账号 ' + res.account.displayName +
        (res.agentError || res.connectionError ? '，本机连接未就绪，请打开诊断。' : '，正在核对设备绑定。'));
      await refreshAll();
    } catch (err) {
      setNotice(`账号操作失败：${err instanceof Error ? err.message : String(err)}`);
    } finally {
      setAccountBusy(false);
    }
  }

  async function handleAccountLogout() {
    setAccountBusy(true);
    try {
      cancelResume();
      targetRef.current = null;
      const result = await gatewayApi.logoutAccount();
      setShowAccountPanel(false);
      setNotice(result.agentError ? '已退出账号，请在诊断中确认本机解绑状态。' : '已退出账号');
      await refreshAll();
    } catch (err) {
      setNotice(`退出失败：${err instanceof Error ? err.message : String(err)}`);
    } finally {
      setAccountBusy(false);
    }
  }

  async function handleQuickConnect(e: React.FormEvent) {
    e.preventDefault();
    cancelResume();
    const request = intent.current;
    setConnecting(true);
    setNotice('正在连接…');
    try {
      const session = splitMode
        ? await gatewayApi.connectQuick({
            assistCode: assistCodeInput.trim(),
            pin: assistPinInput.trim(),
          })
        : await gatewayApi.connectQuick({ text: quickInput.trim() });
      if (request !== intent.current) { await refreshAll(); return; }
      selectSession(session.sessionId);
      setQuickInput('');
      setAssistCodeInput('');
      setAssistPinInput('');
      setNotice(`已连接 ${session.device.name}`);
      await refreshAll();
    } catch (err) {
      setNotice(`连接失败：${err instanceof Error ? err.message : String(err)}`);
    } finally {
      setConnecting(false);
    }
  }

  async function handleConnectTrusted(host: SavedHostView) {
    cancelResume();
    const request = intent.current;
    setConnecting(true);
    setNotice(`正在连接 ${host.name}…`);
    try {
      const session = await gatewayApi.connectTrusted(host.deviceId);
      if (request !== intent.current) { await refreshAll(); return; }
      selectSession(session.sessionId);
      setNotice(`已连接 ${session.device.name}`);
      await refreshAll();
    } catch (err) {
      setNotice(`连接失败：${err instanceof Error ? err.message : String(err)}`);
    } finally {
      setConnecting(false);
    }
  }

  async function handleConnectOwned(deviceId: string) {
    cancelResume();
    const request = intent.current;
    setConnecting(true);
    setNotice(null);
    try {
      const session = await gatewayApi.connectOwned(deviceId);
      if (request !== intent.current) { await refreshAll(); return; }
      selectSession(session.sessionId);
      setNotice(`已连接 ${session.device.name}`);
      await refreshAll();
    } catch (err) {
      setNotice(`连接失败：${err instanceof Error ? err.message : String(err)}`);
    } finally {
      setConnecting(false);
    }
  }

  async function handleRemoveSavedHost(host: SavedHostView) {
    try {
      await gatewayApi.removeSavedHost(host.deviceId);
      setNotice(`已移除 ${host.name}`);
      await refreshAll();
    } catch (err) {
      setNotice(`移除失败：${err instanceof Error ? err.message : String(err)}`);
    }
  }

  async function handlePinCurrentIncoming() {
    try {
      const res = await gatewayApi.trustCurrentController();
      if (res.ok) {
        setNotice(`已固定信任 ${res.record?.controllerLabel ?? localAgent?.activeController?.label ?? ''}`.trim());
        await refreshAll();
      }
    } catch (err) {
      setNotice(`固定信任失败：${err instanceof Error ? err.message : String(err)}`);
    }
  }

  async function handleRevokeTrusted(trustId: string, label: string) {
    try {
      await gatewayApi.revokeTrustedController({ trustId });
      setNotice(`已撤销 ${label}`);
      await refreshAll();
    } catch (err) {
      setNotice(`撤销失败：${err instanceof Error ? err.message : String(err)}`);
    }
  }

  async function renewAssist(pin?: string) {
    if (renewingCode) return;
    setRenewingCode(true);
    try {
      const response = pin ? await gatewayApi.setLocalAssistPin(pin) : await gatewayApi.refreshLocalAssist();
      if (!response.ok) throw Error('unconfirmed');
      setCustomPinOpen(false);
      setCustomPinDraft('');
      setCopiedKey(null);
      setNotice(pin ? '本机验证码已更新' : '已刷新识别码');
    } catch {
      setNotice('连接服务未确认新识别码，请检查网络后重试。');
    } finally {
      await refreshAll();
      setRenewingCode(false);
    }
  }

  async function handleSaveCustomPin(e: React.FormEvent) {
    e.preventDefault();
    const cleaned = customPinDraft.replace(/\D/g, '');
    if (cleaned.length !== 6) {
      setNotice('验证码必须是 6 位数字');
      return;
    }
    await renewAssist(cleaned);
  }

  async function handleWakeOfflineDevice(dev: DeviceInfo) {
    const mac = dev.macAddresses?.[0];
    if (!mac) {
      setNotice(`设备 ${dev.name} 尚未记录 MAC 地址，无法发送 WOL 魔术包。`);
      return;
    }
    const relaySession = activeSession;
    if (!/^(?:[0-9A-F]{2}[:-]){5}[0-9A-F]{2}$/i.test(mac) || /^(00|ff)([:-]\1){5}$/i.test(mac)) {
      setNotice('目标网卡地址无效，请在该电脑在线时刷新设备信息');
      return;
    }
    if (!relaySession || !relaySession.device.online || relaySession.device.deviceId === dev.deviceId ||
        relaySession.device.mode !== 'owned' || !relaySession.grantedScopes.includes('shell_exec') ||
        !devices.some(d => d.deviceId === relaySession.device.deviceId)) {
      setNotice(`请先选中同局域网内、已授权唤醒操作的自有主机，再点击唤醒 ${dev.name} (${mac})。`);
      return;
    }
    const lan = (device: DeviceInfo) => device.endpoints.filter(e => e.kind === 'ipv4_lan').map(e => e.host);
    const local = lan(relaySession.device);
    const target = lan(dev);
    const hint = local.some(a => target.some(b => a.split('.').slice(0, 3).join('.') === b.split('.').slice(0, 3).join('.')))
      ? '上次记录的局域网地址前三段一致，仍需确认处于同一广播域。'
      : '无法确认两端处于同一局域网，跨路由可能失败。';
    if (!window.confirm('通过 ' + relaySession.device.name + ' 唤醒 ' + dev.name + '？\n' + hint +
        '\n请确认目标电脑已启用网卡唤醒并保持供电。发送成功不代表已开机。')) return;
    try {
      const res = await gatewayApi.sendWol(relaySession.sessionId, mac);
      if (!res.sent) throw new Error('中转设备未确认发送');
      setNotice(`已通过 ${relaySession.device.name} 向 ${dev.name} (${res.mac}) 发送 WOL 唤醒包`);
    } catch (err) {
      setNotice(`WOL 发送失败：${err instanceof Error ? err.message : String(err)}`);
    }
  }

  async function handleDisconnect(sessionId: string) {
    try {
      if (targetRef.current?.session.sessionId === sessionId) targetRef.current = null;
      await gatewayApi.disconnect(sessionId);
      setSelectedSessionId(prev => prev === sessionId ? null : prev);
      await refreshAll();
    } catch (err) {
      setNotice(`断开失败：${err instanceof Error ? err.message : String(err)}`);
    }
  }

  // Avoid duplicating a device in "自有设备" if it is already shown in "固定信任设备"
  const savedDeviceIds = useMemo(() => new Set(savedHosts.map((h) => h.deviceId)), [savedHosts]);
  const ownedOnlyDevices = useMemo(
    () => devices.filter((d) => !savedDeviceIds.has(d.deviceId)),
    [devices, savedDeviceIds],
  );

  const organizer = useDeviceOrganizer(JSON.stringify(['nexdesk.devices', gatewayStatus?.serverUrl,
    gatewayStatus?.account?.userId ?? gatewayStatus?.controllerId]), [...savedHosts, ...ownedOnlyDevices]);
  const visibleHosts = savedHosts.filter(organizer.matches);
  const visibleOwned = ownedOnlyDevices.filter(organizer.matches);

  const navItems: Array<{ id: NavView; label: string; short: string; icon: React.ReactNode }> = [
    { id: 'remote', label: '远程控制', short: '远控', icon: <MonitorPlay size={16} /> },
    { id: 'mesh', label: '异地游戏联机', short: '联机', icon: <Gamepad2 size={16} /> },
    { id: 'ai-mcp', label: 'AI / MCP 接管', short: 'AI', icon: <Bot size={16} /> },
    { id: 'mobile-deploy', label: '移动与打包', short: '分发', icon: <Smartphone size={16} /> },
    { id: 'telemetry', label: '安全审计流', short: '审计', icon: <Activity size={16} /> },
  ];

  const shareText =
    codeReady && localAgent
      ? `NexDesk 识别码：${localAgent.assistCode}  验证码：${localAgent.pin}`
      : '';

  return (
    <div className="shell">
      <aside className="rail">
        <div className="brand">
          <div className="brand-mark">
            <Zap size={18} />
          </div>
          <div>
            <div className="brand-title">NEXDESK</div>
            <div className="brand-sub">远控 · 联机</div>
          </div>
        </div>

        <nav className="nav">
          {navItems.filter(item => professional || item.id === 'remote' || item.id === 'mesh').map((item) => (
            <button
              key={item.id}
              className={`nav-item ${view === item.id ? 'active' : ''}`}
              onClick={() => setView(item.id)}
            >
              {item.icon}
              {item.label}
              {item.id === 'mesh' && meshStatus?.running && (
                <span className="nav-dot-online" title="虚拟局域网在线" />
              )}
              {item.id === 'remote' && activeSessions.length > 0 && (
                <span className="pill cyan mono" style={{ marginLeft: 'auto', padding: '1px 6px', fontSize: 10 }}>
                  {activeSessions.length}
                </span>
              )}
            </button>
          ))}
        </nav>

        <div className="rail-footer">
          <button className="btn" onClick={() => {
            if (professional && view !== 'mesh') setView('remote');
            setShowServerConfig(false);
            localStorage.setItem('nexdesk.view', professional ? 'simple' : 'pro');
            setProfessional(!professional);
          }}><Settings size={14} />{professional ? '返回普通模式' : '专业模式'}</button>
          <div className="health-row">
            <span>
              <span className={`dot ${gatewayStatus?.connectedToSignaling ? 'ok' : 'off'}`} />
              {professional ? '信令中心' : '连接服务'}
            </span>
            <span className="mono">{gatewayStatus?.connectedToSignaling ? 'ONLINE' : 'OFFLINE'}</span>
          </div>
          <div className="health-row">
            <span>
              <span className={`dot ${codeReady ? 'ok' : 'off'}`} />
              本机识别码
            </span>
            <span className="mono">{codeReady ? 'READY' : assistPaused ? '暂停' : assistState === 'locked' ? '已锁定' : 'OFF'}</span>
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
            刷新状态
          </button>
        </div>
      </aside>

      <main className="main">
        <header className="topbar">
          <div className="topbar-left">
            <span className="topbar-title">
              {view === 'remote' && '远程控制'}
              {view === 'mesh' && '异地联机'}
              {view === 'ai-mcp' && 'AI / MCP'}
              {view === 'mobile-deploy' && '移动与打包'}
              {view === 'telemetry' && '审计日志'}
            </span>
            {professional && <button
              className="pill mono clickable"
              onClick={() => setShowServerConfig((v) => !v)}
              title="点击切换自有域名信令中心地址与密钥"
            >
              <Globe size={12} />
              {gatewayStatus?.serverUrl || '未配置信令中心'}
              <Settings size={11} />
            </button>}
            <button
              className={`pill clickable ${gatewayStatus?.account ? 'cyan' : ''}`}
              onClick={() => void openAccountPanel()}
              title="登录账号自动绑定名下所有电脑和手机"
            >
              <UserCheck size={12} />
              {gatewayStatus?.account ? gatewayStatus.account.displayName : '登录账号'}
            </button>
            <button
              className={`pill clickable ${(!codeReady && !assistPaused) || gatewayError ? 'amber' : ''}`}
              onClick={() => {
                const next = !showDiagnostics;
                setShowDiagnostics(next);
                if (next) void runRemoteDiag();
              }}
              title="检查本机服务、安全软件拦截、端口残留与防火墙"
            >
              <Wrench size={12} />
              诊断
            </button>
          </div>
          <div style={{ display: 'flex', gap: 8, alignItems: 'center' }}>
            {meshStatus?.running && meshStatus.virtualIpv4 && (
              <button
                className="pill cyan mono clickable"
                onClick={() => copyText('top-mesh-ip', meshStatus.virtualIpv4!, `已复制虚拟 IP：${meshStatus.virtualIpv4}`)}
                title="点击复制本机游戏联机虚拟 IP"
              >
                <Gamepad2 size={11} />
                {meshStatus.virtualIpv4}
              </button>
            )}
            <span className="pill blue mono">固定 {savedHosts.length}</span>
            <span className="pill cyan mono">在线 {devices.filter((d) => d.online).length}/{devices.length}</span>
          </div>
        </header>

        <div className="content">
          {showDiagnostics && (
            <RemoteDiagnosticsPanel
              api={gatewayApi}
              gatewayId={gatewayStatus?.connectedToSignaling ? gatewayStatus.gatewayId : undefined}
              session={activeSession}
              diagnostics={remoteDiag}
              loading={diagLoading}
              onRefresh={runRemoteDiag}
              onAfterFix={refreshAll}
              onNotice={showNotice}
              onClose={() => setShowDiagnostics(false)}
            />
          )}

          {!showAccountPanel && gatewayStatus?.connectedToSignaling && gatewayStatus.account && (
            <AccountReminder key={gatewayStatus.serverUrl + gatewayStatus.account.userId}
              api={gatewayApi} userId={gatewayStatus.account.userId} server={gatewayStatus.serverUrl}
              open={() => void openAccountPanel()} />
          )}
          {showAccountPanel && (
            <section className="panel">
              <div className="panel-head">
                <div className="panel-title">
                  <UserCheck size={15} color="#34e8c6" />
                  {gatewayStatus?.account ? '账号与自动绑定' : accountMode === 'register' ? '创建账号' : '登录账号'}
                </div>
                <span className="muted">
                  {gatewayStatus?.account
                    ? '同账号下的电脑与手机自动绑定，无需发码即可直连'
                    : '账号由当前连接服务管理 · ' + (gatewayStatus?.serverUrl ?? '服务离线')}
                </span>
              </div>
              {gatewayStatus?.account ? (
                <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', gap: 12 }}>
                  <div style={{ display: 'flex', gap: 8, alignItems: 'center' }}>
                    <span className="pill cyan">{gatewayStatus.account.displayName}</span>
                    <span className="muted mono">@{gatewayStatus.account.username}</span>
                    <span className="pill blue">{bound ? '本机已绑定' : '本机绑定待确认'}</span>
                  </div>
                  <div style={{ display: 'flex', gap: 8 }}>
                    <button className="btn danger" disabled={accountBusy} onClick={() => void handleAccountLogout()}>
                      退出登录
                    </button>
                    <button className="btn" onClick={() => setShowAccountPanel(false)}>
                      关闭
                    </button>
                  </div>
                </div>
              ) : (
                <form className="config-bar" onSubmit={handleAccountSubmit}>
                  <input
                    className="input"
                    placeholder="用户名"
                    value={accountUsername}
                    onChange={(e) => setAccountUsername(e.target.value)}
                    required
                  />
                  {accountMode === 'register' && (
                    <input
                      className="input"
                      placeholder="昵称（可选）"
                      value={accountDisplayName}
                      onChange={(e) => setAccountDisplayName(e.target.value)}
                    />
                  )}
                  <input
                    className="input"
                    type="password"
                    placeholder="密码"
                    value={accountPassword}
                    onChange={(e) => setAccountPassword(e.target.value)}
                    required
                  />
                  <button className="btn primary" type="submit" disabled={accountBusy}>
                    {accountBusy ? '处理中…' : accountMode === 'register' ? '创建并绑定本机' : '登录并绑定本机'}
                  </button>
                  {(!accountServerStatus || accountServerStatus.registrationOpen) && (
                    <button
                      className="btn"
                      type="button"
                      onClick={() => setAccountMode((m) => (m === 'login' ? 'register' : 'login'))}
                    >
                      {accountMode === 'login' ? '首次创建账号' : '已有账号登录'}
                    </button>
                  )}
                  <button className="btn" type="button" onClick={() => setShowAccountPanel(false)}>
                    取消
                  </button>
                </form>
              )}
              <AccountSecurity key={JSON.stringify([gatewayStatus?.serverUrl, gatewayStatus?.account?.userId])} server={gatewayStatus?.serverUrl ?? ''} api={gatewayApi} account={gatewayStatus?.account ?? null} />
            </section>
          )}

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
                  placeholder="wss://signaling.example.com/ws"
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
              网关未连接（<span className="mono">{DEFAULT_GATEWAY_URL}</span>）：{gatewayError}
            </div>
          )}
          {notice && (
            <div className="banner-info" style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
              <span>{notice}</span>
              <button className="pill clickable" onClick={() => setNotice(null)}>
                关闭
              </button>
            </div>
          )}

          {/* ══════════════════ VIEW 1: UNIFIED REMOTE CONTROL ══════════════════ */}
          {view === 'remote' && (
            <>
              {/* UU-Remote style Dual Hero: Left = This PC Code, Right = Paste & Connect */}
              <div className="uu-hero-grid">
                {/* Left: This PC Identity & Incoming Control */}
                <section className="panel uu-code-card">
                  <div className="panel-head" style={{ marginBottom: 10 }}>
                    <div className="panel-title">
                      <ShieldCheck size={16} color="#34e8c6" />
                      本机设备
                    </div>
                    <div style={{ display: 'flex', gap: 6 }}>
                      {localAgent?.online && !assistPaused && (
                        <>
                          <button
                            className="btn"
                            style={{ padding: '5px 9px', fontSize: 11.5 }}
                            disabled={!codeReady}
                            onClick={() => setCustomPinOpen((v) => !v)}
                          >
                            <KeyRound size={12} />
                            自定义验证码
                          </button>
                          <button
                            className="btn"
                            style={{ padding: '5px 9px', fontSize: 11.5 }}
                            disabled={renewingCode}
                            onClick={() => void renewAssist()}
                          >
                            <RefreshCw size={12} />
                            刷新
                          </button>
                        </>
                      )}
                    </div>
                  </div>

                  {localAgent?.activeController && (
                    <div className="incoming-banner">
                      <div>
                        <div style={{ fontWeight: 600, fontSize: 13 }}>
                          {localAgent.activeController.label} 正在控制本机
                        </div>
                        <div className="muted" style={{ fontSize: 11.5, marginTop: 2 }}>
                          {localAgent.activeSessionPinned ? '长期信任' : '单次授权'}
                        </div>
                      </div>
                      <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap' }}>
                        {!localAgent.activeSessionPinned && (
                          <button className="btn primary" onClick={() => void handlePinCurrentIncoming()}>
                            <Pin size={13} />
                            固定信任
                          </button>
                        )}
                        <button
                          className="btn danger"
                          onClick={() =>
                            void gatewayApi.revokeActiveAgentSession().then(() => {
                              setNotice('已断开连接');
                              void refreshAll();
                            })
                          }
                        >
                          <ShieldAlert size={13} />
                          断开
                        </button>
                      </div>
                    </div>
                  )}
                  {codeReady && localAgent ? (
                    <>
                      <div className="uu-code-row">
                        <div>
                          <div className="code-label">设备识别码</div>
                          <div className="uu-code-digits mono">{localAgent.assistCode || '--- --- ---'}</div>
                        </div>
                        <div className="uu-pin-box">
                          <div className="code-label">验证码</div>
                          <div className="uu-pin-digits mono">{localAgent.pin || '------'}</div>
                        </div>
                      </div>

                      {localAgent.expiresAt && <div className="muted" style={{marginTop: 6}}>
                        本次识别码有效至 {new Date(localAgent.expiresAt).toLocaleTimeString()} · 仅分享给信任的人
                      </div>}
                      {customPinOpen && (
                        <form className="inline-form" style={{ marginTop: 10 }} onSubmit={handleSaveCustomPin}>
                          <input
                            className="input mono"
                            maxLength={6}
                            placeholder="6 位数字验证码"
                            value={customPinDraft}
                            onChange={(e) => setCustomPinDraft(e.target.value)}
                          />
                          <button className="btn primary" type="submit">
                            保存
                          </button>
                        </form>
                      )}

                      <div style={{ display: 'flex', gap: 8, marginTop: 12, flexWrap: 'wrap' }}>
                        <button
                          className="btn primary"
                          style={{ flex: 1 }}
                          disabled={!shareText}
                          onClick={() => {
                            if (localAgent.expiresAt && Date.now() >= localAgent.expiresAt) {
                              setNotice('旧识别码已过期，正在获取新码。');
                              void refreshAll();
                              return;
                            }
                            copyText('self-code', shareText, '已复制识别码与验证码');
                          }}
                        >
                          {copiedKey === 'self-code' ? <Check size={14} /> : <Copy size={14} />}
                          {copiedKey === 'self-code' ? '已复制' : '复制识别码与验证码'}
                        </button>
                      </div>


                    </>
                  ) : assistMessage ? (
                    <p className={assistState === 'locked' ? 'banner-error' : 'muted'}>{assistMessage}</p>
                  ) : (
                    <div style={{ display: 'flex', flexDirection: 'column', gap: 10 }}>
                      <div style={{ fontSize: 13, color: '#f5b947', fontWeight: 500 }}>
                        {localAgent?.lastError
                          ? `本机被控服务未就绪：${localAgent.lastError}`
                          : '暂时无法提供有效识别码，请检查连接服务和本机诊断。'}
                      </div>
                      {remoteDiag?.checks
                        .filter((c) => c.status === 'fail' || c.status === 'warn')
                        .slice(0, 2)
                        .map((c) => (
                          <div
                            key={c.id}
                            style={{
                              padding: '8px 10px',
                              borderRadius: 8,
                              background: 'rgba(10, 16, 24, 0.72)',
                              border: '1px solid var(--border-subtle)',
                              fontSize: 12,
                            }}
                          >
                            <div style={{ fontWeight: 600 }}>{c.label}：{c.detail}</div>
                            {c.guide && <div className="muted" style={{ marginTop: 2 }}>{c.guide}</div>}
                          </div>
                        ))}
                      <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap' }}>
                        <button
                          className="btn primary"
                          onClick={() => {
                            setShowDiagnostics(true);
                            void runRemoteDiag();
                          }}
                        >
                          <Wrench size={13} />
                          打开故障诊断与一键修复
                        </button>
                      </div>
                    </div>
                  )}
                </section>

                {/* Right: UU-Style Single-Box Copy/Paste Quick Connect */}
                <section className="panel uu-connect-card">
                  <div className="panel-head" style={{ marginBottom: 14 }}>
                    <div className="panel-title">
                      <Radio size={16} color="#4ea1ff" />
                      连接远程电脑
                    </div>
                    <button
                      className="pill clickable"
                      type="button"
                      onClick={() => setSplitMode((v) => !v)}
                    >
                      {splitMode ? '单框粘贴' : '分开输入'}
                    </button>
                  </div>

                  <form onSubmit={handleQuickConnect} style={{ display: 'flex', flexDirection: 'column', gap: 10 }}>
                    {!splitMode ? (
                      <>
                        <div className="inline-form">
                          <input
                            className="input mono"
                            placeholder="粘贴识别码与验证码，如 482-910-374 123456"
                            value={quickInput}
                            onChange={(e) => setQuickInput(e.target.value)}
                          />
                          <button
                            className="btn primary"
                            type="submit"
                            disabled={connecting || !quickInput.trim()}
                          >
                            <MonitorPlay size={14} />
                            {connecting ? '连接中…' : '连接'}
                          </button>
                        </div>
                        {quickParsed && (
                          <div className="badge-row">
                            <span className="pill cyan mono">{quickParsed.code}</span>
                            <span className="pill amber mono">{quickParsed.pin}</span>
                          </div>
                        )}
                      </>
                    ) : (
                      <div className="assist-connect-bar">
                        <input
                          className="input mono"
                          placeholder="识别码"
                          value={assistCodeInput}
                          onChange={(e) => setAssistCodeInput(e.target.value)}
                        />
                        <input
                          className="input mono"
                          placeholder="验证码"
                          value={assistPinInput}
                          onChange={(e) => setAssistPinInput(e.target.value)}
                        />
                        <button
                          className="btn primary"
                          type="submit"
                          disabled={connecting || !assistCodeInput.trim() || !assistPinInput.trim()}
                        >
                          {connecting ? '连接中…' : '连接'}
                        </button>
                      </div>
                    )}
                  </form>
                </section>
              </div>

              {resume && <div className="panel">
                正在等待 {resume.session.device.name} 恢复连接（最多 3 分钟）
                <button className="btn" onClick={cancelResume}>取消重连</button>
              </div>}
              {!activeSession && activeSessions.length > 0 && (
                <section className="panel">
                  <h3>请选择要控制的设备</h3>
                  {activeSessions.map(s => <button className="btn" key={s.sessionId} onClick={() => selectSession(s.sessionId)}>
                    {s.device.name} · {s.device.deviceId.slice(-6)}
                  </button>)}
                </section>
              )}
              {activeSessions.map(session => (
                <SessionWorkspace key={session.sessionId} activeSession={session} activeSessions={activeSessions}
                  selected={activeSession === session} setSelectedSessionId={selectSession}
                  professional={professional} handleDisconnect={handleDisconnect} />
              ))}

              {organizer.toolbar}
              {/* Pinned Trusted Hosts + Owned Devices Matrix */}
              <div className="console-split">
                {/* Left: Persistent Trusted Hosts ("固定设备，免发码一键直连") */}
                <section className="panel">
                  <div className="panel-head">
                    <div className="panel-title">
                      <Pin size={15} color="#34e8c6" />
                      固定设备
                    </div>
                    <span className="muted mono">{visibleHosts.length} 台</span>
                  </div>
                  <div className="device-list">
                    {savedHosts.length === 0 && (
                      <div className="muted" style={{ padding: '14px 6px', fontSize: 12.5 }}>
                        暂无固定设备
                      </div>
                    )}
                    {visibleHosts.map((host) => {
                      const existing = activeSessions.find((s) => s.device.deviceId === host.deviceId);
                      return (
                        <div key={host.deviceId} className={`device-card ${existing ? 'connected' : ''}`}>
                          {organizer.card(host)}
                          <div className="device-card-top">
                            <div>
                              <div className="device-name">{host.name}</div>
                              <div className="device-meta mono">
                                {host.hostname} · 固定于 {new Date(host.pinnedAt).toLocaleDateString()}
                              </div>
                            </div>
                            <span className={`pill ${host.online ? 'cyan' : ''}`}>
                              {host.online ? 'ONLINE' : 'OFFLINE'}
                            </span>
                          </div>
                          <div className="badge-row">
                            <span className="pill cyan">长期免发码</span>
                            {host.device?.endpoints.some((e) => e.kind === 'ipv6') && (
                              <span className="pill blue mono">IPv6 直连</span>
                            )}
                            {host.device?.endpoints.some((e) => e.kind === 'easytier') && (
                              <span className="pill blue mono">异地组网</span>
                            )}
                          </div>
                          <div style={{ display: 'flex', gap: 8 }}>
                            {existing ? (
                              <>
                                <button
                                  className="btn primary"
                                  style={{ flex: 1 }}
                                  onClick={() => {
                                    selectSession(existing.sessionId);
                                  }}
                                >
                                  切到此设备
                                </button>
                                <button
                                  className="btn danger"
                                  onClick={() => void handleDisconnect(existing.sessionId)}
                                >
                                  <Power size={14} />
                                </button>
                              </>
                            ) : host.online ? (
                              <button
                                className="btn primary"
                                style={{ flex: 1 }}
                                disabled={connecting}
                                onClick={() => void handleConnectTrusted(host)}
                              >
                                <MonitorPlay size={14} />
                                一键免码远控
                              </button>
                            ) : host.device?.macAddresses?.length ? (
                              <button
                                className="btn"
                                style={{ flex: 1 }}
                                onClick={() => void handleWakeOfflineDevice(host.device!)}
                              >
                                <Power size={14} />
                                WOL 远程开机
                              </button>
                            ) : (
                              <button className="btn" style={{ flex: 1 }} disabled>
                                对方当前离线
                              </button>
                            )}
                            <button
                              className="btn"
                              title="从本机列表移除"
                              onClick={() => void handleRemoveSavedHost(host)}
                            >
                              <Trash2 size={14} />
                            </button>
                          </div>
                        </div>
                      );
                    })}
                  </div>
                </section>

                {/* Right: Owned Devices + Incoming Trust Revocation Management */}
                <div style={{ display: 'flex', flexDirection: 'column', gap: 16 }}>
                  <section className="panel">
                    <div className="panel-head">
                      <div className="panel-title">
                        <Cpu size={15} color="#4ea1ff" />
                        {gatewayStatus?.account ? `我的设备 · ${gatewayStatus.account.displayName}` : '自有设备'}
                      </div>
                      <span className="muted mono">{visibleOwned.length} 台</span>
                    </div>
                    <div className="device-list">
                      {ownedOnlyDevices.length === 0 && (
                        <div className="muted" style={{ padding: '12px 6px', fontSize: 12.5 }}>
                          {gatewayStatus?.account
                            ? '当前账号下暂无其他设备，在另一台电脑或手机登录同一账号即可自动出现'
                            : '点击顶部「登录账号」后，名下多台电脑和手机会自动绑定到这里，点一下即可免码直连'}
                        </div>
                      )}
                      {visibleOwned.map((dev) => {
                        const existing = activeSessions.find((s) => s.device.deviceId === dev.deviceId);
                        const hasMac = Boolean(dev.macAddresses && dev.macAddresses.length > 0);
                        return (
                          <div key={dev.deviceId} className={`device-card ${existing ? 'connected' : ''}`}>
                            {organizer.card(dev)}
                            <div className="device-card-top">
                              <div>
                                <div className="device-name">{dev.name}</div>
                                <div className="device-meta mono">
                                  {dev.hostname} · {dev.platform}/{dev.arch}
                                </div>
                              </div>
                              <span className={`pill ${dev.online ? 'cyan' : ''}`}>
                                {dev.online ? 'ONLINE' : 'OFFLINE'}
                              </span>
                            </div>
                            <div className="badge-row">
                              {dev.endpoints.some((e) => e.kind === 'ipv6') && (
                                <span className="pill cyan mono">IPv6</span>
                              )}
                              {dev.endpoints.some((e) => e.kind === 'easytier') && (
                                <span className="pill blue mono">Mesh</span>
                              )}
                              {dev.stream.apolloRunning && <span className="pill blue">串流服务在线</span>}
                            </div>
                            <div style={{ display: 'flex', gap: 8 }}>
                              {existing ? (
                                <>
                                  <button
                                    className="btn primary"
                                    style={{ flex: 1 }}
                                    onClick={() => selectSession(existing.sessionId)}
                                  >
                                    切到此设备
                                  </button>
                                  <button
                                    className="btn danger"
                                    onClick={() => void handleDisconnect(existing.sessionId)}
                                  >
                                    <Power size={14} />
                                  </button>
                                </>
                              ) : dev.hostname === 'boot-presence' ? (
                                <BootStatus online={dev.online} />
                              ) : dev.online ? (
                                <button
                                  className="btn primary"
                                  style={{ flex: 1 }}
                                  disabled={connecting}
                                  onClick={() => void handleConnectOwned(dev.deviceId)}
                                >
                                  一键远控
                                </button>
                              ) : (
                                <button
                                  className="btn"
                                  style={{ flex: 1 }}
                                  disabled={!hasMac}
                                  onClick={() => void handleWakeOfflineDevice(dev)}
                                >
                                  <Power size={14} />
                                  {hasMac ? 'WOL 远程开机' : '设备离线'}
                                </button>
                              )}
                            </div>
                          </div>
                        );
                      })}
                    </div>
                  </section>

                  {/* Host-side Trusted Controllers Revocation List */}
                  <section className="panel">
                    <div className="panel-head">
                      <div className="panel-title">
                        <UserCheck size={15} color="#f5b947" />
                        本机信任列表
                      </div>
                      <span className="muted mono">{localAgent?.trustedControllers?.length ?? 0} 台</span>
                    </div>
                    {(!localAgent?.trustedControllers || localAgent.trustedControllers.length === 0) ? (
                      <div className="muted" style={{ fontSize: 12.5 }}>
                        暂无信任设备
                      </div>
                    ) : (
                      <div className="device-list">
                        {localAgent.trustedControllers.map((tc) => (
                          <div key={tc.trustId} className="device-card">
                            <div className="device-card-top">
                              <div>
                                <div className="device-name">{tc.controllerLabel}</div>
                                <div className="device-meta mono">
                                  授权于 {new Date(tc.grantedAt).toLocaleString()}
                                </div>
                              </div>
                              <button
                                className="btn danger"
                                style={{ padding: '6px 10px', fontSize: 12 }}
                                onClick={() => void handleRevokeTrusted(tc.trustId, tc.controllerLabel)}
                              >
                                撤销信任
                              </button>
                            </div>
                          </div>
                        ))}
                      </div>
                    )}
                  </section>
                </div>
              </div>
            </>
          )}

          {/* ══════════════════ VIEW 2: EMBEDDED GAME MESH ══════════════════ */}
          {view === 'mesh' && (
            <MeshWorkspace
              api={gatewayApi}
              status={meshStatus}
              copiedKey={copiedKey}
              onCopy={copyText}
              onRefresh={refreshAll}
              onNotice={showNotice}
            />
          )}

          {/* ══════════════════ VIEW 3: AI / MCP ══════════════════ */}
          {view === 'ai-mcp' && (
            <section className="panel">
              <div className="panel-head">
                <div className="panel-title">
                  <Bot size={16} color="#34e8c6" />
                  MCP 接入配置
                </div>
                {mcpConfigJson && (
                  <button className="btn primary" onClick={() => copyText('mcp', mcpConfigJson, '已复制 MCP 配置')}>
                    {copiedKey === 'mcp' ? <Check size={14} /> : <Copy size={14} />}
                    {copiedKey === 'mcp' ? '已复制' : '复制 JSON'}
                  </button>
                )}
              </div>
              <pre className="code-block mono">
                {mcpConfigJson || '网关未启动'}
              </pre>
            </section>
          )}

          {/* ══════════════════ VIEW 4: MOBILE & PACKAGING ══════════════════ */}
          {view === 'mobile-deploy' && (
            <>
              <section className="panel">
                <div className="panel-head">
                  <div className="panel-title">
                    <Package size={16} color="#34e8c6" />
                    打包与部署命令
                  </div>
                </div>
                <pre className="code-block mono">
{`powershell -ExecutionPolicy Bypass -File scripts/start-nexdesk.ps1 -CreateDesktopShortcut
powershell -ExecutionPolicy Bypass -File scripts/package-nexdesk.ps1 -SelfContained -BundleNode
powershell -ExecutionPolicy Bypass -File deploy/start-signaling-detached.ps1`}
                </pre>
              </section>

              <section className="panel">
                <div className="panel-head">
                  <div className="panel-title">
                    <Smartphone size={16} color="#4ea1ff" />
                    移动端接入信息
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
                    刷新
                  </button>
                </div>
                <pre className="code-block mono">
                  {mobileInfo ? JSON.stringify(mobileInfo, null, 2) : '暂无接入信息'}
                </pre>
              </section>
            </>
          )}

          {/* ══════════════════ VIEW 5: AUDIT TELEMETRY ══════════════════ */}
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
                        暂无审计记录。发起任意远控、文件或命令行操作后将实时显示在这里。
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


function SessionWorkspace({activeSession, activeSessions, selected, setSelectedSessionId, handleDisconnect, professional}: {
  activeSession: ActiveSessionView;
  activeSessions: ActiveSessionView[];
  selected: boolean;
  setSelectedSessionId: (id: string) => void;
  handleDisconnect: (id: string) => Promise<void>;
  professional: boolean;
}) {
  const [sessionTab, setSessionTab] = useState<SessionTab>('desktop');
  const [selectedPreset, setSelectedPreset] = useState<string>('code-444');
  const [streamInfo, setStreamInfo] = useState<string>('');
  const [streamReport, setStreamReport] = useState<StreamStatusReport | null>(null);
  const [privacyEnabled, setPrivacyEnabled] = useState(false);

  // Terminal state
  const [shellKind, setShellKind] = useState<'pwsh' | 'powershell' | 'cmd'>('pwsh');
  const [cmdInput, setCmdInput] = useState('Get-ComputerInfo | Select-Object CsName, OsName, OsVersion');
  const [terminalLog, setTerminalLog] = useState<string>('');
  const [runningCmd, setRunningCmd] = useState(false);

  // File explorer
  const [remoteDir, setRemoteDir] = useState('C:\\Users');
  const [remoteEntries, setRemoteEntries] = useState<FsEntry[]>([]);
  const [loadingFiles, setLoadingFiles] = useState(false);

  const [notice, setNotice] = useState('');
  const showNotice = useCallback((text: string) => setNotice(text), []);
  const listVersion = React.useRef(0);
  const [openedDir, setOpenedDir] = useState('');
  const [transfer, setTransfer] = useState('');
  const inFlight = React.useRef<AbortController | null>(null);
  useEffect(() => () => inFlight.current?.abort(), [selected, sessionTab]);

  async function transferFile(item: File | FsEntry) {
    if (inFlight.current) return;
    const controller = new AbortController();
    const {signal} = controller;
    const id = activeSession.sessionId;
    const progress = (n: number, size: number) => setTransfer(item.name + ' · ' + Math.floor(100 * n / (size || 1)) + '%');
    inFlight.current = controller;
    setTransfer(item.name + ' · 正在准备');
    try {
      if (item instanceof File) {
        if (!openedDir || openedDir !== remoteDir) throw Error('请先打开目标目录');
        if (remoteEntries.some(e => e.name.toLowerCase() === item.name.toLowerCase())) throw Error('已有同名文件，请先改名');
        await upload(gatewayApi, id, openedDir, item, signal, progress);
        setNotice('已上传并校验 ' + item.name);
        if (!signal.aborted) await handleListFiles(openedDir);
      } else {
        const blob = await download(gatewayApi, id, item, signal, progress);
        signal.throwIfAborted();
        const anchor = document.createElement('a');
        anchor.href = URL.createObjectURL(blob);
        anchor.download = item.name;
        anchor.click();
        window.setTimeout(() => URL.revokeObjectURL(anchor.href), 60000);
        setNotice('分片校验通过，已请求保存 ' + item.name);
      }
    } catch (err) {
      setNotice(signal.aborted ? '已停止传输' : '传输失败，' + (err instanceof Error ? err.message : String(err)));
    } finally {
      inFlight.current = null;
      setTransfer('');
    }
  }
  useEffect(() => {
    if (!professional && sessionTab === 'terminal') setSessionTab('desktop');
  }, [professional, sessionTab]);
  async function handleLaunchStream() {
    if (!activeSession) return;
    const preset = STREAM_PRESETS.find((p) => p.id === selectedPreset) ?? STREAM_PRESETS[0];
    setStreamInfo('正在探测 IPv6 / 虚拟局域网路径与 Apollo 虚拟屏...');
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
          `优选通道: ${res.prepare.recommendedEndpoint ? `${res.prepare.recommendedEndpoint.kind.toUpperCase()} -> ${res.prepare.recommendedEndpoint.host}:${res.prepare.recommendedEndpoint.port}` : '未发现直连端点（建议开启异地联机房间）'}`,
          `Apollo 服务: ${res.prepare.stream.apolloRunning ? '运行中' : res.prepare.stream.apolloInstalled ? '已安装未启动' : '未安装'}`,
          `Moonlight 启动命令:\n${res.command}`,
          res.prepare.reason,
          res.prepare.artemisProfile && ('请求上限 ' + res.prepare.artemisProfile.fps + ' fps · ' + res.prepare.artemisProfile.bitrateKbps + ' kbps'),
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
      setNotice(`显示器请求结果：${res.message}`);
    } catch (err) {
      setNotice(`显示器请求失败：${err instanceof Error ? err.message : String(err)}`);
    }
  }

  async function handleExec(e: React.FormEvent) {
    e.preventDefault();
    if (!activeSession || !cmdInput.trim() || runningCmd) return;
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

  async function handleListFiles(targetPath = remoteDir) {
    if (!activeSession) return;
    const version = ++listVersion.current;
    setLoadingFiles(true);
    try {
      const res = await gatewayApi.rpc(activeSession.sessionId, 'fs.list', { path: targetPath });
      if (version !== listVersion.current) return;
      setOpenedDir(res.path);
      setRemoteDir(res.path);
      setRemoteEntries(res.entries);
    } catch (err) {
      if (version === listVersion.current) setNotice(`列目录失败：${err instanceof Error ? err.message : String(err)}`);
    } finally {
      if (version === listVersion.current) setLoadingFiles(false);
    }
  }

  if (!selected) return null;
  return (
    <section className="panel session-stage-panel">
      {notice && <button className="btn" onClick={() => setNotice('')}>{notice} ×</button>}
      <div className="panel-head" style={{ marginBottom: 10 }}>
        <div style={{ display: 'flex', alignItems: 'center', gap: 8, flexWrap: 'wrap' }}>
          {activeSessions.length > 1 && (
            <select
              className="select"
              value={activeSession.sessionId}
              onChange={(e) => setSelectedSessionId(e.target.value)}
            >
              {activeSessions.map((s) => (
                <option key={s.sessionId} value={s.sessionId}>
                  {s.device.name} · {s.device.deviceId.slice(-6)}
                </option>
              ))}
            </select>
          )}
          <div className="panel-title">
            <MonitorPlay size={16} color="#34e8c6" />
            正在控制：{activeSession.device.name} · {activeSession.device.deviceId.slice(-6)}
          </div>
          <span className={`pill ${formatTransportBadge(activeSession).tone} mono`}>
            <Wifi size={11} />
            {formatTransportBadge(activeSession).label}
          </span>
          {professional && activeSession.measured && (
            <span className="muted" title="连接时短时采样，探测超时不等于实际丢包率">
              估算 {activeSession.measured.mbps} Mbps · 探测未响应 {activeSession.measured.missed}/3
            </span>
          )}
          {activeSession.trusted && (
            <span className="pill cyan">
              <Pin size={11} />
              固定长期信任
            </span>
          )}
        </div>

        <div style={{ display: 'flex', gap: 8, alignItems: 'center' }}>
          <div className="tabs" style={{ marginBottom: 0 }}>
            <button
              className={`tab ${sessionTab === 'desktop' ? 'active' : ''}`}
              onClick={() => setSessionTab('desktop')}
            >
              <MonitorPlay size={13} />
              实时桌面
            </button>
            <button
              className={`tab ${sessionTab === 'stream' ? 'active' : ''}`}
              onClick={() => setSessionTab('stream')}
            >
              <Zap size={13} />
              高刷串流
            </button>
            {professional && <button
              className={`tab ${sessionTab === 'terminal' ? 'active' : ''}`}
              onClick={() => setSessionTab('terminal')}
            >
              <Terminal size={13} />
              远程终端
            </button>}
            <button
              className={`tab ${sessionTab === 'files' ? 'active' : ''}`}
              onClick={() => {
                setSessionTab('files');
                void handleListFiles();
              }}
            >
              <FolderOpen size={13} />
              文件管理
            </button>
          </div>
          <button
            className="btn danger"
            onClick={() => void handleDisconnect(activeSession.sessionId)}
          >
            <Power size={13} />
            断开
          </button>
        </div>
      </div>

      {sessionTab === 'desktop' && (
        <>
        <RemoteSystemAudio key={activeSession.sessionId} api={gatewayApi} session={activeSession} />
        {activeSession.grantedScopes.includes('input_control') && <ClipboardSync api={gatewayApi} id={activeSession.sessionId} onNotice={showNotice} />}
        <RemoteDesktopCanvas
          api={gatewayApi}
          session={activeSession}
          privacyEnabled={privacyEnabled}
          onTogglePrivacy={() => void handleTogglePrivacy()}
          onOpenHighRefresh={() => setSessionTab('stream')}
          onNotice={showNotice}
        />
        </>
      )}

      {sessionTab === 'stream' && (
        <div style={{ display: 'flex', flexDirection: 'column', gap: 14 }}>
          <div className="preset-grid">
            {STREAM_PRESETS.map((preset) => (
              <div
                key={preset.id}
                className={`preset-card ${selectedPreset === preset.id ? 'selected' : ''}`}
                onClick={() => setSelectedPreset(preset.id)}
              >
                <div className="preset-title">{preset.title}</div>
                <div className="preset-desc">{preset.desc}</div>
              </div>
            ))}
          </div>
          <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap' }}>
            <button className="btn primary" onClick={() => void handleLaunchStream()}>
              <MonitorPlay size={15} />
              拉起 Moonlight / 生成 Artemis 串流方案
            </button>
            <button className="btn" onClick={() => void handleInspectStreamStatus()}>
              <RefreshCw size={14} />
              远端串流体检
            </button>
            <button className="btn" onClick={() => void handleTogglePrivacy()}>
              {privacyEnabled ? '请求唤醒显示器' : '请求显示器熄屏'}
            </button>
          </div>
          {streamReport && (
            <div className="status-grid">
              <div className="status-item">
                <span className="muted">Apollo 宿主</span>
                <strong className="mono">
                  {streamReport.stream.apolloRunning
                    ? '运行中'
                    : streamReport.stream.apolloInstalled
                      ? '已安装未启动'
                      : '未安装'}
                </strong>
              </div>
              <div className="status-item">
                <span className="muted">虚拟屏 / 防火墙</span>
                <strong className="mono">
                  {streamReport.displays.some(d => d.isVirtual) ? '虚拟屏已激活' : streamReport.stream.virtualDisplayAvailable ? '支持，未激活' : '未检测到'} ·{' '}
                  {streamReport.firewallReady ? '防火墙已放行' : '未确认'}
                </strong>
              </div>
              <div className="status-item">
                <span className="muted">可用直连端点</span>
                <strong className="mono">{streamReport.endpoints.length} 条</strong>
              </div>
            </div>
          )}
          {streamInfo && <pre className="code-block mono">{streamInfo}</pre>}
        </div>
      )}

      {professional && sessionTab === 'terminal' && (
        <div style={{ display: 'flex', flexDirection: 'column', gap: 10 }}>
          <form className="terminal-bar" onSubmit={handleExec}>
            <select
              className="select mono"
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
              placeholder="输入远端命令..."
            />
            <button className="btn primary" type="submit" disabled={runningCmd}>
              {runningCmd ? '执行中...' : '执行'}
            </button>
          </form>
          <pre className="terminal-output mono">
            {terminalLog || '输入 PowerShell / CMD 命令后在此实时回显（默认启用安全护栏）。'}
          </pre>
        </div>
      )}

      {sessionTab === 'files' && (
        <div style={{ display: 'flex', flexDirection: 'column', gap: 10 }}>
          <div className="inline-form">
            <input
              className="input mono"
              aria-label="远端目录"
              onKeyDown={e => { if (e.key === 'Enter') void handleListFiles(); }}
              value={remoteDir}
              disabled={!!transfer || loadingFiles} onChange={(e) => setRemoteDir(e.target.value)}
            />
            <button className="btn primary" onClick={() => void handleListFiles()} disabled={loadingFiles || !!transfer}>
              {loadingFiles ? '读取中...' : '打开目录'}
            </button>
          </div>
          <div className="inline-form">
            <label className="btn">上传文件
              <input type="file" hidden disabled={!!transfer || loadingFiles || !openedDir || remoteDir !== openedDir}
                onChange={event => {
                  const file = event.currentTarget.files?.[0];
                  event.currentTarget.value = '';
                  if (file) void transferFile(file);
                }} />
            </label>
            <span className="muted" role="status">{transfer || '单文件最大 256 MiB · 同名文件不会被覆盖'}</span>
            {transfer && <button className="btn" onClick={() => inFlight.current?.abort()}>取消</button>}
          </div>
          {openedDir && <span className="muted mono">当前目录 · {openedDir}</span>}
          <div className="file-list">
            {openedDir && !loadingFiles && !remoteEntries.length && <div className="file-row muted">文件夹为空</div>}
            {remoteEntries.map((entry) => (
              <div
                key={entry.path}
                className="file-row mono"
                role={entry.isDir ? 'button' : undefined}
                tabIndex={entry.isDir ? 0 : undefined}
                onKeyDown={e => { if (!transfer && entry.isDir && e.key === 'Enter') void handleListFiles(entry.path); }}
                style={{ cursor: entry.isDir ? 'pointer' : 'default' }}
                onClick={() => !transfer && entry.isDir && void handleListFiles(entry.path)}
              >
                <span>{entry.isDir ? `📁 ${entry.name}` : `📄 ${entry.name}`}</span>
                {!entry.isDir && <button className="btn" disabled={!!transfer || loadingFiles} onClick={() => void transferFile(entry)}>下载</button>}
                <span className="muted">
                  {entry.isDir ? '文件夹' : entry.size === 0 ? '0 KB' : `${Math.max(1, Math.round(entry.size / 1024))} KB`}
                </span>
              </div>
            ))}
          </div>
        </div>
      )}
    </section>
  );
}

function BootStatus({online}: {online: boolean}) {
  const bridge = (window as Window & {chrome?: {webview?: {postMessage: (text: string) => void}}}).chrome?.webview;
  const [address, setAddress] = useState('');
  if (!online) return <span className="muted">开机服务离线</span>;
  return <div>
    <span className="muted">系统在线 · 开机服务只报告状态</span>
    {bridge && <details>
      <summary>通过 Windows 远程桌面登录</summary>
      <p>仅适用于已启用 Windows 远程桌面的电脑。请填写你确认过的可达地址，登录由 Windows 处理。</p>
      <input className="input" aria-label="Windows 登录目标" value={address} maxLength={253}
        onChange={e => setAddress(e.target.value)} placeholder="主机名或 IP 地址" />
      <button className="btn" disabled={!address.trim()}
        onClick={() => bridge.postMessage('nexdesk:windows-signin:' + address.trim())}>核对地址并打开</button>
    </details>}
  </div>;
}
