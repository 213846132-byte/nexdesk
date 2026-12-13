import { useEffect, useRef, useState } from 'react';
import type { GatewayApi, MeshLocalStatus, MeshRoomCheck, MeshRoomCheckStatus } from '../api';

interface Props {
  api: GatewayApi;
  room: MeshLocalStatus | null;
  active: boolean;
  onCopy: (key: string, text: string, label?: string) => void;
}

const states: Record<MeshRoomCheck['state'], string> = {
  waiting: '等待队友同意并配对',
  testing: '双方已配对，正在交换实测结果',
  finished: '实测已结束',
  expired: '实测已超时',
  stopped: '实测已停止',
  failed: '实测中途失败',
};

function comparison(match: boolean | null) {
  return match == null ? '待核对' : match ? '双方填写一致' : '双方填写有差异';
}

export function MeshRoomCheckPanel({ api, room, active, onCopy }: Props) {
  const [status, setStatus] = useState<MeshRoomCheckStatus | null>(null);
  const [pairing, setPairing] = useState<{ id: string; code: string } | null>(null);
  const [game, setGame] = useState('');
  const [version, setVersion] = useState('');
  const [mods, setMods] = useState('');
  const [noMods, setNoMods] = useState(false);
  const [port, setPort] = useState('');
  const [code, setCode] = useState('');
  const [consent, setConsent] = useState(false);
  const [allowBroadcast, setAllowBroadcast] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [pollError, setPollError] = useState('');
  const [checklistRoom, setChecklistRoom] = useState('');
  const revision = useRef(0);

  useEffect(() => {
    if (!active || busy) return;
    let cancelled = false;
    let timer: number;
    async function update() {
      const requestedAt = revision.current;
      try {
        const latest = await api.getMeshRoomCheck();
        if (!cancelled && requestedAt === revision.current) {
          setStatus(latest);
          setPollError('');
        }
      } catch (cause) {
        if (!cancelled && requestedAt === revision.current) {
          setPollError(cause instanceof Error ? cause.message : String(cause));
        }
      }
      if (!cancelled) timer = window.setTimeout(update, 1000);
    }
    void update();
    return () => { cancelled = true; window.clearTimeout(timer); };
  }, [api, active, busy, room?.roomId, room?.running]);

  useEffect(() => {
    setConsent(false);
    setAllowBroadcast(false);
    setCode('');
  }, [room?.roomId, room?.startedAt]);

  useEffect(() => {
    if (room?.running && room.roomId) setChecklistRoom(room.roomId);
  }, [room?.running, room?.roomId]);

  useEffect(() => {
    if (status?.check?.peerConfirmed || status?.check?.socketReleased) setPairing(null);
  }, [status?.check?.peerConfirmed, status?.check?.socketReleased]);

  const peers = room?.peers.filter((peer) => !peer.isLocal && /^\d+(\.\d+){3}$/.test(peer.ipv4)) ?? [];
  const peer = peers.length === 1 ? peers[0] : undefined;
  const lastCheck = status?.check;
  const check = lastCheck && (lastCheck.roomId === room?.roomId || !room?.roomId) ? lastCheck : null;
  const running = lastCheck?.socketReleased === false;
  const portValue = Number(port);
  const validPort = /^\d{1,5}$/.test(port) && portValue >= 1 && portValue <= 65535;
  const ready = Boolean(room?.running && room.virtualIpv4 && room.roomId && peer && validPort &&
    game.trim() && version.trim() && (noMods || mods.trim()) && consent && !running && !busy);

  async function start(mode: 'offer' | 'join') {
    if (!ready || !room?.roomId || !peer) return;
    revision.current += 1;
    setBusy(true);
    setError('');
    try {
      const started = await api.startMeshRoomCheck({
        roomId: room.roomId, peerId: peer.id, port: portValue, game: game.trim(), version: version.trim(),
        mods: noMods ? '' : mods.trim(), noMods, consent, allowBroadcast, mode,
        code: mode === 'join' ? code.trim() : '',
      });
      setStatus({ check: started.check, roomExited: false, exitAddressRemoved: null });
      setPairing(started.pairingCode ? { id: started.check.id, code: started.pairingCode } : null);
      setConsent(false);
      setAllowBroadcast(false);
      setCode('');
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : String(cause));
    } finally {
      setBusy(false);
    }
  }

  async function stop() {
    if (!check || busy) return;
    revision.current += 1;
    setBusy(true);
    setError('');
    try {
      setStatus(await api.stopMeshRoomCheck(check.id));
      setPairing(null);
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : String(cause));
    } finally {
      setBusy(false);
    }
  }

  return (
    <div style={{ display: 'grid', gap: 16 }}>
      <section className="panel">
        <div className="panel-head"><div className="panel-title">双端 UDP 实测</div></div>
        <p className="muted">
          两人进入同一个 NexDesk 房间，先关闭占用端口的游戏。双方填各自的版本、同一个已配置的游戏 UDP 端口并勾选同意，
          一人创建配对码，另一人输入。配对有效期最长 90 秒。
        </p>
        {!room?.running && <p>先在大厅连接一个房间。</p>}
        {room?.running && !peer && <p>请等待房间里恰好有一名拥有虚拟 IPv4 的队友。</p>}
        {room?.running && peer && (
          <fieldset disabled={running || busy} style={{ border: 0, padding: 0, minWidth: 0 }}>
            <p>本次队友 <strong>{peer.hostname || peer.id}</strong> <span className="mono">{peer.ipv4}</span></p>
            <div className="two-col">
              <label className="field-label">游戏及版本分支
                <input className="input" value={game} maxLength={120} onChange={(event) => setGame(event.target.value)} />
              </label>
              <label className="field-label">游戏版本号
                <input className="input" value={version} maxLength={120} onChange={(event) => setVersion(event.target.value)} />
              </label>
              <label className="field-label">游戏已配置的 UDP 端口
                <input className="input mono" inputMode="numeric" value={port} maxLength={5}
                  onChange={(event) => setPort(event.target.value)} />
              </label>
              <label className="field-label">模组及版本，按加载顺序每行一项
                <textarea className="input" value={mods} rows={3} maxLength={4096} disabled={noMods}
                  onChange={(event) => setMods(event.target.value)} />
              </label>
            </div>
            <div style={{ display: 'grid', gap: 8, marginTop: 12 }}>
              <label><input type="checkbox" checked={noMods} onChange={(event) => setNoMods(event.target.checked)} /> 本机使用无模组配置</label>
              <label><input type="checkbox" checked={consent} onChange={(event) => setConsent(event.target.checked)} /> 确认这是游戏配置的 UDP 端口，同意与上述队友实测并比对版本及模组摘要</label>
              <label><input type="checkbox" checked={allowBroadcast} onChange={(event) => setAllowBroadcast(event.target.checked)} /> 允许在当前虚拟网段收发测试广播，双方勾选后执行</label>
            </div>
            <div style={{ display: 'flex', flexWrap: 'wrap', alignItems: 'end', gap: 8, marginTop: 12 }}>
              <button className="btn primary" disabled={!ready} onClick={() => void start('offer')}>创建配对码并等待</button>
              <label className="field-label">队友的配对码
                <input className="input mono" type="password" autoComplete="off" value={code} maxLength={32}
                  onChange={(event) => setCode(event.target.value)} />
              </label>
              <button className="btn" disabled={!ready || !/^[0-9a-f]{32}$/i.test(code.trim())}
                onClick={() => void start('join')}>加入这次实测</button>
            </div>
          </fieldset>
        )}
        {(error || pollError) && <p role="alert">{error || pollError}</p>}
        {check && (
          <div className="mesh-stat-card" style={{ marginTop: 12 }}>
            <div role="status">
              <strong>{states[check.state]}</strong> · <span className="mono">{check.peerIpv4}:{check.port} UDP</span>
              {check.state === 'waiting' && <p>配对截止 {new Date(check.expiresAt).toLocaleTimeString()}</p>}
              {check.detail && <p>{check.detail}</p>}
              <ul>
                <li>双向 UDP 握手 · {check.peerConfirmed ? '已收到队友对本次握手的确认' : '未建立双向握手'}</li>
                <li>游戏与版本 · {comparison(check.versionMatches)}</li>
                <li>模组及加载顺序 · {comparison(check.modsMatch)}</li>
                <li>广播接收 · {check.broadcastReceived ? '已收到队友的测试广播' : check.broadcastAllowed ? '未收到' : '未获双方广播许可'}</li>
                <li>广播发送 · {check.broadcastDelivered ? '队友已确认收到' : check.broadcastAllowed ? '未收到队友确认' : '未获双方广播许可'}</li>
                <li>退出恢复 · {check.socketReleased ? 'NexDesk 已释放测试端口，可以重新启动游戏' : '测试端口使用中'}</li>
                {status?.roomExited && (
                  <li>离开房间 · {status.exitAddressRemoved === true ? '原虚拟 IPv4 已从 NexDesk 网卡移除' :
                    status.exitAddressRemoved === false ? '网卡仍有原虚拟 IPv4，可稍后复查' : '暂未读到网卡状态'}</li>
                )}
              </ul>
            </div>
            {!check.socketReleased && (
              <div className="badge-row">
                {pairing?.id === check.id && !check.peerConfirmed && (
                  <button className="btn" onClick={() => onCopy('mesh-test-code', pairing.code, '已复制一次性实测配对码')}>
                    复制配对码给队友
                  </button>
                )}
                <button className="btn" disabled={busy} onClick={() => void stop()}>结束实测并释放端口</button>
              </div>
            )}
          </div>
        )}
      </section>

      <GameJoinChecklist key={`${checklistRoom || check?.roomId || ''}:${game}:${port}`}
        canPlay={room?.running === true && !running}
        canVerifyRecovery={!room?.roomId && !running && Boolean(checklistRoom || status?.roomExited)} />
    </div>
  );
}

function GameJoinChecklist({ canPlay, canVerifyRecovery }: { canPlay: boolean; canVerifyRecovery: boolean }) {
  return (
    <section className="panel">
      <div className="panel-head"><div className="panel-title">游戏内搜房与加入</div></div>
      <ol>
        <li>房主确认实际版本、模组版本和加载顺序，结束端口实测后在游戏里开房并开启局域网可见。</li>
        <li>队友打开游戏的局域网列表并刷新，核对显示的房名。搜不到时，若游戏支持直连，输入房主的 NexDesk 虚拟 IP 和实际游戏端口。TCP 游戏在这里用游戏客户端验证。</li>
        <li>进入同一局后确认双方都能操作。离开房间后，再启动游戏或开启房间，确认端口和原联机方式可以正常使用。</li>
      </ol>
      <div style={{ display: 'grid', gap: 8 }}>
        <label><input type="checkbox" disabled={!canPlay} /> 本机在游戏列表里看到了队友房间</label>
        <label><input type="checkbox" disabled={!canPlay} /> 双方在游戏里进入同一局并完成一次操作</label>
        <label><input type="checkbox" disabled={!canVerifyRecovery} /> 退出联机房间后，本机游戏已恢复原联机方式</label>
      </div>
    </section>
  );
}
