import React, { useState } from 'react';
import { Download, RefreshCw, ShieldAlert, Wrench } from 'lucide-react';
import { LatencyPanel } from './LatencyPanel';
import type { ActiveSessionView, GatewayApi, LatencyReport, LatencyStats, RemoteDiagnosticCheck, RemoteDiagnosticsResponse } from '../api';

interface Props {
  api: GatewayApi;
  diagnostics: RemoteDiagnosticsResponse | null;
  gatewayId?: string;
  session?: ActiveSessionView;
  loading: boolean;
  onRefresh: () => Promise<void>;
  onAfterFix: () => Promise<void>;
  onNotice: (msg: string) => void;
  onClose?: () => void;
}

const reportCheckIds = new Set([
  'runtime_files', 'av_guard', 'ports_and_stale', 'gateway_local', 'agent_online', 'signaling_health', 'firewall_direct',
]);
const reportStatuses = new Set(['ok', 'warn', 'fail', 'info']);

interface DiagnosticReport {
  recovery?: Array<{ service: string; attempts: number; localApiReady: boolean; automaticRetriesExhausted: boolean }>;
}

// The exported timing report must never contain device labels, URLs, IDs or raw replies.
function timingFields(report: LatencyReport) {
  const number = (n: unknown) => typeof n === 'number' && Number.isFinite(n) && n >= 0 ? n : null;
  const sample = (s?: LatencyStats) => s && ({attempts:number(s.attempts),received:number(s.received),
    medianMs:number(s.medianMs),maxMs:number(s.maxMs)});
  return {measuredAt:number(report.measuredAt),timeoutMs:number(report.timeoutMs),
    signaling:sample(report.signaling),remote:sample(report.remote),processing:sample(report.processing),
    route:report.route && ['relay','direct-lan','direct-ipv6','direct-mesh','direct-rtc'].includes(report.route) ? report.route : undefined,
    method:report.method === 'net.probe' || report.method === 'net.ping' ? report.method : undefined};
}

function exportReport(diagnostics: RemoteDiagnosticsResponse & { report?: DiagnosticReport }, timing?: LatencyReport): void {
  const checks = diagnostics.checks
    .filter(({ id, status }) => reportCheckIds.has(id) && reportStatuses.has(status))
    .map(({ id, status }) => ({ id, status }));
  const recovery = diagnostics.report?.recovery
    ?.filter(({ service, attempts }) => (service === 'gateway' || service === 'agent') &&
      Number.isInteger(attempts) && attempts >= 0 && attempts <= 4)
    .map(({ service, attempts, localApiReady, automaticRetriesExhausted }) => ({
      service, attempts, localApiReady: localApiReady === true, automaticRetriesExhausted: automaticRetriesExhausted === true,
    })) ?? [];
  const data = { version: 1, generatedAt: new Date().toISOString(), checks, recovery, latency: timing && timingFields(timing) };
  const url = URL.createObjectURL(new Blob([JSON.stringify(data, null, 2)], { type: 'application/json' }));
  const download = document.createElement('a');
  download.href = url;
  download.download = 'nexdesk-diagnostics.json';
  download.click();
  window.setTimeout(() => URL.revokeObjectURL(url), 1000);
}

function pillClass(status: RemoteDiagnosticCheck['status']): string {
  switch (status) {
    case 'ok':
      return 'cyan';
    case 'warn':
      return 'amber';
    case 'fail':
      return 'danger';
    default:
      return 'blue';
  }
}

export function RemoteDiagnosticsPanel({
  api,
  diagnostics,
  loading,
  onRefresh,
  onAfterFix,
  gatewayId,
  session,
  onNotice,
  onClose,
}: Props) {
  const [busyFix, setBusyFix] = useState<string | null>(null);
  const checks = diagnostics?.checks ?? [];
  const key = JSON.stringify([gatewayId,session?.sessionId,session?.transport]);
  const [last,setLast] = useState<{key:string;report:LatencyReport} | null>(null);
  const timing = last?.key === key ? last.report : undefined;
  const supportedFix = (id?: string) => id && id !== 'copy_trust_paths' && id !== 'open_defender_exclusions';

  async function handleFix(check: RemoteDiagnosticCheck) {
    if (!check.fixId || busyFix || !supportedFix(check.fixId)) return;
    if (check.fixId === 'reset_device_identity' &&
      !window.confirm('重置设备 ID 后，原有设备记录需要重新配对。继续重置？')) return;
    if (check.fixId === 'allow_firewall_18791' &&
      !window.confirm('允许入站 TCP 和 UDP 流量访问端口 18791。确认修改 Windows 防火墙？')) return;

    setBusyFix(check.id);
    try {
      const res = await api.runRemoteDiagnosticFix(check.fixId, check.fixPayload ?? '');
      onNotice(res.message);
    } catch (err) {
      onNotice(`修复失败：${err instanceof Error ? err.message : String(err)}`);
    } finally {
      try {
        await Promise.allSettled([onAfterFix(), onRefresh()]);
      } finally {
        setBusyFix(null);
      }
    }
  }

  return (
    <section className="panel">
      <div className="panel-head">
        <div className="panel-title">
          <Wrench size={15} color="#34e8c6" />
          远控链路体检与引导
        </div>
        <div style={{ display: 'flex', gap: 8 }}>
          <button className="btn" disabled={loading || busyFix !== null} onClick={() => void onRefresh()}>
            <RefreshCw size={13} className={loading ? 'spin' : ''} />
            {loading ? '检查中…' : '重新检查'}
          </button>
          <button className="btn" disabled={(!diagnostics && !timing) || loading || busyFix !== null}
            onClick={() => exportReport(diagnostics ?? {checks:[],trustPaths:[]}, timing)}>
            <Download size={13} />
            导出脱敏报告
          </button>
          {onClose && (
            <button className="btn" onClick={onClose}>
              收起
            </button>
          )}
        </div>
      </div>

      {gatewayId && <LatencyPanel key={key} api={api} gatewayId={gatewayId} session={session}
        onResult={report => setLast(report ? {key,report} : null)} />}
      {checks.length === 0 ? (
        <div className="muted" style={{ fontSize: 12.5, padding: '8px 0' }}>
          {loading ? '正在探测本机服务、端口、防火墙与安全软件状态…'
            : '暂无体检结果。若控制台失去响应，请从 Windows 托盘打开「本机远控诊断」。'}
        </div>
      ) : (
        <div style={{ display: 'flex', flexDirection: 'column', gap: 8 }}>
          {checks.map((c) => (
            <div
              key={c.id}
              style={{
                display: 'flex',
                justifyContent: 'space-between',
                alignItems: 'center',
                gap: 12,
                padding: '10px 12px',
                borderRadius: 10,
                background: 'rgba(10, 16, 24, 0.72)',
                border: '1px solid var(--border-subtle)',
              }}
            >
              <div style={{ flex: 1, minWidth: 0 }}>
                <div style={{ display: 'flex', alignItems: 'center', gap: 8, marginBottom: 4 }}>
                  <span className={`pill ${pillClass(c.status)} mono`}>{c.status.toUpperCase()}</span>
                  <span style={{ fontWeight: 600, fontSize: 13 }}>{c.label}</span>
                </div>
                <div className="muted" style={{ fontSize: 12.5 }}>
                  {c.detail}
                </div>
                {c.guide && c.fixId !== 'copy_trust_paths' && (
                  <div style={{ fontSize: 12, color: '#f5b947', marginTop: 4 }}>
                    处理建议：{c.guide}
                  </div>
                )}
              </div>

              {supportedFix(c.fixId) && (
                <button
                  className={`btn ${c.status === 'fail' ? 'primary' : ''}`}
                  disabled={busyFix !== null || loading}
                  onClick={() => void handleFix(c)}
                >
                  <ShieldAlert size={13} />
                  {busyFix === c.id ? '正在处理并复检…' : c.fixLabel || '处理'}
                </button>
              )}
            </div>
          ))}
        </div>
      )}

    </section>
  );
}
