import { useEffect, useState } from 'react';
import type { GatewayApi } from '../api';

// Only mirror changes made after opt-in. Never send pre-existing clipboard contents.
export function ClipboardSync({api, id, onNotice}: {
  api: GatewayApi; id: string; onNotice: (text: string) => void;
}) {
  const [enabled, setEnabled] = useState(false);
  useEffect(() => {
    if (!enabled) return;
    let cancelled = false;
    let timer: number | undefined;
    let local: string | undefined;
    let remote: string | undefined;
    const active = () => !cancelled && document.hasFocus() && !document.hidden;
    const pause = () => { cancelled = true; setEnabled(false); };
    async function tick() {
      if (!active()) return pause();
      try {
        const here = await navigator.clipboard.readText();
        if (!active()) return;
        const there = (await api.rpc(id, 'clipboard.get', {})).text;
        if (!active()) return;
        const push = local !== undefined && here !== local;
        const pull = remote !== undefined && there !== remote;
        if (here !== there && (push || pull)) {
          if (push && pull) throw Error('两端同时复制，请手动选择推送或拉取');
          const value = push ? here : there;
          if (value.length > 65536) throw Error('自动同步只接受 64K 字符以内的文本');
          if (value && push) await api.rpc(id, 'clipboard.set', {text: value});
          if (value && pull) {
            if (await navigator.clipboard.readText() !== here || !active()) throw Error('本机剪贴板已变化');
            await navigator.clipboard.writeText(value);
          }
          local = value || here;
          remote = value || there;
        } else {
          local = here;
          remote = there;
        }
        if (active()) timer = window.setTimeout(tick, 700);
      } catch (error) {
        if (cancelled) return;
        pause();
        onNotice('剪贴板同步已暂停，' + (error instanceof Error ? error.message : String(error)));
      }
    }
    window.addEventListener('blur', pause);
    void tick();
    return () => {
      cancelled = true;
      window.clearTimeout(timer);
      window.removeEventListener('blur', pause);
    };
  }, [enabled, api, id, onNotice]);
  return <label className="muted" style={{display: 'flex', alignItems: 'center', gap: 6, marginBottom: 8}}>
    <input type="checkbox" checked={enabled} onChange={e => setEnabled(e.target.checked)} />
    双向同步新复制的文本（切换设备或离开窗口即停止，请勿复制密码）
  </label>;
}
