import fs from 'node:fs';
import https from 'node:https';
import net from 'node:net';
import path from 'node:path';

import {
  formatHostForUrl,
  type DisplayInfo,
  type NetworkEndpoint,
  type StreamCapabilities,
  type StreamPrepareParams,
  type StreamPrepareResult,
} from '@nexdesk/protocol';

export const APOLLO_STREAM_PORT = 47989;
export const APOLLO_WEB_PORT = 47990;
const APOLLO_WEB_URL = `https://127.0.0.1:${APOLLO_WEB_PORT}`;

function existingFile(paths: Array<string | undefined>): string | undefined {
  for (const candidate of paths) {
    if (!candidate) {
      continue;
    }
    try {
      if (fs.statSync(candidate).isFile()) {
        return candidate;
      }
    } catch {
      // Not present; continue with the next candidate.
    }
  }
  return undefined;
}

function programFiles(...segments: string[]): string | undefined {
  const base = process.env['ProgramFiles'];
  return base ? path.join(base, ...segments) : undefined;
}

function programFilesX86(...segments: string[]): string | undefined {
  const base = process.env['ProgramFiles(x86)'];
  return base ? path.join(base, ...segments) : undefined;
}

function localAppData(...segments: string[]): string | undefined {
  const base = process.env['LOCALAPPDATA'];
  return base ? path.join(base, ...segments) : undefined;
}

export function findApolloExecutable(): string | undefined {
  return existingFile([
    process.env['NEXDESK_APOLLO_PATH'],
    programFiles('Apollo', 'apollo.exe'),
    programFilesX86('Apollo', 'apollo.exe'),
    localAppData('Programs', 'Apollo', 'apollo.exe'),
    'C:\\Program Files\\Apollo\\apollo.exe',
    'C:\\Program Files (x86)\\Apollo\\apollo.exe',
  ]);
}

export function findSunshineExecutable(): string | undefined {
  return existingFile([
    process.env['NEXDESK_SUNSHINE_PATH'],
    programFiles('Sunshine', 'sunshine.exe'),
    programFilesX86('Sunshine', 'sunshine.exe'),
    localAppData('Programs', 'Sunshine', 'sunshine.exe'),
    'C:\\Program Files\\Sunshine\\sunshine.exe',
  ]);
}

export function findMoonlightExecutable(): string | undefined {
  return existingFile([
    process.env['NEXDESK_MOONLIGHT_PATH'],
    programFiles('Moonlight', 'Moonlight.exe'),
    programFiles('Moonlight Qt', 'Moonlight.exe'),
    programFilesX86('Moonlight', 'Moonlight.exe'),
    localAppData('Programs', 'Moonlight', 'Moonlight.exe'),
    'C:\\Program Files\\Moonlight\\Moonlight.exe',
  ]);
}

/**
 * Probe a local TCP listener. Apollo may bind IPv4, IPv6, or both, so both
 * loopback families are checked in parallel.
 */
export function isTcpPortOpen(port: number, host = '127.0.0.1', timeoutMs = 500): Promise<boolean> {
  return new Promise((resolve) => {
    let settled = false;
    const socket = net.connect({ host, port });
    const finish = (open: boolean): void => {
      if (settled) {
        return;
      }
      settled = true;
      socket.destroy();
      resolve(open);
    };
    socket.setTimeout(timeoutMs);
    socket.once('connect', () => finish(true));
    socket.once('timeout', () => finish(false));
    socket.once('error', () => finish(false));
  });
}

async function isAnyLoopbackOpen(port: number, timeoutMs: number): Promise<boolean> {
  const [ipv4, ipv6] = await Promise.all([
    isTcpPortOpen(port, '127.0.0.1', timeoutMs),
    isTcpPortOpen(port, '::1', timeoutMs),
  ]);
  return ipv4 || ipv6;
}

export interface DetectStreamingOptions {
  portTimeoutMs?: number;
}

/**
 * Detect Apollo / Sunshine / Moonlight-QT installation and live ports.
 */
export async function detectStreamingCapabilities(
  options: DetectStreamingOptions = {},
): Promise<StreamCapabilities> {
  const timeoutMs = options.portTimeoutMs ?? 500;
  const apolloPath = findApolloExecutable();
  const sunshinePath = findSunshineExecutable();
  const moonlightPath = findMoonlightExecutable();

  const [streamPortOpen, webPortOpen] = await Promise.all([
    isAnyLoopbackOpen(APOLLO_STREAM_PORT, timeoutMs),
    isAnyLoopbackOpen(APOLLO_WEB_PORT, timeoutMs),
  ]);

  const running = streamPortOpen || webPortOpen;
  const apolloInstalled = Boolean(apolloPath) || running;
  const sunshineInstalled = Boolean(sunshinePath);
  const anyHost = apolloInstalled || sunshineInstalled;

  const codecs = apolloInstalled
    ? ['h264', 'hevc', 'av1']
    : sunshineInstalled
      ? ['h264', 'hevc']
      : [];

  return {
    apolloInstalled,
    apolloRunning: running,
    apolloPort: APOLLO_STREAM_PORT,
    virtualDisplayAvailable: apolloInstalled,
    codecs,
    maxFps: apolloInstalled ? 144 : sunshineInstalled ? 120 : 60,
    supports444: apolloInstalled,
    supportsHdr: anyHost,
    ...(moonlightPath ? { moonlightPath } : {}),
    ...(anyHost ? { apolloWebUrl: APOLLO_WEB_URL } : {}),
  };
}

export interface PrepareStreamOptions {
  /** Injectable capabilities for deterministic tests / cached values. */
  capabilities?: StreamCapabilities;
  portTimeoutMs?: number;
}

function clamp(value: number, min: number, max: number): number {
  return Math.min(max, Math.max(min, value));
}

function evenDimension(value: number, fallback: number): number {
  const safe = Number.isFinite(value) && value > 0 ? value : fallback;
  return Math.max(2, Math.round(safe / 2) * 2);
}

function pickDisplay(displays: DisplayInfo[], preferVirtual: boolean): DisplayInfo | undefined {
  if (preferVirtual) {
    const virtual = displays.find((display) => display.isVirtual);
    if (virtual) {
      return virtual;
    }
  }
  return displays.find((display) => display.primary) ?? displays[0];
}

function buildMoonlightArgs(
  params: StreamPrepareParams,
  stream: StreamCapabilities,
  endpoint: NetworkEndpoint | undefined,
  displays: DisplayInfo[],
  warnings: string[],
): string[] {
  if (!endpoint) {
    return [];
  }

  const display = pickDisplay(displays, params.useVirtualDisplay === true);
  const baseWidth = display?.width ?? 1920;
  const baseHeight = display?.height ?? 1080;

  let width = params.width;
  let height = params.height;
  if (!width && height) {
    width = Math.round(height * (baseWidth / baseHeight));
  }
  if (!height && width) {
    height = Math.round(width * (baseHeight / baseWidth));
  }
  width = evenDimension(width ?? baseWidth, 1920);
  height = evenDimension(height ?? baseHeight, 1080);

  const maxFps = stream.maxFps > 0 ? stream.maxFps : 60;
  const fps = Math.round(clamp(params.fps ?? 60, 1, maxFps));
  const bitrate = Math.round(clamp(params.bitrateKbps ?? 20_000, 500, 500_000));
  const codec = stream.codecs.includes('hevc') ? 'hevc' : (stream.codecs[0] ?? 'h264');

  const args = [
    'stream',
    endpoint.host,
    'Desktop',
    '--resolution',
    `${width}x${height}`,
    '--fps',
    String(fps),
    '--bitrate',
    String(bitrate),
    '--codec',
    codec,
  ];

  if (params.hdr) {
    args.push('--hdr');
    if (!stream.supportsHdr) {
      warnings.push('当前串流宿主未报告 HDR 能力，--hdr 可能被 Moonlight 忽略');
    }
  }

  if (params.chroma444) {
    if (stream.supports444) {
      args.push('--chroma', '444');
    } else {
      warnings.push('当前串流宿主不支持 4:4:4 色度，已跳过 --chroma 444');
    }
  }

  if (params.useVirtualDisplay && !displays.some((item) => item.isVirtual)) {
    warnings.push('未检测到虚拟屏，将回退到物理主屏');
  }

  if (params.privacyScreen) {
    warnings.push('隐私屏（物理屏黑屏）需在 Apollo 宿主设置中启用，Moonlight 参数无法直接控制');
  }

  return args;
}

/**
 * Aggregate stream capabilities, rank candidate addresses, and build the
 * recommended Moonlight launch arguments.
 */
export async function prepareStream(
  params: StreamPrepareParams,
  endpoints: NetworkEndpoint[],
  displays: DisplayInfo[],
  options: PrepareStreamOptions = {},
): Promise<StreamPrepareResult> {
  const stream =
    options.capabilities ?? (await detectStreamingCapabilities({ portTimeoutMs: options.portTimeoutMs }));

  const apolloPort = stream.apolloPort > 0 ? stream.apolloPort : APOLLO_STREAM_PORT;
  const candidates: NetworkEndpoint[] = endpoints
    .filter((endpoint) => Boolean(endpoint.host))
    .map((endpoint) => ({
      ...endpoint,
      port: apolloPort,
    }))
    .sort((a, b) => b.priority - a.priority || a.host.localeCompare(b.host));

  const recommended = candidates[0];
  const controlEndpoint = endpoints
    .filter((endpoint) => Boolean(endpoint.host))
    .slice()
    .sort((a, b) => b.priority - a.priority || a.host.localeCompare(b.host))[0];

  const warnings: string[] = [];
  if (!stream.moonlightPath) {
    warnings.push('未检测到 Moonlight-QT，可安装后使用以下参数直接拉起');
  }

  const moonlightArgs = buildMoonlightArgs(params, stream, recommended, displays, warnings);

  let ready = stream.apolloRunning;
  if (!stream.apolloInstalled) {
    ready = false;
    warnings.unshift('未检测到 Apollo 或 Sunshine，请先在被控端安装并启动串流宿主');
  } else if (!stream.apolloRunning) {
    ready = false;
    warnings.unshift(
      `Apollo/Sunshine 已安装，但 ${APOLLO_STREAM_PORT}/${APOLLO_WEB_PORT} 端口未监听，请先启动串流宿主`,
    );
  }

  if (!recommended) {
    ready = false;
    warnings.unshift('没有可用的网络地址，请检查网卡或 IPv6/EasyTier/Tailscale 连接');
  }

  return {
    ready,
    ...(warnings.length > 0 ? { reason: warnings.join('；') } : {}),
    stream,
    ...(recommended ? { recommendedEndpoint: recommended } : {}),
    candidates,
    moonlightArgs,
    ...(controlEndpoint
      ? {
          directControlUrl: `ws://${formatHostForUrl(controlEndpoint.host)}:${controlEndpoint.port}`,
        }
      : {}),
  };
}

export interface PairPinResult {
  paired: boolean;
  message: string;
}

/**
 * Pair a client PIN through Apollo's local web API.
 *
 * Apollo's web UI is HTTPS with a self-signed certificate, so this request uses
 * `rejectUnauthorized: false` against loopback only. Credentials come from
 * NEXDESK_APOLLO_USER / NEXDESK_APOLLO_PASS.
 */
export function pairApolloPin(pin: string, clientName = 'NexDesk'): Promise<PairPinResult> {
  const user = process.env['NEXDESK_APOLLO_USER']?.trim();
  const pass = process.env['NEXDESK_APOLLO_PASS'];

  if (!user || !pass) {
    return Promise.resolve({
      paired: false,
      message:
        '未配置 NEXDESK_APOLLO_USER / NEXDESK_APOLLO_PASS，无法调用 Apollo Web API 自动配对；请先在 Apollo 设置中创建 Web 账号，或在 Apollo 客户端手动输入 PIN。',
    });
  }

  const normalizedPin = pin.trim();
  if (!/^\d{4,8}$/.test(normalizedPin)) {
    return Promise.resolve({
      paired: false,
      message: 'PIN 必须是 4-8 位数字，请检查后重试。',
    });
  }

  const body = JSON.stringify({ pin: normalizedPin, name: clientName.trim() || 'NexDesk' });
  const query = new URLSearchParams({
    pin: normalizedPin,
    name: clientName.trim() || 'NexDesk',
  }).toString();

  return new Promise<PairPinResult>((resolve) => {
    let settled = false;
    const finish = (result: PairPinResult): void => {
      if (settled) {
        return;
      }
      settled = true;
      resolve(result);
    };

    const request = https.request(
      {
        host: '127.0.0.1',
        port: APOLLO_WEB_PORT,
        path: `/api/pin?${query}`,
        method: 'POST',
        rejectUnauthorized: false,
        headers: {
          'Content-Type': 'application/json',
          'Content-Length': Buffer.byteLength(body),
          Authorization: `Basic ${Buffer.from(`${user}:${pass}`).toString('base64')}`,
        },
      },
      (response) => {
        let responseBody = '';
        response.setEncoding('utf8');
        response.on('data', (chunk: string) => {
          responseBody += chunk;
          if (responseBody.length > 16_384) {
            responseBody = responseBody.slice(0, 16_384);
          }
        });
        response.on('end', () => {
          const status = response.statusCode ?? 0;
          if (status >= 200 && status < 300) {
            let serverOk = true;
            let serverMessage = '';

            if (responseBody.trim()) {
              try {
                const parsed = JSON.parse(responseBody) as {
                  status?: unknown;
                  error?: unknown;
                  message?: unknown;
                };
                if (parsed && typeof parsed === 'object') {
                  if (parsed.status === false) {
                    serverOk = false;
                  }
                  if (typeof parsed.error === 'string') {
                    serverMessage = parsed.error;
                  } else if (typeof parsed.message === 'string') {
                    serverMessage = parsed.message;
                  }
                }
              } catch {
                // Non-JSON success body; HTTP status is authoritative.
              }
            }

            if (!serverOk) {
              finish({
                paired: false,
                message: `Apollo 拒绝了配对请求${serverMessage ? `：${serverMessage}` : ''}`,
              });
            } else {
              finish({
                paired: true,
                message: `Apollo 已接受配对请求（HTTP ${status}）${serverMessage ? `：${serverMessage}` : ''}`,
              });
            }
          } else if (status === 401 || status === 403) {
            finish({
              paired: false,
              message: `Apollo Web API 认证失败（HTTP ${status}），请检查 NEXDESK_APOLLO_USER / NEXDESK_APOLLO_PASS。`,
            });
          } else {
            finish({
              paired: false,
              message: `Apollo 返回 HTTP ${status}${responseBody ? `：${responseBody.slice(0, 300)}` : ''}`,
            });
          }
        });
      },
    );

    request.setTimeout(8_000, () => {
      request.destroy(new Error('timeout'));
    });

    request.on('error', (error) => {
      finish({
        paired: false,
        message: `无法连接 Apollo Web UI（${APOLLO_WEB_URL}/api/pin）：${error.message}`,
      });
    });

    request.end(body);
  });
}
