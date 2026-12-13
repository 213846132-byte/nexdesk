import crypto from 'node:crypto';
import WebSocket from 'ws';

type Endpoint = {host: string; port: number; kind: string};
export type RouteSample = {rttMs: number; missed: number; mbps: number};
export const routeCost = ({rttMs, missed, mbps}: RouteSample) =>
  rttMs + missed * 120 + Math.min(200, 400 / Math.max(1, mbps));

function measure(address: string, sessionId: string, key: Buffer, signal: AbortSignal): Promise<RouteSample | undefined> {
  return new Promise(resolve => {
    if (signal.aborted) return resolve(undefined);
    let socket: WebSocket;
    try { socket = new WebSocket(address, {handshakeTimeout: 1000, perMessageDeflate: false, maxPayload: 70000}); }
    catch { return resolve(undefined); }
    const nonce = crypto.randomUUID();
    const proof = (side: string) => crypto.createHmac('sha256', key).update(side + ':' + sessionId + ':' + nonce).digest('hex');
    const sent: number[] = [];
    const rtts: number[] = [];
    let done = false;
    let started = 0;
    function finish(sample?: RouteSample) {
      if (done) return;
      done = true;
      signal.removeEventListener('abort', cancel);
      clearTimeout(timer);
      socket.terminate();
      resolve(sample);
    }
    const cancel = () => finish();
    const timer = setTimeout(cancel, 1200);
    signal.addEventListener('abort', cancel, {once: true});
    socket.on('error', cancel);
    socket.on('close', cancel);
    socket.on('open', () => {
      started = performance.now();
      for (let index = 0; index < 3; index++) {
        sent.push(performance.now());
        socket.ping(String(index));
      }
      socket.send(JSON.stringify({type:'direct.measure', sessionId, nonce, proof:proof('request')}));
    });
    socket.on('pong', payload => {
      const index = Number(payload.toString());
      if (sent[index] && !rtts[index]) rtts[index] = performance.now() - sent[index]!;
    });
    socket.on('message', (data, binary) => {
      if (!binary || !Buffer.isBuffer(data) || data.length !== 65536 || data.toString('ascii',0,64) !== proof('response')) return finish();
      const elapsed = performance.now() - started;
      const replies = rtts.filter(Number.isFinite);
      const rtt = replies.length ? Math.min(...replies) : elapsed;
      // A short burst estimates available throughput, not a line-speed measurement.
      finish({rttMs:Math.round(rtt), missed:3 - replies.length, mbps:Math.round(524.288 / Math.max(1, elapsed - rtt))});
    });
  });
}

// One machine can publish dozens of IPv6 addresses. Sample each network first,
// then rotate the rest on retries so a viable LAN/mesh path cannot starve.
export function routeBatch<T extends Endpoint>(candidates: T[], attempt: number): T[] {
  const groups = new Map<string, T[]>();
  const seen = new Set<string>();
  for (const endpoint of candidates) {
    const address = endpoint.host.toLowerCase() + ':' + endpoint.port;
    if (seen.has(address)) continue;
    seen.add(address);
    const group = groups.get(endpoint.kind) ?? [];
    group.push(endpoint);
    groups.set(endpoint.kind, group);
  }
  const result: T[] = [];
  for (let round = 0; result.length < Math.min(6, seen.size); round++) {
    for (const group of groups.values()) {
      if (round >= group.length) continue;
      result.push(group[(attempt + round) % group.length]!);
      if (result.length === 6) break;
    }
  }
  return result;
}

export async function measureRoutes<T extends Endpoint>(candidates: T[], sessionId: string, token: string, signal: AbortSignal, attempt = 0) {
  const key = crypto.createHash('sha256').update(token).digest();
  const routes = await Promise.all(routeBatch(candidates, attempt).map(async endpoint => {
    const host = endpoint.host.includes(':') ? '[' + endpoint.host + ']' : endpoint.host;
    const sample = await measure('ws://' + host + ':' + endpoint.port + '/direct', sessionId, key, signal);
    return {endpoint, sample, cost: sample ? routeCost(sample) : Infinity};
  }));
  return routes.filter(route => route.sample).sort((a,b) => a.cost - b.cost);
}
