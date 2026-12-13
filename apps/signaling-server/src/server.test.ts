import assert from 'node:assert/strict';
import { createHash, randomUUID } from 'node:crypto';
import { promises as fs } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import type { TestContext } from 'node:test';
import { WebSocket } from 'ws';
import { ALL_PERMISSION_SCOPES } from '@nexdesk/protocol';
import type {
  StreamCapabilities,
  TrustGrantPayload,
  WireMessage,
} from '@nexdesk/protocol';
import { createSignalingServer } from './server.js';
import type { SignalingServer, SignalingServerOptions } from './server.js';

const OWNER_TOKEN = 'test-owner-token-9f3a';

const STREAM_CAPS: StreamCapabilities = {
  apolloInstalled: true,
  apolloRunning: true,
  apolloPort: 47989,
  virtualDisplayAvailable: true,
  codecs: ['hevc', 'av1'],
  maxFps: 144,
  supports444: true,
  supportsHdr: true,
};

interface Harness {
  signaling: SignalingServer;
  httpUrl: string;
  wsUrl: string;
}

type JsonResponse = {
  status: number;
  headers: Headers;
  body: any;
};

interface Waiter {
  label: string;
  predicate: (message: any) => boolean;
  resolve: (message: any) => void;
  reject: (error: Error) => void;
  timer: ReturnType<typeof setTimeout>;
}

function delay(ms: number): Promise<void> {
  return new Promise((resolve) => {
    setTimeout(resolve, ms);
  });
}

async function getJson(url: string, token?: string): Promise<JsonResponse> {
  const response = await fetch(url, {
    headers: token ? { authorization: `Bearer ${token}` } : undefined,
  });
  return {
    status: response.status,
    headers: response.headers,
    body: await response.json(),
  };
}

async function startHarness(
  t: TestContext,
  options: Partial<SignalingServerOptions> = {},
): Promise<Harness> {
  const signaling = createSignalingServer({
    host: '127.0.0.1',
    port: 0,
    ownerToken: OWNER_TOKEN,
    logger: () => undefined,
    ...options,
  });
  const address = await signaling.start();
  t.after(async () => {
    await signaling.stop();
  });
  return {
    signaling,
    httpUrl: `http://127.0.0.1:${address.port}`,
    wsUrl: `ws://127.0.0.1:${address.port}/ws`,
  };
}

class TestClient {
  readonly ws: WebSocket;
  private readonly queue: any[] = [];
  private readonly waiters: Waiter[] = [];

  constructor(ws: WebSocket) {
    this.ws = ws;
    ws.on('message', (data, binary) => {
      let message: any;
      try {
        message = binary ? {binary: data} : JSON.parse(data.toString());
      } catch {
        message = { raw: data.toString() };
      }
      const waiterIndex = this.waiters.findIndex((waiter) => waiter.predicate(message));
      if (waiterIndex >= 0) {
        const [waiter] = this.waiters.splice(waiterIndex, 1);
        clearTimeout(waiter.timer);
        waiter.resolve(message);
        return;
      }
      this.queue.push(message);
    });
    ws.on('close', () => {
      for (const waiter of this.waiters.splice(0)) {
        clearTimeout(waiter.timer);
        waiter.reject(new Error(`socket closed while waiting for ${waiter.label}`));
      }
    });
    ws.on('error', () => {
      // Connection errors surface through the open/close promises and test timeouts.
    });
  }

  static async connect(url: string): Promise<TestClient> {
    const ws = new WebSocket(url);
    const client = new TestClient(ws);
    await new Promise<void>((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error('timed out opening WebSocket')), 3000);
      timer.unref?.();
      ws.once('open', () => {
        clearTimeout(timer);
        resolve();
      });
      ws.once('error', (error) => {
        clearTimeout(timer);
        reject(error);
      });
    });
    return client;
  }

  send(frame: Record<string, unknown> | WireMessage): void {
    this.ws.send(JSON.stringify(frame));
  }

  next(
    predicate: (message: any) => boolean = () => true,
    timeoutMs = 3000,
    label = 'signaling message',
  ): Promise<any> {
    const queueIndex = this.queue.findIndex(predicate);
    if (queueIndex >= 0) {
      return Promise.resolve(this.queue.splice(queueIndex, 1)[0]);
    }
    return new Promise((resolve, reject) => {
      const waiter: Waiter = {
        label,
        predicate,
        resolve,
        reject,
        timer: setTimeout(() => {
          const index = this.waiters.indexOf(waiter);
          if (index >= 0) {
            this.waiters.splice(index, 1);
          }
          reject(new Error(`timed out waiting for ${label}; queued: ${JSON.stringify(this.queue)}`));
        }, timeoutMs),
      };
      waiter.timer.unref?.();
      this.waiters.push(waiter);
    });
  }

  nextOfType(type: string, timeoutMs = 3000): Promise<any> {
    return this.next(
      (message) => message.type === type,
      timeoutMs,
      `message type "${type}"`,
    );
  }

  async expectSilence(
    predicate: (message: any) => boolean,
    waitMs = 150,
    label = 'unexpected message',
  ): Promise<void> {
    await delay(waitMs);
    const found = this.queue.find(predicate);
    assert.equal(found, undefined, `${label}: ${JSON.stringify(found)}`);
  }

  async waitForClose(timeoutMs = 3000): Promise<void> {
    if (this.ws.readyState === WebSocket.CLOSED) {
      return;
    }
    await new Promise<void>((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error('timed out waiting for socket close')), timeoutMs);
      timer.unref?.();
      this.ws.once('close', () => {
        clearTimeout(timer);
        resolve();
      });
    });
  }

  async close(): Promise<void> {
    if (this.ws.readyState === WebSocket.CLOSED) {
      return;
    }
    await new Promise<void>((resolve) => {
      let settled = false;
      const finish = (): void => {
        if (!settled) {
          settled = true;
          resolve();
        }
      };
      this.ws.once('close', finish);
      this.ws.close();
      const timer = setTimeout(() => {
        this.ws.terminate();
        finish();
      }, 500);
      timer.unref?.();
    });
  }
}

function ownedRegistration(overrides: Record<string, unknown> = {}): Record<string, unknown> {
  return {
    type: 'agent.register',
    deviceId: 'dev-owned-1',
    name: 'Studio PC',
    hostname: 'studio-pc',
    platform: 'win32',
    arch: 'x64',
    osVersion: 'Windows 11 24H2',
    mode: 'owned',
    ownerToken: OWNER_TOKEN,
    endpoints: [
      { kind: 'ipv4_lan', host: '192.168.1.20', port: 18791, priority: 20 },
      { kind: 'ipv6', host: '2001:db8::10', port: 18791, priority: 10 },
    ],
    stream: STREAM_CAPS,
    directControlPort: 18791,
    ...overrides,
  };
}

function assistRegistration(overrides: Record<string, unknown> = {}): Record<string, unknown> {
  return ownedRegistration({
    deviceId: 'dev-assist-1',
    name: 'QA Laptop',
    hostname: 'qa-laptop',
    mode: 'assist',
    ownerToken: undefined,
    endpoints: [{ kind: 'ipv6', host: '2001:db8::20', port: 18791, priority: 5 }],
    ...overrides,
  });
}

async function authController(
  client: TestClient,
  controllerId: string,
  label: string,
  ownerToken?: string,
): Promise<any> {
  client.send({
    type: 'controller.auth',
    controllerId,
    label,
    ...(ownerToken ? { ownerToken } : {}),
  });
  return client.nextOfType('controller.authed');
}

test('health is public while device and audit APIs require the owner token', async (t) => {
  const harness = await startHarness(t);

  const health = await getJson(`${harness.httpUrl}/health`);
  assert.equal(health.status, 200);
  assert.equal(health.body.ok, true);
  assert.equal(health.body.version, '0.1.0');
  assert.equal(health.body.agentsOnline, 0);
  assert.equal(health.body.activeSessions, 0);
  assert.equal(typeof health.body.uptimeSec, 'number');
  assert.equal(health.headers.get('access-control-allow-origin'), '*');

  const unauthorizedDevices = await getJson(`${harness.httpUrl}/api/devices`);
  assert.equal(unauthorizedDevices.status, 401);
  assert.deepEqual(unauthorizedDevices.body, { error: 'unauthorized' });

  const unauthorizedAudit = await getJson(`${harness.httpUrl}/api/audit`);
  assert.equal(unauthorizedAudit.status, 401);

  const wrongToken = await getJson(`${harness.httpUrl}/api/devices?token=not-the-owner`);
  assert.equal(wrongToken.status, 401);

  const queryToken = await getJson(
    `${harness.httpUrl}/api/devices?token=${encodeURIComponent(OWNER_TOKEN)}`,
  );
  assert.equal(queryToken.status, 200);
  assert.deepEqual(queryToken.body.devices, []);

  const headerToken = await getJson(`${harness.httpUrl}/api/devices`, OWNER_TOKEN);
  assert.equal(headerToken.status, 200);
  assert.deepEqual(headerToken.body.devices, []);

  const audit = await getJson(`${harness.httpUrl}/api/audit`, OWNER_TOKEN);
  assert.equal(audit.status, 200);
  assert.deepEqual(audit.body.events, []);
});

test('owned registration, listing, session setup, RPC relay, and audit trail', async (t) => {
  const harness = await startHarness(t);

  const agent = await TestClient.connect(harness.wsUrl);
  agent.send(ownedRegistration());
  const registered = await agent.nextOfType('agent.registered');
  assert.equal(registered.deviceId, 'dev-owned-1');
  assert.equal(registered.assistInvite, undefined);

  const controller = await TestClient.connect(harness.wsUrl);
  const authed = await authController(controller, 'ctrl-1', 'Alice Laptop', OWNER_TOKEN);
  assert.equal(authed.controllerId, 'ctrl-1');
  assert.equal(authed.hasOwnerAccess, true);

  controller.send({ type: 'devices.list', requestId: 'list-1' });
  const listed = await controller.next(
    (message) => message.type === 'devices.list.result' && message.requestId === 'list-1',
  );
  assert.equal(listed.devices.length, 1);
  const listedDevice = listed.devices[0];
  assert.equal(listedDevice.deviceId, 'dev-owned-1');
  assert.equal(listedDevice.name, 'Studio PC');
  assert.equal(listedDevice.online, true);
  assert.equal(listedDevice.endpoints.length, 2);

  const httpDevices = await getJson(`${harness.httpUrl}/api/devices`, OWNER_TOKEN);
  assert.equal(httpDevices.body.devices.length, 1);
  assert.equal(httpDevices.body.devices[0].deviceId, 'dev-owned-1');

  controller.send({
    type: 'session.connect_owned',
    requestId: 'connect-1',
    deviceId: 'dev-owned-1',
  });
  const ready = await controller.next(
    (message) => message.type === 'session.ready' && message.requestId === 'connect-1',
  );
  const sessionId: string = ready.sessionId;
  assert.match(sessionId, /^sess_/);
  assert.deepEqual(ready.grantedScopes, [...ALL_PERMISSION_SCOPES]);
  assert.equal(ready.directControlUrl, 'ws://[2001:db8::10]:18791');
  assert.equal(ready.device.activeController.sessionId, sessionId);
  assert.equal(ready.device.activeController.controllerId, 'ctrl-1');
  assert.deepEqual(ready.device.activeController.scopes, [...ALL_PERMISSION_SCOPES]);

  controller.send({
    type: 'rpc.request',
    requestId: 'rpc-1',
    sessionId,
    actor: 'human:alice',
    method: 'sys.info',
    params: {},
  });
  const forwarded = await agent.next(
    (message) => message.type === 'rpc.request' && message.requestId === 'rpc-1',
  );
  assert.equal(forwarded.sessionId, sessionId);
  assert.equal(forwarded.method, 'sys.info');

  const rpcResult = {
    device: listedDevice,
    uptimeSec: 123,
    cpuModel: 'Test CPU',
    cpuCores: 8,
    totalMemMb: 32768,
    freeMemMb: 16384,
    displays: [],
  };
  agent.send({
    type: 'rpc.response',
    requestId: 'rpc-1',
    sessionId,
    ok: true,
    result: rpcResult,
    durationMs: 7,
  });
  const rpcResponse = await controller.next(
    (message) => message.type === 'rpc.response' && message.requestId === 'rpc-1',
  );
  assert.equal(rpcResponse.ok, true);
  assert.deepEqual(rpcResponse.result, rpcResult);
  assert.equal(rpcResponse.durationMs, 7);

  agent.send({
    type: 'audit.push',
    event: {
      id: 'evt-agent-1',
      timestamp: Date.now(),
      deviceId: 'dev-owned-1',
      sessionId,
      actor: 'agent',
      method: 'stream.prepare',
      summary: 'Prepared stream',
      riskLevel: 'safe',
      status: 'ok',
    },
  });
  const pushed = await controller.next(
    (message) => message.type === 'audit.push' && message.event.id === 'evt-agent-1',
  );
  assert.equal(pushed.event.method, 'stream.prepare');

  const audit = await getJson(`${harness.httpUrl}/api/audit`, OWNER_TOKEN);
  const rpcEvent = audit.body.events.find(
    (event: any) => event.sessionId === sessionId && event.method === 'sys.info',
  );
  assert.ok(rpcEvent, 'RPC audit event should be recorded');
  assert.equal(rpcEvent.actor, 'human:alice');
  assert.equal(rpcEvent.deviceId, 'dev-owned-1');
  assert.equal(rpcEvent.status, 'ok');
  assert.equal(rpcEvent.durationMs, 7);
  const pushedEvent = audit.body.events.find((event: any) => event.id === 'evt-agent-1');
  assert.ok(pushedEvent, 'agent audit.push event should be recorded');

  const stats = harness.signaling.getStats();
  assert.equal(stats.agentsOnline, 1);
  assert.equal(stats.ownerControllers, 1);
  assert.equal(stats.activeSessions, 1);
  assert.equal(harness.signaling.getDevices()[0]?.activeController?.sessionId, sessionId);
  assert.ok(harness.signaling.getAuditEvents().length >= 2);

  await controller.close();
  await agent.close();
});

test('owned and trusted controllers can relay RPCs and close sessions independently', async (t) => {
  const { wsUrl, httpUrl } = await startHarness(t);
  const [host, first, second] = await Promise.all([
    TestClient.connect(wsUrl), TestClient.connect(wsUrl), TestClient.connect(wsUrl),
  ]);
  const deviceId = 'dev-shared';
  host.send(ownedRegistration({ deviceId, trustIdentity: 'a'.repeat(64) }));
  await host.nextOfType('agent.registered');
  const controllers = [first, second];
  const ids = ['ctrl-first', 'ctrl-second'];
  const tokens = ['b'.repeat(64), 'c'.repeat(64)];

  for (const [index, controller] of controllers.entries()) {
    await authController(controller, ids[index]!, ids[index]!, OWNER_TOKEN);
    controller.send({ type: 'session.connect_owned', requestId: 'owned-' + index, deviceId });
  }
  const owned = await Promise.all(controllers.map((controller) =>
    controller.next((frame) => frame.type === 'session.ready' || frame.type === 'session.rejected')));
  assert.deepEqual(owned.map((frame) => frame.type), ['session.ready', 'session.ready']);
  assert.notEqual(owned[0].sessionId, owned[1].sessionId);

  for (const [index, session] of owned.entries()) {
    const trustGrant: TrustGrantPayload = {
      trustId: 'trust-' + index, trustToken: tokens[index]!, deviceId,
      deviceName: 'Studio PC', hostname: 'studio-pc', scopes: ['view_screen'], grantedAt: Date.now(),
    };
    host.send({ type: 'trust.grant_active', sessionId: session.sessionId, trustGrant });
    assert.equal((await controllers[index]!.nextOfType('trust.granted')).trustGrant.trustId, trustGrant.trustId);
  }

  const call = (controller: TestClient, sessionId: string, requestId: string) => {
    controller.send({ type: 'rpc.request', requestId, sessionId, actor: 'human:test', method: 'screen.capture', params: {} });
    return controller.next((frame) => frame.type === 'rpc.response' && frame.requestId === requestId);
  };
  const ownedReplies = owned.map(({ sessionId }, index) => call(controllers[index]!, sessionId, 'owned-rpc-' + index));
  for (const [index, { sessionId }] of owned.entries()) {
    const request = await host.next((frame) => frame.type === 'rpc.request' && frame.requestId === 'owned-rpc-' + index);
    assert.equal(request.sessionId, sessionId);
    host.send({ type: 'rpc.response', requestId: request.requestId, sessionId, ok: true, result: { displayIndex: index, width: 1, height: 1, mimeType: 'image/png', base64: 'AA==' } });
  }
  assert.deepEqual((await Promise.all(ownedReplies)).map((frame) => frame.result.displayIndex), [0, 1]);

  for (const [index, controller] of controllers.entries()) {
    controller.send({
      type: 'session.connect_trusted', requestId: 'trusted-' + index, deviceId, trustToken: tokens[index]!,
    });
  }
  const verifies = [await host.nextOfType('trust.verify'), await host.nextOfType('trust.verify')];
  for (const verify of verifies.reverse()) {
    host.send({ type: 'trust.verified', requestId: verify.requestId, approved: true, grantedScopes: ['view_screen'] });
  }
  const trusted = await Promise.all(controllers.map((controller) =>
    controller.next((frame) => frame.type === 'session.ready' || frame.type === 'session.rejected')));
  assert.ok(trusted.every((session) => session.type === 'session.ready' && session.trusted));
  assert.notEqual(trusted[0].sessionId, trusted[1].sessionId);

  const close = async (controller: TestClient, sessionId: string) => {
    controller.send({ type: 'session.close', sessionId });
    assert.equal((await host.nextOfType('session.closed')).sessionId, sessionId);
  };
  await close(second, trusted[1].sessionId);
  await close(second, owned[1].sessionId);
  await close(first, owned[0].sessionId);
  const remaining = await getJson(httpUrl + '/api/devices', OWNER_TOKEN);
  assert.equal(remaining.body.devices[0].activeController.sessionId, trusted[0].sessionId);

  const reply = call(first, trusted[0].sessionId, 'trusted-rpc');
  const relayed = await host.nextOfType('rpc.request');
  assert.equal(relayed.sessionId, trusted[0].sessionId);
  host.send({ type: 'rpc.response', requestId: relayed.requestId, sessionId: relayed.sessionId, ok: true, result: { displayIndex: 0, width: 1, height: 1, mimeType: 'image/png', base64: 'AA==' } });
  assert.equal((await reply).ok, true);

  await close(first, trusted[0].sessionId);
  const idle = await getJson(httpUrl + '/api/devices', OWNER_TOKEN);
  assert.equal(idle.body.devices[0].activeController, undefined);
});

test('disconnecting the agent clears online state and closes its active session', async (t) => {
  const harness = await startHarness(t);

  const agent = await TestClient.connect(harness.wsUrl);
  agent.send(ownedRegistration());
  await agent.nextOfType('agent.registered');

  const controller = await TestClient.connect(harness.wsUrl);
  await authController(controller, 'ctrl-cleanup', 'Cleanup Controller', OWNER_TOKEN);
  controller.send({
    type: 'session.connect_owned',
    requestId: 'connect-cleanup',
    deviceId: 'dev-owned-1',
  });
  const ready = await controller.next(
    (message) => message.type === 'session.ready' && message.requestId === 'connect-cleanup',
  );

  await agent.close();
  const closed = await controller.next(
    (message) => message.type === 'session.closed' && message.sessionId === ready.sessionId,
  );
  assert.equal(closed.reason, 'agent_disconnected');

  const health = await getJson(`${harness.httpUrl}/health`);
  assert.equal(health.body.agentsOnline, 0);
  assert.equal(health.body.activeSessions, 0);

  await controller.close();
});

test('assist code rejects incorrect PINs and locks after five consecutive failures', async (t) => {
  const harness = await startHarness(t);

  const agent = await TestClient.connect(harness.wsUrl);
  agent.send(assistRegistration());
  const registered = await agent.nextOfType('agent.registered');
  const invite = registered.assistInvite;
  assert.ok(invite, 'assist registration must return an invite');
  assert.match(invite.assistCode, /^\d{3}-\d{3}-\d{3}$/);
  assert.match(invite.pin, /^\d{6}$/);
  assert.equal(invite.deviceId, 'dev-assist-1');
  assert.ok(invite.expiresAt > Date.now());

  const controller = await TestClient.connect(harness.wsUrl);
  const authed = await authController(controller, 'ctrl-pin', 'Guest Phone');
  assert.equal(authed.hasOwnerAccess, false);

  const digitsOnlyCode = invite.assistCode.replace(/-/g, '');
  const wrongPin = invite.pin === '000000' ? '111111' : '000000';

  for (let attempt = 1; attempt <= 4; attempt += 1) {
    const requestId = `bad-pin-${attempt}`;
    controller.send({
      type: 'session.connect_assist',
      requestId,
      assistCode: digitsOnlyCode,
      pin: wrongPin,
    });
    const rejected = await controller.next(
      (message) => message.type === 'session.rejected' && message.requestId === requestId,
    );
    assert.equal(rejected.code, 'PIN_INVALID');
    assert.match(rejected.message, new RegExp(`${attempt}/5`));
  }

  controller.send({
    type: 'session.connect_assist',
    requestId: 'bad-pin-5',
    assistCode: digitsOnlyCode,
    pin: wrongPin,
  });
  const locked = await controller.next(
    (message) => message.type === 'session.rejected' && message.requestId === 'bad-pin-5',
  );
  assert.equal(locked.code, 'ASSIST_CODE_LOCKED');

  const agentLocked = await agent.next(
    (message) => message.type === 'error' && message.code === 'ASSIST_CODE_LOCKED',
  );
  assert.match(agentLocked.message, /assist\.refresh/);

  controller.send({
    type: 'session.connect_assist',
    requestId: 'after-lock',
    assistCode: invite.assistCode,
    pin: invite.pin,
  });
  const afterLock = await controller.next(
    (message) => message.type === 'session.rejected' && message.requestId === 'after-lock',
  );
  assert.equal(afterLock.code, 'ASSIST_CODE_INVALID');

  agent.send({ type: 'assist.refresh', deviceId: 'dev-assist-1' });
  const refreshed = await agent.nextOfType('assist.invite');
  assert.notEqual(refreshed.invite.assistCode, invite.assistCode);
  assert.match(refreshed.invite.assistCode, /^\d{3}-\d{3}-\d{3}$/);
  assert.ok(refreshed.invite.expiresAt > Date.now());

  controller.send({
    type: 'session.connect_assist',
    requestId: 'old-code',
    assistCode: invite.assistCode,
    pin: invite.pin,
  });
  const oldCode = await controller.next(
    (message) => message.type === 'session.rejected' && message.requestId === 'old-code',
  );
  assert.equal(oldCode.code, 'ASSIST_CODE_INVALID');

  controller.send({
    type: 'session.connect_assist',
    requestId: 'fresh-code',
    assistCode: refreshed.invite.assistCode.replace(/-/g, ''),
    pin: refreshed.invite.pin,
    requestedScopes: ['view_screen'],
  });
  const assistRequest = await agent.next(
    (message) => message.type === 'assist.request' && message.requestId === 'fresh-code',
  );
  assert.equal(assistRequest.controllerId, 'ctrl-pin');
  assert.equal(assistRequest.controllerLabel, 'Guest Phone');
  assert.deepEqual(assistRequest.requestedScopes, ['view_screen']);

  await controller.close();
  await agent.close();
});

test('assist approval, AI scope enforcement, and host revoke kill the session immediately', async (t) => {
  const harness = await startHarness(t);

  const agent = await TestClient.connect(harness.wsUrl);
  agent.send(assistRegistration());
  const registered = await agent.nextOfType('agent.registered');
  const invite = registered.assistInvite;
  assert.ok(invite);

  const controller = await TestClient.connect(harness.wsUrl);
  const authed = await authController(controller, 'ctrl-assist', 'Guest Phone');
  assert.equal(authed.hasOwnerAccess, false);

  controller.send({
    type: 'devices.list',
    requestId: 'owner-only-list',
  });
  const forbiddenList = await controller.next(
    (message) => message.type === 'error' && message.requestId === 'owner-only-list',
  );
  assert.equal(forbiddenList.code, 'FORBIDDEN');

  controller.send({
    type: 'session.connect_assist',
    requestId: 'assist-connect-1',
    assistCode: invite.assistCode,
    pin: invite.pin,
    requestedScopes: ['view_screen', 'file_transfer', 'shell_exec'],
  });
  const assistRequest = await agent.next(
    (message) => message.type === 'assist.request' && message.requestId === 'assist-connect-1',
  );
  assert.equal(assistRequest.sessionId.startsWith('sess_'), true);
  assert.equal(assistRequest.controllerId, 'ctrl-assist');
  assert.equal(assistRequest.controllerLabel, 'Guest Phone');
  assert.deepEqual(assistRequest.requestedScopes, ['view_screen', 'file_transfer', 'shell_exec']);

  agent.send({
    type: 'assist.decision',
    requestId: assistRequest.requestId,
    sessionId: assistRequest.sessionId,
    approved: true,
    grantedScopes: ['view_screen', 'file_transfer', 'shell_exec'],
  });
  const ready = await controller.next(
    (message) =>
      message.type === 'session.ready' && message.requestId === 'assist-connect-1',
  );
  const sessionId: string = ready.sessionId;
  assert.deepEqual(ready.grantedScopes, ['view_screen', 'file_transfer', 'shell_exec']);
  assert.equal(ready.device.activeController.controllerId, 'ctrl-assist');
  assert.equal(ready.directControlUrl, 'ws://[2001:db8::20]:18791');

  controller.send({
    type: 'rpc.request',
    requestId: 'ai-shell-1',
    sessionId,
    actor: 'ai:t3-code',
    method: 'shell.exec',
    params: { command: 'whoami' },
  });
  const aiDenied = await controller.next(
    (message) => message.type === 'rpc.response' && message.requestId === 'ai-shell-1',
  );
  assert.equal(aiDenied.ok, false);
  assert.equal(aiDenied.error.code, 'FORBIDDEN');
  assert.match(aiDenied.error.message, /ai_automation/);
  await agent.expectSilence(
    (message) => message.type === 'rpc.request' && message.requestId === 'ai-shell-1',
    150,
    'AI shell.exec must not be forwarded without ai_automation',
  );

  const auditAfterDenial = await getJson(`${harness.httpUrl}/api/audit`, OWNER_TOKEN);
  const deniedEvent = auditAfterDenial.body.events.find(
    (event: any) => event.sessionId === sessionId && event.method === 'shell.exec',
  );
  assert.ok(deniedEvent, 'denied AI shell.exec should be audited');
  assert.equal(deniedEvent.actor, 'ai:t3-code');
  assert.equal(deniedEvent.status, 'denied');

  controller.send({
    type: 'rpc.request',
    requestId: 'ai-info-1',
    sessionId,
    actor: 'ai:t3-code',
    method: 'sys.info',
    params: {},
  });
  const forwardedInfo = await agent.next(
    (message) => message.type === 'rpc.request' && message.requestId === 'ai-info-1',
  );
  assert.equal(forwardedInfo.method, 'sys.info');
  agent.send({
    type: 'rpc.response',
    requestId: 'ai-info-1',
    sessionId,
    ok: true,
    result: { ok: true },
  });
  const infoResponse = await controller.next(
    (message) => message.type === 'rpc.response' && message.requestId === 'ai-info-1',
  );
  assert.equal(infoResponse.ok, true);

  agent.send({
    type: 'assist.revoke',
    sessionId,
    reason: 'host pressed stop',
  });
  const closed = await controller.next(
    (message) => message.type === 'session.closed' && message.sessionId === sessionId,
  );
  assert.equal(closed.reason, 'host pressed stop');

  controller.send({
    type: 'rpc.request',
    requestId: 'after-revoke-rpc',
    sessionId,
    actor: 'human:guest',
    method: 'sys.info',
    params: {},
  });
  const revokedResponse = await controller.next(
    (message) => message.type === 'rpc.response' && message.requestId === 'after-revoke-rpc',
  );
  assert.equal(revokedResponse.ok, false);
  assert.equal(revokedResponse.error.code, 'FORBIDDEN');

  controller.send({
    type: 'session.connect_assist',
    requestId: 'reuse-code',
    assistCode: invite.assistCode,
    pin: invite.pin,
  });
  const reused = await controller.next(
    (message) => message.type === 'session.rejected' && message.requestId === 'reuse-code',
  );
  assert.equal(reused.code, 'ASSIST_CODE_INVALID');

  const stats = harness.signaling.getStats();
  assert.equal(stats.activeSessions, 0);
  assert.equal(stats.pendingSessions, 0);
  assert.equal(stats.assistCodesActive, 0);

  await controller.close();
  await agent.close();
});

test('assist requests time out when the host never answers', async (t) => {
  const harness = await startHarness(t, { assistApprovalTimeoutMs: 120 });

  const agent = await TestClient.connect(harness.wsUrl);
  agent.send(assistRegistration());
  const registered = await agent.nextOfType('agent.registered');
  const invite = registered.assistInvite;

  const controller = await TestClient.connect(harness.wsUrl);
  await authController(controller, 'ctrl-timeout', 'Timeout Guest');
  controller.send({
    type: 'session.connect_assist',
    requestId: 'timeout-connect',
    assistCode: invite.assistCode,
    pin: invite.pin,
  });
  const assistRequest = await agent.next(
    (message) => message.type === 'assist.request' && message.requestId === 'timeout-connect',
  );
  assert.ok(assistRequest.sessionId.startsWith('sess_'));

  const rejected = await controller.next(
    (message) => message.type === 'session.rejected' && message.requestId === 'timeout-connect',
    2000,
  );
  assert.equal(rejected.code, 'ASSIST_TIMEOUT');
  assert.equal(harness.signaling.getStats().pendingSessions, 0);
  assert.equal(harness.signaling.getStats().activeSessions, 0);

  await controller.close();
  await agent.close();
});

test('only the session controller may issue RPC requests', async (t) => {
  const harness = await startHarness(t);

  const agent = await TestClient.connect(harness.wsUrl);
  agent.send(ownedRegistration());
  await agent.nextOfType('agent.registered');

  const owner = await TestClient.connect(harness.wsUrl);
  await authController(owner, 'ctrl-owner', 'Owner', OWNER_TOKEN);
  owner.send({
    type: 'session.connect_owned',
    requestId: 'connect-owner',
    deviceId: 'dev-owned-1',
  });
  const ready = await owner.next(
    (message) => message.type === 'session.ready' && message.requestId === 'connect-owner',
  );

  const intruder = await TestClient.connect(harness.wsUrl);
  await authController(intruder, 'ctrl-intruder', 'Intruder', OWNER_TOKEN);
  intruder.send({
    type: 'rpc.request',
    requestId: 'intruder-rpc',
    sessionId: ready.sessionId,
    actor: 'human:intruder',
    method: 'sys.info',
    params: {},
  });
  const denied = await intruder.next(
    (message) => message.type === 'rpc.response' && message.requestId === 'intruder-rpc',
  );
  assert.equal(denied.ok, false);
  assert.equal(denied.error.code, 'FORBIDDEN');
  await agent.expectSilence(
    (message) => message.type === 'rpc.request' && message.requestId === 'intruder-rpc',
    150,
    'non-controller RPC must not be forwarded',
  );

  await intruder.close();
  await owner.close();
  await agent.close();
});

test('owned registration with a bad owner token is rejected and the socket is closed', async (t) => {
  const harness = await startHarness(t);

  const agent = await TestClient.connect(harness.wsUrl);
  agent.send(ownedRegistration({ ownerToken: 'wrong-token' }));
  const error = await agent.next(
    (message) => message.type === 'error' && message.code === 'UNAUTHORIZED',
  );
  assert.equal(error.message, 'Invalid owner token');
  await agent.waitForClose();
  assert.equal(harness.signaling.getStats().agentsOnline, 0);
});

test('owned direct grant matches session.ready ticket and endpoints', async (t) => {
  const harness = await startHarness(t);
  const agent = await TestClient.connect(harness.wsUrl);
  const endpoints = [
    { kind: 'ipv6', host: '2001:db8::44', port: 18791, priority: 1 },
    { kind: 'ipv4_lan', host: '192.168.1.44', port: 18791, priority: 2 },
  ];
  agent.send(ownedRegistration({ endpoints }));
  await agent.nextOfType('agent.registered');
  const controller = await TestClient.connect(harness.wsUrl);
  await authController(controller, 'ctrl-direct-owned', 'Direct Owner', OWNER_TOKEN);
  controller.send({ type: 'session.connect_owned', requestId: 'direct-owned', deviceId: 'dev-owned-1' });
  const [grant, ready] = await Promise.all([
    agent.nextOfType('session.direct_grant'),
    controller.next((message) => message.type === 'session.ready' && message.requestId === 'direct-owned'),
  ]);
  assert.match(grant.directToken, /^[a-f0-9]{48}$/);
  assert.equal(grant.directToken, ready.directToken);
  assert.deepEqual(ready.directEndpoints, endpoints);
  assert.deepEqual(grant.grantedScopes, ready.grantedScopes);
  assert.equal(grant.controllerId, 'ctrl-direct-owned');
  assert.ok(grant.expiresAt > Date.now());
  await controller.close();
  await agent.close();
});

test('approved assist session sends the same direct ticket to the agent and controller', async (t) => {
  const harness = await startHarness(t);
  const agent = await TestClient.connect(harness.wsUrl);
  const endpoints = [{ kind: 'ipv6', host: '2001:db8::55', port: 18791, priority: 3 }];
  agent.send(assistRegistration({ endpoints }));
  const registered = await agent.nextOfType('agent.registered');
  const controller = await TestClient.connect(harness.wsUrl);
  await authController(controller, 'ctrl-direct-assist', 'Guest Controller');
  controller.send({
    type: 'session.connect_assist', requestId: 'direct-assist',
    assistCode: registered.assistInvite.assistCode, pin: registered.assistInvite.pin,
  });
  const assistRequest = await agent.nextOfType('assist.request');
  agent.send({
    type: 'assist.decision', requestId: assistRequest.requestId,
    sessionId: assistRequest.sessionId, approved: true,
    grantedScopes: assistRequest.requestedScopes,
  });
  const [grant, ready] = await Promise.all([
    agent.nextOfType('session.direct_grant'),
    controller.next((message) => message.type === 'session.ready' && message.requestId === 'direct-assist'),
  ]);
  assert.equal(grant.directToken, ready.directToken);
  assert.deepEqual(ready.directEndpoints, endpoints);
  assert.deepEqual(grant.grantedScopes, ready.grantedScopes);
  assert.equal(grant.controllerLabel, 'Guest Controller');
  await controller.close();
  await agent.close();
});

test('owned devices persist offline with MACs and audit history; assist disconnects are removed', async (t) => {
  const dataDir = await fs.mkdtemp(path.join(os.tmpdir(), 'nexdesk-state-'));
  const first = await startHarness(t, { dataDir });
  const owned = await TestClient.connect(first.wsUrl);
  owned.send(ownedRegistration({ macAddresses: ['00:11:22:33:44:55'] }));
  await owned.nextOfType('agent.registered');
  const assist = await TestClient.connect(first.wsUrl);
  assist.send(assistRegistration());
  await assist.nextOfType('agent.registered');
  const owner = await TestClient.connect(first.wsUrl);
  await authController(owner, 'ctrl-audit', 'Audit Controller', OWNER_TOKEN);
  owner.send({ type: 'audit.push', event: {
    id: 'persisted-audit', timestamp: Date.now(), deviceId: 'dev-owned-1', sessionId: '',
    actor: 'test', method: 'test.persist', summary: 'persist me', riskLevel: 'safe', status: 'ok',
  } });
  await delay(30);
  await owned.close();
  await assist.close();
  assert.equal(first.signaling.getDevices().find((device) => device.deviceId === 'dev-owned-1')?.online, false);
  assert.equal(first.signaling.getDevices().some((device) => device.deviceId === 'dev-assist-1'), false);
  await first.signaling.stop();

  const restored = createSignalingServer({ host: '127.0.0.1', port: 0, ownerToken: OWNER_TOKEN, dataDir, logger: () => undefined });
  const address = await restored.start();
  t.after(async () => restored.stop());
  t.after(async () => fs.rm(dataDir, { recursive: true, force: true }));
  const devices = await getJson(`http://127.0.0.1:${address.port}/api/devices`, OWNER_TOKEN);
  const offline = devices.body.devices.find((device: any) => device.deviceId === 'dev-owned-1');
  assert.equal(offline.online, false);
  assert.deepEqual(offline.macAddresses, ['00:11:22:33:44:55']);
  assert.equal(devices.body.devices.some((device: any) => device.deviceId === 'dev-assist-1'), false);
  const audit = await getJson(`http://127.0.0.1:${address.port}/api/audit`, OWNER_TOKEN);
  assert.ok(audit.body.events.some((event: any) => event.id === 'persisted-audit'));
  await owner.close();
});

test('POST /api/wol proxies power.wol through another online owned agent', async (t) => {
  const harness = await startHarness(t);
  const target = await TestClient.connect(harness.wsUrl);
  target.send(ownedRegistration({ deviceId: 'wol-target', macAddresses: ['00:aa:bb:cc:dd:ee'] }));
  await target.nextOfType('agent.registered');
  await target.close();
  const relay = await TestClient.connect(harness.wsUrl);
  relay.send(ownedRegistration({ deviceId: 'wol-relay', name: 'WOL Relay' }));
  await relay.nextOfType('agent.registered');

  const resultPromise = fetch(`${harness.httpUrl}/api/wol`, {
    method: 'POST',
    headers: { authorization: `Bearer ${OWNER_TOKEN}`, 'content-type': 'application/json' },
    body: JSON.stringify({ deviceId: 'wol-target', relayDeviceId: 'wol-relay', broadcast: '192.168.1.255', port: 9 }),
  });
  const request = await relay.next((message) => message.type === 'rpc.request' && message.method === 'power.wol');
  assert.equal(request.params.mac, '00:aa:bb:cc:dd:ee');
  assert.equal(request.params.broadcast, '192.168.1.255');
  assert.equal(request.params.port, 9);
  relay.send({
    type: 'rpc.response', requestId: request.requestId, sessionId: request.sessionId,
    ok: true, result: { sent: true, mac: request.params.mac, broadcast: request.params.broadcast, port: request.params.port },
  });
  const response = await resultPromise;
  assert.equal(response.status, 200);
  const body = await response.json() as any;
  assert.equal(body.ok, true);
  assert.equal(body.relayDeviceId, 'wol-relay');
  assert.equal(body.result.sent, true);
  await relay.close();
});


test('信令跨重启保留信任设备并拒绝冒用、旧凭据与撤销后的免码连接', { timeout: 12_000 }, async (t) => {
  const dataDir = await fs.mkdtemp(path.join(os.tmpdir(), 'nexdesk-trust-state-'));
  const harness = await startHarness(t, { dataDir });
  let restarted: Harness | undefined;
  t.after(async () => {
    await restarted?.signaling.stop();
    await fs.rm(dataDir, { recursive: true, force: true, maxRetries: 3 });
  });
  const host = await TestClient.connect(harness.wsUrl);
  const trustIdentity = 'a'.repeat(64);
  const deviceId = 'dev-trust';
  host.send(assistRegistration({ deviceId, trustIdentity }));
  const { assistInvite } = await host.nextOfType('agent.registered');
  const controller = await TestClient.connect(harness.wsUrl);
  const controllerId = 'ctl-persistent';
  controller.send({ type: 'controller.hello', controllerId, label: 'Pinned controller' });
  assert.equal((await controller.nextOfType('controller.authed')).controllerId, controllerId);

  controller.send({
    type: 'session.connect_assist', requestId: 'assist', assistCode: assistInvite.assistCode,
    pin: assistInvite.pin, requestedScopes: ['view_screen'],
  });
  const { sessionId } = await host.nextOfType('assist.request');
  const firstGrant: TrustGrantPayload = {
    trustId: 'trust-first', trustToken: 'b'.repeat(64), deviceId, deviceName: 'QA Laptop',
    hostname: 'qa-laptop', scopes: ['view_screen', 'shell_exec'], grantedAt: Date.now(),
  };
  host.send({
    type: 'assist.decision', sessionId, requestId: 'assist', approved: true, trustController: true,
    grantedScopes: ['view_screen'], trustGrant: firstGrant,
  });
  const established = await controller.nextOfType('session.established');
  assert.equal(established.trusted, true);
  assert.deepEqual(established.trustGrant.scopes, ['view_screen']);
  controller.send({
    type: 'session.connect_trusted', requestId: 'trusted-during-assist', deviceId, trustToken: firstGrant.trustToken,
  });
  assert.equal((await controller.nextOfType('session.rejected')).code, 'DEVICE_BUSY');
  assert.equal((await host.nextOfType('session.direct_grant')).sessionId, sessionId);

  const trustGrant = { ...firstGrant, trustId: 'trust-current', trustToken: 'c'.repeat(64) };
  host.send({ type: 'trust.grant_active', sessionId, trustGrant });
  assert.equal((await controller.nextOfType('trust.granted')).trustGrant.trustId, trustGrant.trustId);
  await harness.signaling.stop();

  const snapshot = await fs.readFile(path.join(dataDir, 'state.json'), 'utf8');
  assert.ok(!snapshot.includes(trustGrant.trustToken));
  assert.ok(!snapshot.includes(trustIdentity));
  const saved = JSON.parse(snapshot);
  assert.equal(saved.devices[0].deviceId, deviceId);
  assert.equal(saved.trustedBindings[0].trustId, trustGrant.trustId);

  restarted = await startHarness(t, { dataDir });
  const nextController = await TestClient.connect(restarted.wsUrl);
  nextController.send({ type: 'controller.hello', controllerId, label: 'Pinned controller' });
  await nextController.nextOfType('controller.authed');
  const query = async (peer: TestClient, trustToken: string): Promise<any[]> => {
    peer.send({ type: 'devices.query_trusted', requestId: 'query', credentials: [{ deviceId, trustToken }] });
    return (await peer.nextOfType('devices.trusted_result')).devices;
  };
  assert.deepEqual(await query(nextController, firstGrant.trustToken), []);
  assert.equal((await query(nextController, trustGrant.trustToken))[0].online, false);
  const other = await TestClient.connect(restarted.wsUrl);
  await authController(other, 'unrelated-controller', 'Unrelated', OWNER_TOKEN);
  assert.deepEqual(await query(other, trustGrant.trustToken), []);

  const impersonator = await TestClient.connect(restarted.wsUrl);
  impersonator.send(assistRegistration({ deviceId, trustIdentity: 'd'.repeat(64) }));
  assert.equal((await impersonator.nextOfType('error')).code, 'UNAUTHORIZED');
  const nextHost = await TestClient.connect(restarted.wsUrl);
  nextHost.send(assistRegistration({ deviceId, trustIdentity, trustedIds: [trustGrant.trustId] }));
  const { assistInvite: nextInvite } = await nextHost.nextOfType('agent.registered');
  assert.equal((await query(nextController, trustGrant.trustToken))[0].online, true);

  const connect = () => nextController.send({
    type: 'session.connect_trusted', requestId: 'trusted', deviceId,
    trustToken: trustGrant.trustToken, requestedScopes: ['view_screen', 'shell_exec'],
  });
  connect();
  const verification = await nextHost.nextOfType('trust.verify');
  assert.equal(verification.controllerId, controllerId);
  assert.deepEqual(verification.requestedScopes, ['view_screen']);
  nextHost.send({
    type: 'trust.verified', requestId: verification.requestId, approved: true,
    grantedScopes: ['view_screen', 'shell_exec'],
  });
  const session = await nextController.nextOfType('session.established');
  assert.equal(session.trusted, true);
  assert.deepEqual(session.grantedScopes, ['view_screen']);
  assert.equal((await nextHost.nextOfType('session.direct_grant')).sessionId, session.sessionId);
  other.send({
    type: 'session.connect_assist', requestId: 'assist-during-trusted',
    assistCode: nextInvite.assistCode, pin: nextInvite.pin,
  });
  assert.equal((await other.nextOfType('session.rejected')).code, 'DEVICE_BUSY');

  nextHost.send({ type: 'trust.revoked', controllerId, trustId: trustGrant.trustId });
  assert.equal((await nextController.nextOfType('session.closed')).reason, 'trust_revoked');
  assert.deepEqual(await query(nextController, trustGrant.trustToken), []);
  connect();
  assert.equal((await nextController.nextOfType('session.rejected')).code, 'TRUST_DENIED');
});


async function postJson(url: string, body?: object, token?: string): Promise<JsonResponse> {
  const response = await fetch(url, {
    method: 'POST',
    headers: {
      ...(body ? { 'content-type': 'application/json' } : {}),
      ...(token ? { authorization: 'Bearer ' + token } : {}),
    },
    ...(body ? { body: JSON.stringify(body) } : {}),
  });
  return { status: response.status, headers: response.headers, body: await response.json() };
}

test('account registration is atomic, login issues a new token, and revoked tokens stay revoked after restart', async (t) => {
  const dataDir = await fs.mkdtemp(path.join(os.tmpdir(), 'nexdesk-account-state-'));
  const previous = process.env.NEXDESK_ALLOW_REGISTER;
  delete process.env.NEXDESK_ALLOW_REGISTER;
  let restarted: Harness | undefined;
  t.after(async () => {
    if (previous === undefined) delete process.env.NEXDESK_ALLOW_REGISTER;
    else process.env.NEXDESK_ALLOW_REGISTER = previous;
    await restarted?.signaling.stop();
    await fs.rm(dataDir, { recursive: true, force: true });
  });
  const harness = await startHarness(t, { dataDir });
  const base = harness.httpUrl + '/api/accounts/';
  const credentials = { username: '测试-' + randomUUID(), password: randomUUID(), displayName: '测试设备' };
  assert.deepEqual((await getJson(base + 'status')).body, { ok: true, hasAccounts: false, registrationOpen: true });
  const registrations = await Promise.all(
    [credentials, { username: randomUUID(), password: randomUUID() }].map((input) => postJson(base + 'register', input)),
  );
  assert.deepEqual(registrations.map((result) => result.status).sort(), [201, 403]);
  const winner = registrations.findIndex((result) => result.status === 201);
  const signup = registrations[winner]!;
  const firstToken = signup.body.token as string;
  assert.match(firstToken, /^nxa_[0-9a-f]{64}$/);
  assert.equal(registrations[1 - winner]?.body.error, '当前账号中心未开放公开注册');
  assert.deepEqual((await getJson(base + 'status')).body, { ok: true, hasAccounts: true, registrationOpen: false });
  assert.deepEqual((await getJson(base + 'me', firstToken)).body, { ok: true, account: signup.body.account });

  const loginFixture = { username: signup.body.account.username, password: randomUUID() };
  assert.equal((await postJson(base + 'login', loginFixture)).status, 401);
  // First-owner setup was contested, so use an explicitly registered fixture for the login round trip.
  process.env.NEXDESK_ALLOW_REGISTER = '1';
  const added = await postJson(base + 'register', { ...credentials, username: credentials.username + '-login' });
  assert.equal(added.status, 201);
  const login = await postJson(base + 'login', { username: added.body.account.username, password: credentials.password });
  assert.equal(login.status, 200);
  assert.deepEqual(login.body.account, added.body.account);
  assert.notEqual(login.body.token, added.body.token);
  const raw = await fs.readFile(path.join(dataDir, 'accounts.json'), 'utf8');
  assert.equal(raw.includes(credentials.password), false);
  assert.equal(raw.includes(login.body.token), false);
  assert.ok(raw.includes(createHash('sha256').update(login.body.token).digest('hex')));

  const controller = await TestClient.connect(harness.wsUrl);
  await authController(controller, 'account-controller', 'Controller', firstToken);
  assert.deepEqual((await controller.nextOfType('controller.auth.ok')).account, signup.body.account);
  assert.equal((await postJson(base + 'logout', undefined, firstToken)).status, 200);
  await controller.waitForClose();
  assert.equal((await getJson(base + 'me', firstToken)).status, 401);

  await harness.signaling.stop();
  restarted = await startHarness(t, { dataDir });
  const restartedMe = restarted.httpUrl + '/api/accounts/me';
  assert.equal((await getJson(restartedMe, firstToken)).status, 401);
  assert.deepEqual((await getJson(restartedMe, login.body.token)).body, { ok: true, account: login.body.account });
});

test('account recovery and device management migrate legacy logins and invalidate only the selected credentials', async (t) => {
  const dataDir = await fs.mkdtemp(path.join(os.tmpdir(), 'nexdesk-recovery-'));
  const previous = process.env.NEXDESK_ALLOW_REGISTER;
  process.env.NEXDESK_ALLOW_REGISTER = '1';
  t.after(async () => {
    if (previous === undefined) delete process.env.NEXDESK_ALLOW_REGISTER;
    else process.env.NEXDESK_ALLOW_REGISTER = previous;
    await fs.rm(dataDir, { recursive: true, force: true });
  });
  const first = await startHarness(t, { dataDir });
  const name = randomUUID();
  const password = randomUUID();
  const old = await postJson(first.httpUrl + '/api/accounts/register', { username: name, password, label: '旧设备' });
  assert.equal(old.status, 201);
  await first.signaling.stop();
  const accountFile = path.join(dataDir, 'accounts.json');
  const legacy = JSON.parse(await fs.readFile(accountFile, 'utf8'));
  delete legacy[0].tokens[0].id;
  delete legacy[0].tokens[0].createdAt;
  await fs.writeFile(accountFile, JSON.stringify(legacy));
  const server = await startHarness(t, { dataDir });
  const base = server.httpUrl + '/api/accounts/';
  const security = (token: string) => getJson(base + 'security', token);
  const token = old.body.token;
  const initial = await security(token);
  assert.equal(initial.status, 200);
  assert.equal(initial.body.recoveryEnabled, false);
  assert.equal(initial.body.devices[0].current, true);
  assert.equal(initial.body.devices[0].createdAt, null);
  const other = await postJson(base + 'register', { username: randomUUID(), password });
  const second = await postJson(base + 'login', { username: name, password, label: '测试登录' });
  const view = (await security(token)).body;
  assert.equal(view.devices.length, 2);
  assert.equal(view.alerts[0].kind, 'login');
  assert.equal(view.alerts[0].label, '测试登录');
  assert.deepEqual((await security(other.body.token)).body.alerts, []);
  assert.deepEqual(Object.keys(view.devices[0]).sort(), ['createdAt', 'current', 'id', 'label']);
  assert.equal((await security(OWNER_TOKEN)).status, 401);
  const deviceId = view.devices.find((device: { current: boolean }) => !device.current).id;
  assert.equal((await postJson(base + 'devices/revoke', { deviceId }, other.body.token)).status, 404);
  const controller = await TestClient.connect(server.wsUrl);
  await authController(controller, 'revoke-test', 'Controller', second.body.token);
  await controller.nextOfType('controller.auth.ok');
  assert.equal((await postJson(base + 'devices/revoke', { deviceId }, token)).status, 200);
  await controller.waitForClose();
  assert.equal((await security(second.body.token)).status, 401);
  const generate = (pw: string) => postJson(base + 'recovery-code', { password: pw }, token);
  assert.equal((await generate(randomUUID())).status, 401);
  const firstCode = (await generate(password)).body.recoveryCode;
  const generated = await generate(password);
  const code = generated.body.recoveryCode;
  assert.match(code, /^nxr_[0-9a-f]{48}$/);
  assert.equal(generated.headers.get('cache-control'), 'no-store');
  const disk = await fs.readFile(accountFile, 'utf8');
  for (const secret of [password, token, code, firstCode]) assert.ok(!disk.includes(secret));
  const newPassword = randomUUID();
  const reset = (username: string, recoveryCode: string, pw = newPassword) =>
    postJson(base + 'reset', { username, recoveryCode, newPassword: pw });
  const wrongAccount = await reset(other.body.account.username, code);
  assert.equal(wrongAccount.status, 401);
  assert.deepEqual((await reset(randomUUID(), code)).body, wrongAccount.body);
  assert.equal((await reset(name, firstCode)).status, 401);
  assert.equal((await reset(name, code, password)).status, 400);
  const agent = await TestClient.connect(server.wsUrl);
  agent.send(ownedRegistration({ ownerToken: token }));
  await agent.nextOfType('agent.registered');
  const fresh = await postJson(base + 'login', { username: name, password });
  const owner = await TestClient.connect(server.wsUrl);
  await authController(owner, 'reset-test', 'Controller', fresh.body.token);
  await owner.nextOfType('controller.auth.ok');
  const results = await Promise.all([reset(name, code), reset(name, code)]);
  assert.deepEqual(results.map((r) => r.status).sort(), [200, 401]);
  await Promise.all([agent.waitForClose(), owner.waitForClose()]);
  await server.signaling.stop();
  const restarted = await startHarness(t, { dataDir });
  const next = restarted.httpUrl + '/api/accounts/';
  for (const revoked of [token, fresh.body.token, second.body.token]) assert.equal((await getJson(next + 'me', revoked)).status, 401);
  assert.equal((await getJson(next + 'me', other.body.token)).status, 200);
  assert.equal((await postJson(next + 'reset', { username: name, recoveryCode: code, newPassword: randomUUID() })).status, 401);
  assert.equal((await postJson(next + 'login', { username: name, password })).status, 401);
  const current = await postJson(next + 'login', { username: name, password: newPassword });
  assert.equal(current.status, 200);
  const finalView = (await getJson(next + 'security', current.body.token)).body;
  assert.equal(finalView.devices.length, 1);
  assert.equal(finalView.recoveryEnabled, false);
  assert.ok(finalView.alerts.some((alert: { kind: string }) => alert.kind === 'password-reset'));
  await restarted.signaling.stop();
});

test('repeated failures produce one private alert and separate login and recovery throttles', async (t) => {
  const server = await startHarness(t, { dataDir: '' });
  const base = server.httpUrl + '/api/accounts/';
  const username = randomUUID();
  const account = await postJson(base + 'register', { username, password: randomUUID() });
  for (const action of ['login', 'reset']) {
    const input = { username, password: randomUUID(), recoveryCode: randomUUID(), newPassword: randomUUID() };
    for (let i = 0; i < 8; i++) assert.equal((await postJson(base + action, input)).status, 401);
    assert.equal((await postJson(base + action, { ...input, username: username.toUpperCase() })).status, 429);
  }
  const alerts = (await getJson(base + 'security', account.body.token)).body.alerts;
  assert.deepEqual(alerts.map((alert: { kind: string }) => alert.kind), ['failed-logins']);
});

test('accounts isolate owned devices, audits and WOL while owned hosts can still approve assistance', async (t) => {
  const previous = process.env.NEXDESK_ALLOW_REGISTER;
  process.env.NEXDESK_ALLOW_REGISTER = '1';
  const dataDir = await fs.mkdtemp(path.join(os.tmpdir(), 'nexdesk-tenant-state-'));
  let restarted: Harness | undefined;
  t.after(async () => {
    if (previous === undefined) delete process.env.NEXDESK_ALLOW_REGISTER;
    else process.env.NEXDESK_ALLOW_REGISTER = previous;
    await restarted?.signaling.stop();
    await fs.rm(dataDir, { recursive: true, force: true });
  });
  const harness = await startHarness(t, { dataDir });
  const register = () => postJson(harness.httpUrl + '/api/accounts/register', { username: randomUUID(), password: randomUUID() });
  const [first, second] = await Promise.all([register(), register()]);
  assert.equal(first.status, 201);
  assert.equal(second.status, 201);
  const addHost = async (deviceId: string, ownerToken: string) => {
    const connection = await TestClient.connect(harness.wsUrl);
    connection.send(ownedRegistration({
      deviceId, ownerToken, allowAssistCode: true, trustIdentity: createHash('sha256').update(deviceId).digest('hex'),
    }));
    await connection.nextOfType('agent.registered');
    return connection;
  };

  const host = await addHost('first-device', first.body.token);
  const otherHost = await addHost('second-device', second.body.token);
  await addHost('legacy-device', OWNER_TOKEN);
  const owner = await TestClient.connect(harness.wsUrl);
  const foreign = await TestClient.connect(harness.wsUrl);
  await authController(owner, 'first-controller', 'First controller', first.body.token);
  await authController(foreign, 'second-controller', 'Second controller', second.body.token);
  owner.send({ type: 'devices.list', requestId: 'list' });
  assert.deepEqual((await owner.nextOfType('devices.list.result')).devices.map((device: any) => device.deviceId), ['first-device']);
  const devices = (await getJson(harness.httpUrl + '/api/devices', second.body.token)).body.devices;
  assert.deepEqual(devices.map((device: any) => device.deviceId), ['second-device']);

  owner.send({ type: 'session.connect_owned', requestId: 'own', deviceId: 'first-device' });
  assert.ok((await owner.nextOfType('session.ready')).sessionId);
  foreign.send({ type: 'session.connect_owned', requestId: 'blocked', deviceId: 'first-device' });
  assert.equal((await foreign.nextOfType('session.rejected')).code, 'FORBIDDEN');
  const wol = harness.httpUrl + '/api/wol';
  const mac = '00:11:22:33:44:55';
  assert.equal((await postJson(wol, { deviceId: 'first-device', mac }, second.body.token)).status, 404);
  assert.equal((await postJson(wol, { relayDeviceId: 'second-device', mac }, first.body.token)).status, 404);

  host.send({ type: 'audit.push', event: {
    id: 'tenant-audit', timestamp: Date.now(), deviceId: 'first-device', sessionId: 'test',
    actor: 'human:test', method: 'sys.info', summary: 'owned fixture', riskLevel: 'safe', status: 'ok',
  } });
  assert.equal((await owner.nextOfType('audit.push')).event.id, 'tenant-audit');
  assert.deepEqual((await getJson(harness.httpUrl + '/api/audit', second.body.token)).body.events, []);
  await owner.close();

  host.send({ type: 'assist.refresh', deviceId: 'first-device' });
  const { invite } = await host.nextOfType('assist.invite');
  foreign.send({ type: 'session.connect_assist', requestId: 'assist-owned', assistCode: invite.assistCode,
    pin: invite.pin, requestedScopes: ['shell_exec'] });
  const pending = await host.nextOfType('assist.request');
  host.send({ type: 'assist.decision', requestId: pending.requestId, sessionId: pending.sessionId,
    approved: true, grantedScopes: ['shell_exec'] });
  const session = await foreign.nextOfType('session.ready');
  foreign.send({ type: 'rpc.request', requestId: 'foreign-wol', sessionId: session.sessionId,
    method: 'power.wol', actor: 'human:test', params: { mac } });
  assert.equal((await foreign.nextOfType('rpc.response')).error.code, 'FORBIDDEN');

  const logout = await postJson(harness.httpUrl + '/api/accounts/logout', undefined, second.body.token);
  assert.equal(logout.status, 200);
  await Promise.all([foreign.waitForClose(), otherHost.waitForClose()]);
  assert.equal((await getJson(harness.httpUrl + '/api/accounts/me', first.body.token)).status, 200);
  await harness.signaling.stop();

  const statePath = path.join(dataDir, 'state.json');
  const state = JSON.parse(await fs.readFile(statePath, 'utf8'));
  delete state.devices.find((device: any) => device.deviceId === 'legacy-device').ownerId;
  await fs.writeFile(statePath, JSON.stringify(state));
  restarted = await startHarness(t, { dataDir });
  const persisted = (await getJson(restarted.httpUrl + '/api/devices', first.body.token)).body.devices;
  assert.equal(persisted[0].ownerId, first.body.account.userId);
  assert.equal(persisted[0].online, false);
  assert.equal(persisted[0].identityHash, undefined);
  const legacy = (await getJson(restarted.httpUrl + '/api/devices', OWNER_TOKEN)).body.devices;
  assert.deepEqual(legacy.map((device: any) => device.deviceId), ['legacy-device']);
});

test('binary video is negotiated and forwarded intact only on an authorized active session', async t => {
  const {wsUrl} = await startHarness(t);
  const agent = await TestClient.connect(wsUrl);
  agent.send(ownedRegistration());
  await agent.nextOfType('agent.registered');
  const controller = await TestClient.connect(wsUrl);
  controller.send({type: 'controller.hello', label: 'video', controllerId: 'c1', ownerToken: OWNER_TOKEN, binaryVideo: true});
  await controller.nextOfType('controller.authed');
  controller.send({type: 'session.connect_owned', requestId: 'vr', deviceId: 'dev-owned-1'});
  const session = await controller.nextOfType('session.established');
  const grant = await agent.nextOfType('session.direct_grant');
  assert.equal(grant.binaryVideo, true);
  const id = Buffer.from(session.sessionId);
  const data = Buffer.concat([Buffer.from([1, id.length]), id, Buffer.from('4e58563101000aa00578563412050000000000000165', 'hex')]);
  agent.ws.send(data.subarray(0, data.length - 1));
  agent.ws.send(data);
  assert.deepEqual((await controller.next(m => !!m.binary)).binary, data);
  const endpoints = [{kind: 'ipv4_lan' as const, host: '192.168.42.11', port: 18791, priority: 1}];
  agent.send({type:'agent.heartbeat', deviceId:'dev-owned-1', endpoints});
  const updated = await controller.nextOfType('session.routes');
  assert.equal(updated.sessionId, session.sessionId);
  assert.equal(updated.endpoints[0].host, endpoints[0]!.host);
});
