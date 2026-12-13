import {setTimeout as delay} from 'node:timers/promises';
import {randomUUID} from 'node:crypto';
import type WebSocket from 'ws';
import type {ActiveSession} from './client.js';

type Method = 'net.ping' | 'net.probe';
type Sample = {roundTripMs: number; agentMs?: number};
const sampleCount = 7;
const timeoutMs = 2500;

function round(ms: number) { return Math.round(ms*10)/10; }

export function summarizeTimes(times: number[], attempts: number) {
  const valid = times.filter(n => Number.isFinite(n) && n >= 0).sort((a,b) => a-b);
  const mid = Math.floor(valid.length / 2);
  const median = valid.length % 2 ? valid[mid] : (valid[mid - 1]! + valid[mid]!)/2;
  return {attempts, received:valid.length, medianMs:valid.length ? round(median!) : null,
    maxMs:valid.length ? round(valid.at(-1)!) : null};
}

// Uses the current authenticated socket only. No caller-supplied URLs, addresses or credentials.
function signalEcho(socket: WebSocket, signal: AbortSignal): Promise<number | undefined> {
  return new Promise(resolve => {
    if (signal.aborted || socket.readyState !== 1) return resolve(undefined);
    const id = randomUUID();
    const started = performance.now();
    const timer = setTimeout(stop, timeoutMs);
    function finish(value?: number) {
      clearTimeout(timer);
      socket.off('pong', pong);
      socket.off('close',stop);
      signal.removeEventListener('abort',stop);
      resolve(value);
    }
    function stop() { finish(); }
    function pong(payload: Buffer) { if (payload.toString() === id) finish(performance.now() - started); }
    signal.addEventListener('abort',stop,{once:true});
    socket.on('pong',pong);
    socket.once('close',stop);
    try { socket.ping(id); } catch { stop(); }
  });
}

export async function measureLatency(
  socket: WebSocket, peer: ActiveSession | undefined, valid: () => boolean,
  rpc: (method: Method, timeout: number) => Promise<Sample>,
  signal: AbortSignal,
) {
  const route = peer?.transport;
  let method: Method = 'net.ping';
  const signalTimes: number[] = [], remoteTimes: number[] = [], agentTimes: number[] = [];
  let rounds = 0, remoteAttempts = 0;
  let unavailable: 'scope' | 'unsupported' | 'failed' | undefined;
  if (peer && !peer.grantedScopes.includes('view_screen')) unavailable = 'scope';
  const started = performance.now();
  function check() {
    if (signal.aborted || !valid() || peer?.transport !== route) throw Error('测量期间连接已变化，请重新测量');
  }
  async function remote() {
    if (!peer || unavailable) return;
    remoteAttempts++;
    try {
      const sample = await rpc(method, timeoutMs);
      remoteTimes.push(sample.roundTripMs);
      if (typeof sample.agentMs === 'number' && Number.isFinite(sample.agentMs) &&
          sample.agentMs >= 0 && sample.agentMs <= sample.roundTripMs + 2) agentTimes.push(sample.agentMs);
    } catch (error) {
      const code = (error as {code?: string})?.code;
      if (['METHOD_NOT_ALLOWED','unknown_method','UNKNOWN_METHOD','UNSUPPORTED_METHOD'].includes(code ?? '')) {
        if (method === 'net.ping' && !remoteTimes.length) {
          // Legacy hosts only know net.probe. Its result never leaves the client, only duration does.
          method='net.probe';
          remoteAttempts--;
          check();
          return await remote();
        }
        unavailable = 'unsupported';
      } else if (code === 'scope_denied' || code === 'FORBIDDEN') unavailable = 'scope';
      else if (code !== 'TIMEOUT') unavailable = 'failed';
    }
  }
  while (rounds < sampleCount && performance.now() - started < 12000) {
    check();
    const [echo] = await Promise.all([signalEcho(socket, signal), remote()]);
    check();
    rounds++;
    if (echo !== undefined) signalTimes.push(echo);
    if (rounds < sampleCount) await delay(160,undefined,{signal});
  }
  check();
  return {measuredAt:Date.now(),timeoutMs,signaling:summarizeTimes(signalTimes,rounds),
    ...(peer ? {route, method, unavailable, remote:summarizeTimes(remoteTimes,remoteAttempts),
      ...(agentTimes.length ? {processing:summarizeTimes(agentTimes,remoteTimes.length)} : {})} : {})};
}
