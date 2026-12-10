import React, { useState } from 'react';
import { Check, Copy, RefreshCw, ShieldAlert, Wrench } from 'lucide-react';
import type { GatewayApi, RemoteDiagnosticCheck, RemoteDiagnosticsResponse } from '../api';

interface Props {
  api: GatewayApi;
  diagnostics: RemoteDiagnosticsResponse | null;
  loading: boolean;
  onRefresh: () => Promise<void>;
  onAfterFix: () => Promise<void>;
  onNotice: (msg: string) => void;
  onClose?: () => void;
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
  onNotice,
  onClose,
}: Props) {
  const [busyFix, setBusyFix] = useState<string | null>(null);
  const [copiedTrust, setCopiedTrust] = useState(false);

  const checks = diagnostics?.checks ?? [];
  const trustPaths = diagnostics?.trustPaths ?? [];

  async function handleFix(check: RemoteDiagnosticCheck) {
    if (!check.fixId) return;
    if (check.fixId === 'copy_trust_paths') {
      const text = check.fixPayload || trustPaths.join('\n');
      if (text) {
        await navigator.clipboard.writeText(text);
        setCopiedTrust(true);
        onNotice('已复制白名单路径，请在安全软件中全部添加为信任/排除项');
        window.setTimeout(() => setCopiedTrust(false), 1800);
      }
      return;
    }

    setBusyFix(check.id);
    try {
      const res = await api.runRemoteDiagnosticFix(check.fixId, check.fixPayload ?? '');
      onNotice(res.message);
      await onAfterFix();
      await onRefresh();
    } catch (err) {
      onNotice(`修复失败：${err instanceof Error ? err.message : String(err)}`);
    } finally {
      setBusyFix(null);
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
          <button className="btn" disabled={loading} onClick={() => void onRefresh()}>
            <RefreshCw size={13} className={loading ? 'spin' : ''} />
            {loading ? '检查中…' : '重新检查'}
          </button>
          {onClose && (
            <button className="btn" onClick={onClose}>
              收起
            </button>
          )}
        </div>
      </div>

      {checks.length === 0 ? (
        <div className="muted" style={{ fontSize: 12.5, padding: '8px 0' }}>
          {loading ? '正在探测本机服务、端口、防火墙与安全软件状态…' : '暂无体检结果，点击右上角「重新检查」'}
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
                {c.guide && (
                  <div style={{ fontSize: 12, color: '#f5b947', marginTop: 4 }}>
                    处理建议：{c.guide}
                  </div>
                )}
              </div>

              {c.fixId && (
                <button
                  className={`btn ${c.status === 'fail' ? 'primary' : ''}`}
                  disabled={busyFix === c.id}
                  onClick={() => void handleFix(c)}
                >
                  {c.fixId === 'copy_trust_paths' ? <Copy size={13} /> : <ShieldAlert size={13} />}
                  {busyFix === c.id ? '处理中…' : c.fixLabel || '一键处理'}
                </button>
              )}
            </div>
          ))}
        </div>
      )}

      {trustPaths.length > 0 && (
        <div
          style={{
            marginTop: 12,
            padding: '10px 12px',
            borderRadius: 10,
            background: 'rgba(10, 16, 24, 0.6)',
            border: '1px solid var(--border-subtle)',
          }}
        >
          <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', marginBottom: 6 }}>
            <span style={{ fontSize: 12.5, fontWeight: 600 }}>安全软件白名单路径（若被拦截/重启失效请全部放行）</span>
            <button
              className="btn"
              style={{ padding: '4px 10px', fontSize: 12 }}
              onClick={() => {
                void navigator.clipboard.writeText(trustPaths.join('\n'));
                setCopiedTrust(true);
                onNotice('已复制全部白名单路径');
                window.setTimeout(() => setCopiedTrust(false), 1800);
              }}
            >
              {copiedTrust ? <Check size={12} /> : <Copy size={12} />}
              {copiedTrust ? '已复制' : '复制全部'}
            </button>
          </div>
          <div className="mono muted" style={{ fontSize: 11.5, lineHeight: 1.6, wordBreak: 'break-all' }}>
            {trustPaths.map((p) => (
              <div key={p}>{p}</div>
            ))}
          </div>
        </div>
      )}
    </section>
  );
}
