/** The WebSocket implementation echoes ping payloads even when the desktop is idle.
 * A successful write alone says nothing about whether the peer can still reply. */
interface LivenessSocket {
  readonly readyState: number;
  ping(data: string): void;
  terminate(): void;
  on(event: 'pong', callback: (data: Buffer) => void): unknown;
  once(event: 'close', callback: () => void): unknown;
  off(event: 'pong', callback: (data: Buffer) => void): unknown;
  off(event: 'close', callback: () => void): unknown;
}

// A lost direct route has an already authenticated relay standing by. The
// signaling socket is the session authority, so give it a wider grace period.
export const DIRECT_HEARTBEAT = {intervalMs: 1250, maxMissed: 3} as const;

export function watchLiveness(socket: LivenessSocket, options: {
  onTimeout?: () => void;
  intervalMs?: number;
  maxMissed?: number;
} = {}): () => void {
  const interval = options.intervalMs ?? 4000;
  const limit = options.maxMissed ?? 3;
  let sent = 0;
  let confirmed = 0;
  let stopped = false;
  function pong(payload: Buffer) {
    const match = /^nx:(\d{1,10})$/.exec(payload.toString('ascii'));
    if (!match) return;
    const seq = Number(match[1]);
    if (seq > confirmed && seq <= sent) confirmed = seq;
  }
  function stop() {
    if (stopped) return;
    stopped = true;
    clearInterval(timer);
    socket.off('pong', pong);
    socket.off('close', stop);
  }
  function expire() {
    stop();
    try { options.onTimeout?.(); } finally { socket.terminate(); }
  }
  const timer = setInterval(() => {
    if (stopped || socket.readyState !== 1) return stop();
    if (sent - confirmed >= limit) return expire();
    try { socket.ping('nx:' + ++sent); } catch { expire(); }
  }, interval);
  timer.unref();
  socket.on('pong', pong);
  socket.once('close', stop);
  return stop;
}
