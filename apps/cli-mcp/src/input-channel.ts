import WebSocket from 'ws';
import type { ActiveSession, NexDeskClient } from './client.js';
import { isDesktopInputEvent, type RpcMethodMap } from '@nexdesk/protocol';

const WINDOW = 48;
const ACTOR = 'human:desktop-ui';
const TIMEOUT = 5000;
const methods = ['input.state', 'input.scroll', 'input.type', 'input.hotkey'] as const;
type InputMethod = typeof methods[number];

export function acceptsInput(client: NexDeskClient, session?: ActiveSession): session is ActiveSession {
  return client.connected && !!session &&
    ['relay', 'direct-tcp', 'direct-lan', 'direct-ipv6', 'direct-mesh', 'direct-rtc'].includes(session.transport) && session.device.platform === 'win32'
    && session.grantedScopes.includes('input_control') && client.getSession(session.sessionId) === session;
}

// Keep writes on one ordered route for the lifetime of the channel. Never await
// between validating the route and rpc(): dispatch() enqueues the frame before
// returning its promise.
export class InputChannel {
  draining?: Promise<void>;

  constructor(ws: WebSocket, client: NexDeskClient, session: ActiveSession, done: () => void) {
    const id = session.sessionId;
    const route = session.transport;
    const pending = new Set<Promise<unknown>>();
    let sequence = 0;
    let lastDown = 0;
    let releasePending = 0;
    let stopped = false;
    const release = async (): Promise<boolean> => {
      if (!lastDown) return true;
      if (!acceptsInput(client, session)) return false;
      const result = await client.rpc(id, 'input.state', { events: [{ kind: 'release' }] }, ACTOR, TIMEOUT).catch(() => null);
      if (result?.ok === true) {
        lastDown = 0;
        return true;
      }
      return false;
    };
    const ensureReleased = async () => {
      for (const waitMs of [0, 250, 500]) {
        if (!lastDown || client.getSession(id) !== session) return;
        if (waitMs > 0) {
          await new Promise<void>(resolve => {
            const timer = setTimeout(finish, waitMs);
            const offRetryRoute = client.on('transportChanged', info => { if (info.sessionId === id) finish(); });
            const offRetryClose = client.on('sessionClosed', info => { if (info.sessionId === id) finish(); });
            function finish() {
              clearTimeout(timer);
              offRetryRoute();
              offRetryClose();
              resolve();
            }
          });
          if (!lastDown || client.getSession(id) !== session) return;
        }
        if (await release()) return;
      }
    };
    const stop = (reason: string) => {
      if (stopped) return;
      stopped = true;
      offRoute();
      offSession();
      const settled = Promise.allSettled(pending);
      // On the original route, release immediately behind all accepted writes.
      // Across a transport change, first fence off outstanding writes.
      const immediate = session.transport === route && lastDown > releasePending ? release() : undefined;
      // A browser close can precede failure of an already queued release.
      this.draining = Promise.all([settled, immediate]).then(ensureReleased).then(done);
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
      if (binary || route !== session.transport || !acceptsInput(client, session) || ws.readyState !== WebSocket.OPEN) return stop('Input unavailable');
      try {
        const { seq, method, params } = JSON.parse(data.toString()) as {
          seq: number; method: InputMethod; params: RpcMethodMap[InputMethod]['params'];
        };
        if (seq !== sequence + 1 || !methods.includes(method) || !params || typeof params !== 'object') {
          return stop('Invalid input');
        }
        const events = 'events' in params ? params.events : undefined;
        if (method === 'input.state' && (!Array.isArray(events) || !events.length || events.length > 128 ||
          !events.every(isDesktopInputEvent))) {
          return stop('Invalid input batch');
        }
        const releasing = method === 'input.state' && events?.length === 1 && events[0]?.kind === 'release';
        if (pending.size >= WINDOW + (releasing ? 1 : 0) || ws.bufferedAmount > 256 * 1024) {
          return stop('Input overloaded');
        }
        if (method === 'input.state' && events?.some(e => (e.kind === 'button' || e.kind === 'key') && e.down)) lastDown = seq;
        if (releasing) releasePending = seq;
        sequence = seq;
        const response = client.rpc(id, method, params, ACTOR, TIMEOUT);
        pending.add(response);
        void response.then(result => {
          pending.delete(response);
          if (releasing && result?.ok === true && lastDown < seq) lastDown = 0;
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
