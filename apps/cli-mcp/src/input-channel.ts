import WebSocket from 'ws';
import type { ActiveSession, NexDeskClient } from './client.js';
import type { RpcMethodMap } from '@nexdesk/protocol';

const WINDOW = 48;
const ACTOR = 'human:desktop-ui';
const TIMEOUT = 5000;
const methods = ['input.state', 'input.scroll', 'input.type', 'input.hotkey'] as const;
type InputMethod = typeof methods[number];

export function acceptsInput(client: NexDeskClient, session?: ActiveSession): session is ActiveSession {
  return client.connected && session?.transport === 'relay' && session.device.platform === 'win32'
    && session.grantedScopes.includes('input_control') && client.getSession(session.sessionId) === session;
}

// The browser and the signaling relay each have one FIFO WebSocket. Never await
// between validating the route and rpc(): dispatch() enqueues the frame before
// returning its promise. Direct/RTC can silently switch sockets, so stay serial there.
export class InputChannel {
  draining?: Promise<void>;

  constructor(ws: WebSocket, client: NexDeskClient, session: ActiveSession, done: () => void) {
    const id = session.sessionId;
    const pending = new Set<Promise<unknown>>();
    let sequence = 0;
    let touched = false;
    let stopped = false;
    const release = async () => {
      if (touched && client.connected && client.getSession(id) === session && session.grantedScopes.includes('input_control')) {
        await client.rpc(id, 'input.state', { events: [{ kind: 'release' }] }, ACTOR, TIMEOUT).catch(() => {});
      }
    };
    const stop = (reason: string) => {
      if (stopped) return;
      stopped = true;
      offRoute();
      offSession();
      const settled = Promise.allSettled(pending);
      // On the original relay, release immediately behind all accepted writes.
      // Across a transport change, first fence off outstanding relay writes.
      const cleanup = session.transport === 'relay' ? release() : settled.then(release);
      this.draining = Promise.all([settled, cleanup]).then(done);
      if (ws.readyState === WebSocket.OPEN) ws.close(1008, reason);
    };
    const offRoute = client.on('transportChanged', info => {
      if (info.sessionId === id) stop('Input route changed');
    });
    const offSession = client.on('sessionClosed', info => {
      if (info.sessionId === id) stop('Session closed');
    });
    ws.once('close', () => stop('Input closed'));
    ws.on('error', () => { stop('Input error'); ws.terminate(); });
    ws.on('message', (data, binary) => {
      if (stopped) return;
      if (binary || !acceptsInput(client, session) || ws.readyState !== WebSocket.OPEN) return stop('Input unavailable');
      try {
        const { seq, method, params } = JSON.parse(data.toString()) as {
          seq: number; method: InputMethod; params: RpcMethodMap[InputMethod]['params'];
        };
        if (seq !== sequence + 1 || !methods.includes(method) || !params || typeof params !== 'object') {
          return stop('Invalid input');
        }
        const events = 'events' in params ? params.events : undefined;
        if (method === 'input.state' && (!Array.isArray(events) || !events.length || events.length > 128)) {
          return stop('Invalid input batch');
        }
        const releasing = method === 'input.state' && events?.length === 1 && events[0]?.kind === 'release';
        if (pending.size >= WINDOW + (releasing ? 1 : 0) || ws.bufferedAmount > 256 * 1024) {
          return stop('Input overloaded');
        }
        if (method === 'input.state' && events?.some(e => e.kind === 'button' || e.kind === 'key')) touched = true;
        // The release itself is already queued on this FIFO. A normal Canvas
        // teardown closes the socket immediately, often before its reply.
        if (releasing) touched = false;
        sequence = seq;
        const response = client.rpc(id, method, params, ACTOR, TIMEOUT);
        pending.add(response);
        void response.then(result => {
          pending.delete(response);
          if (!result?.ok) return stop('Input rejected');
          if (!stopped && ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify({ type: 'input.ack', seq }));
        }, () => {
          pending.delete(response);
          stop('Input RPC failed');
        });
      } catch { stop('Malformed input'); }
    });
    ws.send(JSON.stringify({ type: 'input.ready', window: WINDOW }));
  }
}
