import { useEffect, useRef, useState } from 'react';
import type { ActiveSessionView, GatewayApi, LatencyReport, LatencyStats } from '../api';

type Props = {api: GatewayApi; gatewayId: string; session?: ActiveSessionView; onResult: (result: LatencyReport | null) => void};
const paths = {'direct-tcp':'TCP 直连','direct-rtc':'WebRTC 直连','direct-ipv6':'IPv6 直连','direct-lan':'局域网直连','direct-mesh':'组网直连',relay:'信令中继'};

function Stats({title,stats}: {title:string;stats:LatencyStats}) {
  return <div className="latency-stat">
    <span>{title}</span>
    <strong className="mono">{stats.medianMs === null ? '暂无数据' : stats.medianMs + ' ms'}</strong>
    <small>{stats.maxMs !== null && '最慢 ' + stats.maxMs + ' ms · '}{stats.received}/{stats.attempts} 次</small>
  </div>;
}

function explain(r: LatencyReport) {
  if (r.unavailable === 'scope') return '当前会话未授权查看桌面，只测了连接服务。';
  if (r.unavailable === 'unsupported') return '对方版本暂不支持回显或网络状态查询，建议两端升级。';
  if (r.unavailable === 'failed') return '远端未能完成测速，请检查连接和授权。';
  if ([r.signaling,r.remote].some(s => s && s.received < s.attempts)) return '有请求未在时限内返回。请检查网络波动和远端是否仍在运行。';
  if (!r.remote) return '只测了这台电脑到连接服务的往返。选中设备后可以测完整会话。';
  const total = r.remote.medianMs;
  if (total == null) return '没有收到远端回复，暂不判断原因。';
  if (total > 100 && (r.processing?.medianMs ?? 0) > total/2) return '远端处理时间较长，建议检查被控端的系统负载。';
  if (r.route === 'relay' && (r.signaling.medianMs ?? 0) > 150)
    return '这台电脑到连接服务的往返已经较慢。可检查本机网络，或尝试两端可直连的网络。';
  if (total > 150 && r.route === 'relay') return '到远端的中继往返较慢。先切到流畅画质，并检查直连条件。';
  if (total > 150) return '到远端的往返较慢，建议降低画质并检查网络。';
  return '本轮往返时间较短。若操作仍然滞后，可检查实际绘制帧率和远端负载。';
}

export function LatencyPanel({api,gatewayId,session,onResult}: Props) {
  const [busy,setBusy] = useState(false);
  const [error,setError] = useState('');
  const [result,setResult] = useState<LatencyReport|null>(null);
  const current = useRef<AbortController | null>(null);
  useEffect(() => () => { current.current?.abort(); current.current = null; }, []);
  async function start() {
    if (current.current) return;
    const controller = new AbortController();
    current.current = controller;
    setBusy(true); setError(''); setResult(null); onResult(null);
    try {
      const r = await api.measureLatency(gatewayId,session?.sessionId,
        AbortSignal.any([controller.signal,AbortSignal.timeout(17000)]));
      if (controller.signal.aborted) return;
      if (!r?.signaling || (session && r.route !== session.transport)) throw Error('连接路径已改变，请重测。');
      setResult(r); onResult(r);
    } catch (e) {
      if (!controller.signal.aborted) setError(e instanceof Error ? e.message : '测量失败，请检查连接');
    } finally {
      if (current.current === controller) { current.current=null; setBusy(false); }
    }
  }
  return <section className="latency-panel" aria-label="分段延迟">
    <div className="panel-head">
      <div>
        <div className="panel-title">连接延迟{session && <span> · {session.device.name} · {session.device.deviceId.slice(-6)}</span>}</div>
        <small>只测连接，不请求画面和键鼠。每组最多 7 次，单次等待 2.5 秒。</small>
      </div>
      <button className="btn" onClick={() => busy ? current.current?.abort() : void start()}>
        {busy ? '取消测速' : result ? '重新测速' : '测量延迟'}
      </button>
    </div>
    {busy && <p role="status">正在等待回显…</p>}
    {error && <span role="alert">{error}</span>}
    {result && <div aria-live="polite">
      <div className="latency-stats">
        <Stats title="本机到连接服务" stats={result.signaling}/>
        {result.remote && result.route && <Stats title={'远端往返 · ' + paths[result.route]} stats={result.remote}/>}
        {result.processing && <Stats title="其中远端处理" stats={result.processing}/>}
      </div>
      <p>{explain(result)}</p>
      <small>显示中位数。{result.method === 'net.probe' && '旧版兼容模式使用网络状态查询，包含网卡枚举耗时。'}
        {result.remote && '远端往返包含处理时间，不代表点击到画面的延迟。'}
      </small>
    </div>}
  </section>;
}
