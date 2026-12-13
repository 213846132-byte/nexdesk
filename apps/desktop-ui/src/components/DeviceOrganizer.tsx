import React, { useState } from 'react';

interface Device { deviceId: string; name: string; hostname: string }
interface Label { group: string; note: string }

function readLabels(scope: string): Record<string, Label> {
  try {
    const raw = JSON.parse(localStorage.getItem(scope) || '{}');
    return Object.fromEntries(Object.entries(raw).filter(([, value]) => {
      const label = value as Label | null;
      return typeof label?.group === 'string' && typeof label?.note === 'string';
    })) as Record<string, Label>;
  } catch { return {}; }
}

export function useDeviceOrganizer(scope: string, devices: Device[]) {
  const [filter, setFilter] = useState('');
  const [group, setGroup] = useState('');
  const [editing, setEditing] = useState(false);
  const [selection, setSelection] = useState<string[]>([]);
  const [target, setTarget] = useState('');
  const [warning, setWarning] = useState('');
  const [state, setState] = useState(() => ({scope, labels: readLabels(scope)}));
  if (state.scope !== scope) {
    setState({scope, labels: readLabels(scope)});
    setSelection([]); setTarget(''); setFilter(''); setGroup(''); setEditing(false); setWarning('');
  }
  const labels = state.labels;
  function save(next: Record<string, Label>) {
    setState({scope, labels: next});
    try { localStorage.setItem(scope, JSON.stringify(next)); setWarning(''); }
    catch { setWarning('设置无法保存到本机，关闭窗口后会丢失。'); }
  }
  const label = (id: string): Label => Object.hasOwn(labels, id) ? labels[id] : {group: '', note: ''};
  const groups = Array.from(new Set(devices.map(d => label(d.deviceId).group).filter(Boolean))).sort();
  function matches(d: Device) {
    const info = label(d.deviceId);
    return (!group || group === info.group) &&
      [d.name, d.hostname, d.deviceId, info.note, info.group].join(' ').toLowerCase().includes(filter.trim().toLowerCase());
  }
  const visible = devices.filter(matches).map(d => d.deviceId);
  const selected = visible.filter(id => selection.includes(id));
  function assign() {
    const next = {...labels};
    for (const id of selected) next[id] = {...label(id), group: target.trim()};
    save(next);
    setGroup(''); setTarget(''); setSelection([]);
  }
  const toolbar = <section className="panel">
    <div className="inline-form" style={{flexWrap: 'wrap'}}>
      <strong>我的设备</strong>
      <input className="input" aria-label="搜索设备" placeholder="搜索名称、备注或设备 ID" value={filter} onChange={e => setFilter(e.target.value)} />
      <select className="select" aria-label="筛选分组" value={group} onChange={e => setGroup(e.target.value)}>
        <option value="">全部分组</option>
        {groups.map(g => <option key={g}>{g}</option>)}
      </select>
      <button className="btn" onClick={() => { setEditing(!editing); setSelection([]); }}>{editing ? '完成' : '管理设备'}</button>
    </div>
    {editing && <div className="inline-form" style={{marginTop: 10, flexWrap: 'wrap'}}>
      <button className="btn" onClick={() => setSelection(selected.length === visible.length ? [] : visible)}>
        {selected.length === visible.length ? '取消全选' : '全选当前结果'}
      </button>
      <input className="input" value={target} maxLength={40} onChange={e => setTarget(e.target.value)} placeholder="新分组名，留空则移出原组" />
      <button className="btn primary" disabled={!selected.length} onClick={assign}>{target.trim() ? '移入分组' : '移出分组'} · {selected.length}</button>
      <span className="muted">分组和备注仅保存在本机</span>
    </div>}
    {warning && <div role="alert">{warning}</div>}
    {!visible.length && devices.length > 0 && <div className="muted">没有匹配的设备</div>}
  </section>;
  function card(d: Device) {
    const id = d.deviceId;
    const info = label(id);
    return <div className="badge-row">
      {editing && <input type="checkbox" aria-label={'选择 ' + d.name} checked={selection.includes(id)}
        onChange={e => setSelection(e.target.checked ? [...selection, id] : selection.filter(key => key !== id))} />}
      {info.group && <span className="pill">{info.group}</span>}
      {editing ? <input className="input" value={info.note} maxLength={80} placeholder="添加备注"
        onChange={e => save({...labels, [id]: {...info, note: e.target.value}})} /> : info.note && <span>{info.note}</span>}
      <span className="muted mono" title={id}>{id.slice(-6)}</span>
    </div>;
  }
  return {toolbar, card, matches};
}
