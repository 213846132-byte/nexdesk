import { useEffect, useState, type FormEvent } from 'react';
import type { AccountInfo, AccountSecurityView, GatewayApi } from '../api';

function message(error: unknown): string {
  return error instanceof Error ? error.message : '账号操作失败，请重试';
}

function RecoveryForm({ api }: { api: GatewayApi }) {
  const [busy, setBusy] = useState(false);
  const [notice, setNotice] = useState('');

  async function reset(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const form = event.currentTarget;
    const data = new FormData(form);
    const password = String(data.get('newPassword'));
    if (password !== data.get('confirm')) return setNotice('两次输入的新密码不同');
    setBusy(true);
    setNotice('');
    try {
      await api.resetAccount(String(data.get('username')).trim(), String(data.get('recoveryCode')).trim(), password);
      form.reset();
      setNotice('密码已重置，所有设备已退出。请用新密码登录，再生成新的恢复码。');
    } catch (error) { setNotice(message(error)); }
    finally { setBusy(false); }
  }

  return <details>
    <summary>忘记密码？用恢复码找回</summary>
    <p className="muted">输入之前保存的恢复码。重置成功后，所有设备都需要重新登录。</p>
    <form className="config-bar" onSubmit={reset}>
      <input className="input" aria-label="找回账号的用户名" name="username" placeholder="用户名" autoComplete="username" required maxLength={128} />
      <input className="input" aria-label="单次恢复码" name="recoveryCode" placeholder="恢复码" type="password" autoComplete="off" required />
      <input className="input" aria-label="新密码" name="newPassword" placeholder="新密码" type="password" autoComplete="new-password" required />
      <input className="input" aria-label="再次输入新密码" name="confirm" placeholder="再次输入新密码" type="password" autoComplete="new-password" required />
      <button className="btn primary" disabled={busy}>重置密码</button>
    </form>
    <p role="status">{notice}</p>
  </details>;
}

function markRead(key: string, at: number) {
  try { localStorage.setItem(key, String(at)); } catch { /* private browser window */ }
}

function securityKey(server: string, userId: string) {
  return JSON.stringify(['nexdesk.alerts',server,userId]);
}

// Keep names and device lists inside the account panel. A shared screen should
// show only that there is activity to review, never the device labels.
export function AccountReminder({api, userId, server, open}: {
  api: GatewayApi; userId: string; server: string; open: () => void;
}) {
  const [latest, setLatest] = useState<{at:number; count:number; failures:boolean} | null>(null);
  const key = securityKey(server, userId);
  useEffect(() => {
    let cancelled = false;
    let loading = false;
    let timer: ReturnType<typeof setTimeout> | undefined;
    async function check() {
      if (document.hidden || cancelled || loading) return;
      loading = true;
      clearTimeout(timer);
      try {
        const view = await api.getAccountSecurity(userId);
        if (cancelled) return;
        let seen = 0;
        try { seen = Number(localStorage.getItem(key)) || 0; } catch { /* storage unavailable */ }
        const login = view.devices.find(device => device.current)?.createdAt ?? 0;
        const fresh = view.alerts.filter(event => event.at > Math.max(login, seen));
        setLatest(fresh.length ? {
          at: Math.max(...fresh.map(event => event.at)), count: fresh.length,
          failures: fresh.some(event => event.kind === 'failed-logins'),
        } : null);
      } catch { /* The panel shows availability details, including older signaling versions. */ }
      finally {
        loading = false;
        if (!cancelled) timer = setTimeout(check, 45000);
      }
    }
    void check();
    document.addEventListener('visibilitychange',check);
    window.addEventListener('focus',check);
    return () => {
      cancelled = true;
      clearTimeout(timer);
      document.removeEventListener('visibilitychange',check);
      window.removeEventListener('focus',check);
    };
  }, [api, key, userId]);
  if (!latest) return null;
  return <div className="banner-info" role="status">
    <span>{latest.failures ? '账号出现多次登录失败，请核对登录设备。' : '账号有新的安全提醒。'} · {latest.count} 条</span>
    <button className="btn" onClick={open}>查看安全提醒</button>
    <button className="btn" onClick={() => {markRead(key, latest.at); setLatest(null);}}>标为已读</button>
  </div>;
}

function SecurityPanel({ api, userId, server }: { api: GatewayApi; userId: string; server: string }) {
  const [view, setView] = useState<AccountSecurityView | null>(null);
  const [version, setVersion] = useState(0);
  const [busy, setBusy] = useState(false);
  const [notice, setNotice] = useState('');
  const [loadError, setLoadError] = useState('');
  const [code, setCode] = useState('');
  const [confirmDevice, setConfirmDevice] = useState('');

  useEffect(() => {
    let active = true;
    let timer: ReturnType<typeof setTimeout>;
    async function load() {
      try {
        const next = await api.getAccountSecurity(userId);
        if (active) {
          setView(next);
          setLoadError('');
          if (!document.hidden && next.alerts.length) markRead(securityKey(server,userId), Math.max(...next.alerts.map(a => a.at)));
        }
      } catch (error) {
        if (active) { setView(null); setCode(''); setLoadError(message(error)); }
      } finally {
        if (active) timer = setTimeout(load, 30_000);
      }
    }
    void load();
    return () => { active = false; clearTimeout(timer); };
  }, [api, userId, version, server]);

  async function generate(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const form = event.currentTarget;
    const password = String(new FormData(form).get('password'));
    form.reset();
    setBusy(true);
    setNotice('');
    setCode('');
    try {
      const result = await api.generateRecoveryCode(userId, password);
      setCode(result.recoveryCode);
      setVersion((n) => n + 1);
    } catch (error) { setNotice(message(error)); }
    finally { setBusy(false); }
  }

  async function revoke(id: string) {
    setBusy(true);
    try {
      await api.revokeLoginDevice(userId, id);
      setConfirmDevice('');
      setNotice('已撤销，该设备需要重新登录。');
      setVersion((n) => n + 1);
    } catch (error) { setNotice(message(error)); }
    finally { setBusy(false); }
  }

  return <section aria-label="账号安全">
    <h3>账号安全</h3>
    {loadError && <p role="alert">{loadError} <button className="btn" onClick={() => setVersion((n) => n + 1)}>重试</button></p>}
    {!view && !loadError && <p role="status">正在读取登录设备…</p>}
    {view && <>
      <h4>找回账号</h4>
      <p className="muted">{view.recoveryEnabled ? '已设置恢复码。重新生成会立即作废旧码。' : '请先生成恢复码并离线保存，以便忘记密码时找回账号。'}</p>
      {code ? <div>
        <p>恢复码仅在此处显示一次，请保存到安全的位置。</p>
        <code style={{ overflowWrap: 'anywhere', userSelect: 'all' }}>{code}</code>{' '}
        <button className="btn" onClick={() => setCode('')}>已保存，隐藏恢复码</button>
      </div> : <form className="config-bar" onSubmit={generate}>
        <input className="input" aria-label="当前密码" type="password" name="password" placeholder="当前密码" autoComplete="current-password" required />
        <button className="btn" disabled={busy}>{view.recoveryEnabled ? '替换恢复码' : '生成单次恢复码'}</button>
      </form>}
      <h4>登录设备</h4>
      <ul>{view.devices.map((device) => <li key={device.id}>
        {device.label || '未命名设备'} · {device.createdAt ? new Date(device.createdAt).toLocaleString() : '早期版本登录，时间未知'}{' '}
        {device.current ? <span className="pill">当前设备</span> : confirmDevice === device.id ? <>
          <button className="btn danger" disabled={busy} onClick={() => void revoke(device.id)}>确认让此设备退出</button>{' '}
          <button className="btn" disabled={busy} onClick={() => setConfirmDevice('')}>取消</button>
        </> : <button className="btn" disabled={busy} onClick={() => setConfirmDevice(device.id)}>撤销登录</button>}
      </li>)}</ul>
      <h4>安全提醒</h4>
      {view.alerts.length === 0 ? <p className="muted">暂无安全提醒</p> : <ul>{view.alerts.map((alert, index) =>
        <li key={alert.at + '-' + index}>{new Date(alert.at).toLocaleString()} · {
          alert.kind === 'login' ? '新增登录：' + (alert.label || '未命名设备')
            : alert.kind === 'failed-logins' ? '多次密码验证失败，请检查登录设备。' : '密码已通过恢复码重置。'
        }</li>)}</ul>}
    </>}
    <p role="status">{notice}</p>
  </section>;
}

export function AccountSecurity({ api, account, server }: { api: GatewayApi; account: AccountInfo | null; server: string }) {
  return account ? <SecurityPanel key={account.userId} api={api} userId={account.userId} server={server} /> : <RecoveryForm api={api} />;
}
