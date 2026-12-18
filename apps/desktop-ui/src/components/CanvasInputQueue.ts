import type { DesktopInputEvent, RpcMethodMap } from '@nexdesk/protocol';
import type { GatewayApi } from '../api';

type Point = { x: number; y: number };
type CanvasInput = DesktopInputEvent
  | ({ kind: 'click'; button: 'left' | 'right' | 'middle' } & Point)
  | { kind: 'text'; text: string; sent?: () => void }
  | { kind: 'hotkey'; keys: string[]; sent?: () => void }
  | ({ kind: 'wheel'; deltaY: number; deltaX: number } & Partial<Point>);
type Method = 'input.state' | 'input.click' | 'input.move' | 'input.scroll' | 'input.type' | 'input.hotkey';
type Request = { [K in Method]: { method: K; params: RpcMethodMap[K]['params']; sent?: () => void } }[Method];

function isState(event: CanvasInput): event is DesktopInputEvent {
  return event.kind !== 'click' && event.kind !== 'wheel' && event.kind !== 'text' && event.kind !== 'hotkey';
}

// Only the negotiated input socket gets a window. HTTP always waits for the
// preceding reply. No pending or queued write survives a socket failure.
export class CanvasInputQueue {
  private events: CanvasInput[] = [];
  private scheduled?: ReturnType<typeof setTimeout>;
  private touched = false;
  private http?: Promise<void>;
  private socket?: WebSocket;
  private limit = 0;
  private sequence = 0;
  private pending = new Map<number, { timer: ReturnType<typeof setTimeout>; sent?: () => void }>();

  constructor(private api: GatewayApi, private id: string, readonly modern: boolean,
    private failed: (error: unknown) => void) {}

  connect(): Promise<void> {
    return new Promise(resolve => {
      let ws: WebSocket;
      try { ws = this.api.openInput(this.id); }
      catch { resolve(); return; }
      this.socket = ws;
      const timeout = setTimeout(() => this.disconnect(), 1800);
      const ready = () => { clearTimeout(timeout); this.finishHandshake = undefined; resolve(); };
      ws.onclose = ws.onerror = () => this.disconnect();
      ws.onmessage = ({ data }) => {
        try {
          const msg = JSON.parse(data);
          if (!this.limit && msg.type === 'input.ready' && Number.isInteger(msg.window) && msg.window > 0) {
            this.limit = Math.min(48, msg.window);
            ready();
            return;
          }
          const ack = this.pending.get(msg.seq);
          if (!ack || msg.type !== 'input.ack') return this.disconnect();
          clearTimeout(ack.timer);
          this.pending.delete(msg.seq);
          ack.sent?.();
          this.drain();
        } catch { this.disconnect(); }
      };
      this.finishHandshake = ready;
    });
  }

  private finishHandshake?: () => void;

  private disconnect(notify = true) {
    const ws = this.socket;
    if (!ws) return;
    this.socket = undefined;
    this.finishHandshake?.();
    ws.onclose = ws.onerror = ws.onmessage = null;
    ws.close();
    for (const item of this.pending.values()) clearTimeout(item.timer);
    this.pending.clear();
    if (!this.limit) return; // Old gateway or negotiation failure, no writes yet.
    this.limit = 0;
    this.touched = false; // Gateway owns the final release, including abrupt disconnect.
    this.clear();
    if (notify) this.failed(new Error('输入通道中断，已切换到串行输入，未重发未确认的操作'));
  }

  push(event: CanvasInput) {
    const last = this.events.at(-1);
    if (event.kind === 'move_rel') {
      if (!event.dx && !event.dy) return;
      if (last?.kind === 'move_rel' && Math.abs(last.dx + event.dx) <= 4096 && Math.abs(last.dy + event.dy) <= 4096) {
        last.dx += event.dx;
        last.dy += event.dy;
        if (!last.dx && !last.dy) this.events.pop();
        return;
      }
    }
    if (event.kind === 'move' && last?.kind === 'move') this.events[this.events.length - 1] = event;
    else if (event.kind === 'keepalive' && (this.http || this.events.length)) return;
    else if (this.events.length >= 256) {
      this.release();
      this.failed(new Error('输入积压，已取消待发操作'));
      return;
    } else this.events.push(event);
    if (event.kind === 'move' || event.kind === 'move_rel') {
      this.scheduled ??= setTimeout(() => { this.scheduled = undefined; this.drain(); }, event.kind === 'move_rel' ? 8 : 16);
    } else {
      clearTimeout(this.scheduled);
      this.scheduled = undefined;
      this.drain();
    }
  }

  private clear() {
    clearTimeout(this.scheduled);
    this.scheduled = undefined;
    this.events = [];
  }

  release(force = false) {
    this.clear();
    if (force || this.touched) this.push({ kind: 'release' });
  }

  async close() {
    this.release();
    this.disconnect(false);
    while (this.http) await this.http;
  }

  private next(): Request {
    const event = this.events.shift()!;
    switch (event.kind) {
      case 'text': return { method: 'input.type', params: { text: event.text }, sent: event.sent };
      case 'hotkey': return { method: 'input.hotkey', params: { keys: event.keys }, sent: event.sent };
      case 'click': return { method: 'input.click', params: { x: event.x, y: event.y, button: event.button } };
      case 'wheel': return { method: 'input.scroll',
        params: { deltaX: event.deltaX, deltaY: event.deltaY, x: event.x, y: event.y } };
      default: {
        if (!this.modern && event.kind === 'move') return { method: 'input.move', params: { x: event.x, y: event.y } };
        const events: DesktopInputEvent[] = [event];
        while (event.kind !== 'release' && events.length < 128 && this.events[0] && isState(this.events[0])) {
          events.push(this.events.shift() as DesktopInputEvent);
        }
        for (const item of events) {
          if (item.kind === 'key' || item.kind === 'button') this.touched = true;
          if (item.kind === 'release') this.touched = false;
        }
        return { method: 'input.state', params: { events } };
      }
    }
  }

  private drain() {
    while (!this.http && !this.scheduled && this.events.length) {
      const ws = this.socket;
      if (ws && this.pending.size >= this.limit + (this.events[0].kind === 'release' ? 1 : 0)) return;
      const { method, params, sent } = this.next();
      if (ws) {
        if (ws.readyState !== WebSocket.OPEN || ws.bufferedAmount > 256 * 1024) return this.disconnect();
        const seq = ++this.sequence;
        const timer = setTimeout(() => this.disconnect(), 6500);
        this.pending.set(seq, { timer, sent });
        try { ws.send(JSON.stringify({ seq, method, params })); }
        catch { return this.disconnect(); }
      } else {
        this.http = this.api.rpc(this.id, method, params).then(sent, error => {
          this.release();
          this.failed(error);
        }).finally(() => {
          this.http = undefined;
          this.drain();
        });
      }
    }
  }
}
