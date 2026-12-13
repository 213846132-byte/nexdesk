import { createHash, createHmac, timingSafeEqual } from 'node:crypto';
import { createServer } from 'node:http';
import type { AddressInfo } from 'node:net';

import WebSocket, { WebSocketServer } from 'ws';

import { DIRECT_HEARTBEAT, watchLiveness, type RpcRequestFrame, type WireMessage } from '@nexdesk/protocol';

export type DirectGrant = Extract<WireMessage, { type: 'session.direct_grant' }>;

interface Authorization {
  sessionId: string;
  controllerId: string;
  controllerLabel: string;
  grantedScopes: DirectGrant['grantedScopes'];
  tokenHash: Buffer;
  expiresAt: number;
  expiryTimer?: NodeJS.Timeout;
  sockets: Set<WebSocket>;
}

type HandleRpc = (
  frame: RpcRequestFrame,
  grant: Pick<Authorization, 'controllerId' | 'controllerLabel' | 'grantedScopes'>,
) => Promise<object>;

const AUTH_TIMEOUT_MS = 5_000;
const MAX_TIMER_DELAY_MS = 2 ** 31 - 1;
const MAX_PAYLOAD_BYTES = 16 * 1024 * 1024;

function hashToken(value: string): Buffer {
  return createHash('sha256').update(value, 'utf8').digest();
}

function readFrame(text: string): Record<string, unknown> | undefined {
  try {
    const parsed: unknown = JSON.parse(text);
    return parsed && typeof parsed === 'object' && !Array.isArray(parsed)
      ? parsed as Record<string, unknown>
      : undefined;
  } catch {
    return undefined;
  }
}

export class DirectServer {
  private readonly grants = new Map<string, Authorization>();
  private readonly sockets = new WebSocketServer({ noServer: true, maxPayload: MAX_PAYLOAD_BYTES });
  private readonly server = createServer((_request, response) => {
    response.writeHead(404).end();
  });
  private readonly videoNeedsKeyframe = new WeakSet<WebSocket>();
  private ipv4Only = false;

  private constructor(private readonly handleRpc: HandleRpc) {
    this.server.on('upgrade', (request, socket, head) => {
      const pathname = request.url?.split('?')[0];
      // Phase 1 published a pathless directControlUrl.
      if (pathname !== '/direct' && pathname !== '/') {
        socket.end('HTTP/1.1 404 Not Found\r\nConnection: close\r\n\r\n');
        return;
      }
      this.sockets.handleUpgrade(request, socket, head, (client) => this.accept(client));
    });
  }

  static async start(port: number, handleRpc: HandleRpc): Promise<DirectServer> {
    const listener = new DirectServer(handleRpc);
    try {
      await listener.bind(port, '::');
    } catch (ipv6Error) {
      const code = (ipv6Error as NodeJS.ErrnoException).code;
      if (code !== 'EAFNOSUPPORT' && code !== 'EADDRNOTAVAIL' && code !== 'EPROTONOSUPPORT') {
        throw ipv6Error;
      }
      await listener.bind(port, '0.0.0.0');
      listener.ipv4Only = true;
    }
    listener.server.on('error', (error) => {
      console.warn(`[agent] 直连监听错误: ${error.message}`);
    });
    return listener;
  }

  get port(): number {
    return (this.server.address() as AddressInfo | null)?.port ?? -1;
  }

  get supportsIpv6(): boolean {
    return !this.ipv4Only;
  }

  grant(frame: DirectGrant): void {
    if (!frame.sessionId || !frame.controllerId || !frame.directToken ||
        !Number.isFinite(frame.expiresAt) || frame.expiresAt <= Date.now()) {
      return;
    }
    this.revoke(frame.sessionId);
    const grant: Authorization = {
      sessionId: frame.sessionId,
      controllerId: frame.controllerId,
      controllerLabel: frame.controllerLabel,
      grantedScopes: [...frame.grantedScopes],
      tokenHash: hashToken(frame.directToken),
      expiresAt: frame.expiresAt,
      sockets: new Set(),
    };
    this.grants.set(frame.sessionId, grant);
    this.scheduleExpiry(grant);
  }

  /** Returns true when direct transport owns delivery, including dropped frames. */
  sendBinary(sessionId: string, packet: Buffer): boolean {
    const grant = this.grants.get(sessionId);
    if (!grant || grant.expiresAt <= Date.now()) return false;
    let direct = false;
    const keyFrame = (packet[4]! & 1) !== 0;
    for (const socket of grant.sockets) {
      if (socket.readyState !== WebSocket.OPEN) continue;
      direct = true;
      if (socket.bufferedAmount >= (keyFrame ? 4 : 2) * 1024 * 1024) {
        this.videoNeedsKeyframe.add(socket);
        continue;
      }
      if (!keyFrame && this.videoNeedsKeyframe.has(socket)) continue;
      socket.send(packet);
      this.videoNeedsKeyframe.delete(socket);
    }
    return direct;
  }

  revoke(sessionId: string): void {
    const grant = this.grants.get(sessionId);
    if (!grant) {
      return;
    }
    this.grants.delete(sessionId);
    clearTimeout(grant.expiryTimer);
    grant.tokenHash.fill(0);
    for (const socket of grant.sockets) {
      socket.terminate();
    }
    grant.sockets.clear();
  }

  revokeAll(): string[] {
    const sessionIds = [...this.grants.keys()];
    for (const sessionId of sessionIds) {
      this.revoke(sessionId);
    }
    return sessionIds;
  }

  async stop(): Promise<void> {
    this.revokeAll();
    for (const socket of this.sockets.clients) {
      socket.terminate();
    }
    await Promise.all([
      new Promise<void>((resolve) => this.sockets.close(() => resolve())),
      new Promise<void>((resolve) => {
        this.server.close(() => resolve());
        this.server.closeAllConnections();
      }),
    ]);
  }

  private bind(port: number, host: string): Promise<void> {
    return new Promise((resolve, reject) => {
      const onError = (error: Error): void => {
        this.server.off('listening', onListening);
        reject(error);
      };
      const onListening = (): void => {
        this.server.off('error', onError);
        resolve();
      };
      this.server.once('error', onError);
      this.server.once('listening', onListening);
      try {
        this.server.listen({ port, host, ipv6Only: false });
      } catch (error) {
        this.server.off('error', onError);
        this.server.off('listening', onListening);
        reject(error);
      }
    });
  }

  private scheduleExpiry(grant: Authorization): void {
    const remaining = grant.expiresAt - Date.now();
    if (remaining <= 0) {
      this.revoke(grant.sessionId);
      return;
    }
    grant.expiryTimer = setTimeout(
      () => this.scheduleExpiry(grant),
      Math.min(remaining, MAX_TIMER_DELAY_MS),
    );
    grant.expiryTimer.unref();
  }

  private accept(socket: WebSocket): void {
    let grant: Authorization | undefined;
    const authTimeout = setTimeout(() => socket.terminate(), AUTH_TIMEOUT_MS);
    authTimeout.unref();

    socket.on('error', () => socket.terminate());
    socket.once('close', () => {
      clearTimeout(authTimeout);
      grant?.sockets.delete(socket);
    });

    socket.on('message', (data, binary) => {
      if (socket.readyState !== WebSocket.OPEN) {
        return;
      }
      const frame = binary ? undefined : readFrame(data.toString());
      if (!grant) {
        const sessionId = typeof frame?.sessionId === 'string' ? frame.sessionId : '';
        const candidate = this.grants.get(sessionId);
        if (frame?.type === 'direct.measure') {
          if (!candidate || candidate.expiresAt <= Date.now() || typeof frame.nonce !== 'string' ||
              !/^[a-f0-9-]{36}$/.test(frame.nonce) || typeof frame.proof !== 'string' || !/^[a-f0-9]{64}$/.test(frame.proof)) {
            socket.close(1008); return;
          }
          const proof = (side: string) => createHmac('sha256', candidate.tokenHash)
            .update(side + ':' + sessionId + ':' + frame.nonce).digest('hex');
          if (!timingSafeEqual(Buffer.from(frame.proof), Buffer.from(proof('request')))) { socket.close(1008); return; }
          const reply = Buffer.alloc(65536);
          reply.write(proof('response'), 0, 'ascii');
          socket.send(reply);
          socket.close();
          return;
        }
        if (
          frame?.type !== 'direct.auth' ||
          typeof frame.directToken !== 'string' ||
          !candidate ||
          candidate.expiresAt <= Date.now() ||
          candidate.controllerId !== frame.controllerId ||
          !timingSafeEqual(candidate.tokenHash, hashToken(frame.directToken))
        ) {
          socket.send(JSON.stringify({
            type: 'direct.authed',
            sessionId,
            ok: false,
            message: '直连授权无效或已过期',
          } satisfies WireMessage));
          socket.close(1008);
          return;
        }

        grant = candidate;
        grant.sockets.add(socket);
        watchLiveness(socket, DIRECT_HEARTBEAT);
        this.videoNeedsKeyframe.add(socket);
        clearTimeout(authTimeout);
        socket.send(JSON.stringify({ type: 'direct.authed', sessionId, ok: true } satisfies WireMessage));
        return;
      }

      if (grant.expiresAt <= Date.now()) {
        this.revoke(grant.sessionId);
        return;
      }
      if (
        frame?.type !== 'rpc.request' ||
        frame.sessionId !== grant.sessionId ||
        typeof frame.requestId !== 'string' || !frame.requestId ||
        typeof frame.actor !== 'string' || !frame.actor.trim() ||
        typeof frame.method !== 'string'
      ) {
        socket.close(1008, 'Invalid direct RPC request');
        return;
      }
      const authorized = grant;
      void this.handleRpc(frame as unknown as RpcRequestFrame, authorized)
        .then((response) => {
          if (socket.readyState === WebSocket.OPEN && this.grants.get(authorized.sessionId) === authorized) {
            socket.send(JSON.stringify(response));
          }
        })
        .catch(() => socket.terminate());
    });
  }
}
