import { execFile } from 'node:child_process';
import fs from 'node:fs';
import https from 'node:https';
import net from 'node:net';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { promisify } from 'node:util';

import {
  formatHostForUrl,
  type ArtemisConnectProfile,
  type DisplayInfo,
  type NetworkEndpoint,
  type StreamBootstrapAction,
  type StreamBootstrapParams,
  type StreamBootstrapResult,
  type StreamCapabilities,
  type StreamPrepareParams,
  type StreamPrepareResult,
  type StreamStatusReport,
} from '@nexdesk/protocol';

import { probeNetworkEndpoints } from './network.js';

export const APOLLO_STREAM_PORT = 47989;
export const APOLLO_WEB_PORT = 47990;
const APOLLO_WEB_URL = `https://127.0.0.1:${APOLLO_WEB_PORT}`;
const SETUP_SCRIPT = 'scripts/setup-streaming.ps1';
const SETUP_CHECK = `powershell -NoProfile -File "${SETUP_SCRIPT}" -CheckOnly`;
const SETUP_FIREWALL = `powershell -NoProfile -File "${SETUP_SCRIPT}" -ConfigureFirewall`;
const execFileAsync = promisify(execFile);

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

export function findEasyTierExecutable(): string | undefined {
  const core = process.platform === 'win32' ? 'easytier-core.exe' : 'easytier-core';
  const vendorCore = 'vendor/easytier/easytier-windows-x86_64/easytier-core.exe';
  return existingFile([
    process.env['NEXDESK_EASYTIER_PATH'],
    localAppData('NexDesk', 'easytier', 'easytier-core.exe'),
    programFiles('EasyTier', core),
    programFilesX86('EasyTier', core),
    localAppData('Programs', 'EasyTier', core),
    fileURLToPath(new URL(`../../../${vendorCore}`, import.meta.url)),
    path.resolve(process.cwd(), vendorCore),
    ...(process.env['PATH'] ?? '').split(path.delimiter)
      .filter(Boolean)
      .map((directory) => path.join(directory.replace(/^"|"$/g, ''), core)),
  ]);
}

async function isEasyTierRunning(): Promise<boolean> {
  if (probeNetworkEndpoints(-1, APOLLO_STREAM_PORT).hasEasyTier) {
    return true;
  }
  if (process.platform !== 'win32') {
    return false;
  }
  try {
    const { stdout } = await execFileAsync(
      'tasklist.exe', ['/FI', 'IMAGENAME eq easytier-core.exe', '/FO', 'CSV', '/NH'],
      { windowsHide: true, timeout: 1_500 },
    );
    return /^"easytier-core\.exe",/im.test(stdout);
  } catch {
    return false;
  }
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

  const [streamPortOpen, webPortOpen, easyTierRunning] = await Promise.all([
    isAnyLoopbackOpen(APOLLO_STREAM_PORT, timeoutMs),
    isAnyLoopbackOpen(APOLLO_WEB_PORT, timeoutMs),
    isEasyTierRunning(),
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
    easyTierInstalled: easyTierRunning || Boolean(findEasyTierExecutable()),
    easyTierRunning,
    privacyScreenActive: false,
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

function buildArtemisProfile(
  params: StreamPrepareParams,
  stream: StreamCapabilities,
  endpoint: NetworkEndpoint,
  displays: DisplayInfo[],
): ArtemisConnectProfile {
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

  const hostLimit = stream.maxFps > 0 ? stream.maxFps : 60;
  const maxFps = display?.refreshRate && display.refreshRate > 1 ? Math.min(hostLimit, display.refreshRate) : hostLimit;
  const fps = Math.round(clamp(params.fps ?? 60, 1, maxFps));
  const bitrateKbps = Math.round(clamp(params.bitrateKbps ?? 20_000, 500, 500_000));
  const profile = {
    host: endpoint.host,
    port: endpoint.port,
    endpointKind: endpoint.kind,
    width,
    height,
    fps,
    bitrateKbps,
    chroma444: params.chroma444 === true && stream.supports444,
    hdr: params.hdr === true && stream.supportsHdr,
    useVirtualDisplay: params.useVirtualDisplay === true &&
      (stream.virtualDisplayAvailable || displays.some((item) => item.isVirtual)),
    appName: 'Desktop',
  };
  const query = new URLSearchParams({
    host: profile.host,
    port: String(profile.port),
    width: String(width),
    height: String(height),
    fps: String(fps),
    bitrateKbps: String(bitrateKbps),
    chroma444: String(profile.chroma444),
    hdr: String(profile.hdr),
    useVirtualDisplay: String(profile.useVirtualDisplay),
    appName: profile.appName,
  });
  return { ...profile, deepLink: `artemis://connect?${query}` };
}

function buildMoonlightArgs(
  params: StreamPrepareParams,
  stream: StreamCapabilities,
  profile: ArtemisConnectProfile,
  displays: DisplayInfo[],
  warnings: string[],
): string[] {
  const codec = stream.codecs.includes('hevc') ? 'hevc' : (stream.codecs[0] ?? 'h264');

  const args = [
    'stream',
    profile.host,
    profile.appName,
    '--resolution',
    `${profile.width}x${profile.height}`,
    '--fps',
    String(profile.fps),
    '--bitrate',
    String(profile.bitrateKbps),
    '--codec',
    codec,
  ];

  if (params.hdr) {
    if (profile.hdr) args.push('--hdr');
    else {
      warnings.push('当前串流宿主未报告 HDR 能力，已改用 SDR');
    }
  }

  if (params.chroma444) {
    if (profile.chroma444) {
      args.push('--chroma', '444');
    } else {
      warnings.push('当前串流宿主不支持 4:4:4 色度，已跳过 --chroma 444');
    }
  }

  if (params.fps && params.fps > profile.fps) {
    warnings.push('已按宿主或显示器上限将请求调整为 ' + profile.fps + ' fps');
  }
  if (params.useVirtualDisplay && !displays.some((item) => item.isVirtual)) {
    warnings.push('当前未检测到活动虚拟屏，请检查 Apollo 的虚拟屏配置');
  }

  if (params.privacyScreen) {
    warnings.push('准备串流不会改变屏幕状态，可通过 stream.privacy 单独发出熄屏请求');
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
    .filter((endpoint) => Boolean(endpoint.host) && endpoint.port > 0)
    .sort((a, b) => b.priority - a.priority || a.host.localeCompare(b.host))[0];

  const warnings: string[] = [];
  if (!stream.moonlightPath) {
    warnings.push('未检测到 Moonlight-QT，可安装后使用以下参数直接拉起');
  }

  const artemisProfile = recommended && buildArtemisProfile(params, stream, recommended, displays);
  const moonlightArgs = artemisProfile
    ? buildMoonlightArgs(params, stream, artemisProfile, displays, warnings)
    : [];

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
    ...(artemisProfile ? { artemisProfile } : {}),
    ...(controlEndpoint
      ? {
          directControlUrl: `ws://${formatHostForUrl(controlEndpoint.host)}:${controlEndpoint.port}`,
        }
      : {}),
  };
}

type StreamInventory = Pick<StreamStatusReport, 'stream' | 'endpoints' | 'displays'>;

interface FirewallRule {
  name: string;
  protocol: 'TCP' | 'UDP';
  ports: string;
}

export type StreamFirewallCheck = (directPort: number, configure: boolean) => Promise<boolean>;

function firewallRules(directPort: number): FirewallRule[] {
  const rules: FirewallRule[] = [
    { name: 'NexDesk Apollo TCP 47984-47990', protocol: 'TCP', ports: '47984-47990' },
    { name: 'NexDesk Apollo UDP 47998-48010', protocol: 'UDP', ports: '47998-48010' },
  ];
  if (Number.isInteger(directPort) && directPort > 0 && directPort <= 65_535) {
    rules.push({ name: `NexDesk Agent TCP ${directPort}`, protocol: 'TCP', ports: String(directPort) });
  }
  return rules;
}

function runPowerShell(command: string): Promise<{ stdout: string; stderr: string }> {
  return execFileAsync(
    'powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', command],
    { windowsHide: true, timeout: 5_000 },
  );
}

async function checkStreamingFirewall(directPort: number, configure: boolean): Promise<boolean> {
  if (process.platform !== 'win32') {
    throw new Error('自动检查和配置防火墙仅支持 Windows');
  }
  const rules = firewallRules(directPort)
    .map(({ name, protocol, ports }) => `@{ Name = '${name}'; Protocol = '${protocol}'; Port = '${ports}' }`)
    .join(', ');
  const { stdout } = await runPowerShell(`
    $ErrorActionPreference = 'Stop'
    $configure = ${configure ? '$true' : '$false'}
    if ($configure) {
      $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
      if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        Write-Output 'ADMIN_REQUIRED'
        exit
      }
    }
    $ready = $true
    $rules = @(${rules})
    $active = Get-NetFirewallRule -PolicyStore ActiveStore
    foreach ($spec in $rules) {
      $named = @($active | Where-Object DisplayName -eq $spec.Name)
      $matching = $named | Where-Object {
        $rule = $_
        $filter = $rule | Get-NetFirewallPortFilter
        $rule.Enabled -eq 'True' -and $rule.Direction -eq 'Inbound' -and $rule.Action -eq 'Allow' -and
          ($rule.Profile -eq 'Any' -or ($rule.Profile.ToString() -split ',\\s*') -contains 'Private') -and
          $filter.Protocol -eq $spec.Protocol -and $filter.LocalPort -contains $spec.Port
      }
      if (-not $matching) {
        if ($configure -and $named.Count -eq 0) {
          New-NetFirewallRule -Name $spec.Name -DisplayName $spec.Name -Direction Inbound -Action Allow -Enabled True -Protocol $spec.Protocol -LocalPort $spec.Port -Profile Private | Out-Null
        } else {
          $ready = $false
        }
      }
    }
    Write-Output $ready
  `);
  if (stdout.trim() === 'ADMIN_REQUIRED') {
    throw new Error('配置防火墙需要管理员权限，请用管理员身份运行 Agent 或配置脚本');
  }
  return stdout.trim() === 'True';
}

export async function getStreamStatus(
  inventory: StreamInventory,
  directPort: number,
  firewall: StreamFirewallCheck = checkStreamingFirewall,
): Promise<StreamStatusReport> {
  const { stream, endpoints } = inventory;
  const recommendations: string[] = [];
  if (!stream.apolloRunning) {
    recommendations.push(stream.apolloInstalled ? '启动 Apollo 串流宿主' : '安装并启动 Apollo 串流宿主');
  }
  if (!stream.virtualDisplayAvailable) {
    recommendations.push('在 Apollo 中启用虚拟显示器');
  }
  if (!endpoints.length) {
    recommendations.push('检查 IPv6、局域网或 EasyTier 网络连接');
  }
  const firewallReady = await firewall(directPort, false).catch(() => false);
  if (!firewallReady) {
    recommendations.push(`未确认 Windows 专用网络入站规则，可运行 ${SETUP_CHECK} 检查`);
  }
  return { ...inventory, firewallReady, recommendations };
}

export async function bootstrapStream(
  params: StreamBootstrapParams,
  inventory: StreamInventory,
  directPort: number,
  firewall: StreamFirewallCheck = checkStreamingFirewall,
): Promise<StreamBootstrapResult> {
  const { stream } = inventory;
  const dryRun = params.dryRun !== false;
  const configure = !dryRun && params.configureFirewall === true;
  const actions: StreamBootstrapAction[] = [
    {
      id: 'apollo', title: 'Apollo',
      status: stream.apolloRunning ? 'ok' : 'missing',
      detail: stream.apolloRunning ? '串流端口已监听' : stream.apolloInstalled ? '已安装，等待启动' : '未检测到 Apollo',
      commandHint: SETUP_CHECK,
    },
    {
      id: 'moonlight', title: 'Moonlight-QT',
      status: stream.moonlightPath ? 'ok' : 'missing',
      detail: stream.moonlightPath ?? '未检测到 Moonlight-QT，可在主控端安装',
      commandHint: SETUP_CHECK,
    },
    {
      id: 'easytier', title: 'EasyTier',
      status: stream.easyTierRunning ? 'ok' : 'missing',
      detail: stream.easyTierRunning ? '已运行' : stream.easyTierInstalled ? '已安装，等待启动' : '未检测到 EasyTier',
      commandHint: SETUP_CHECK,
    },
    {
      id: 'virtual-display', title: 'Apollo 虚拟屏',
      status: stream.virtualDisplayAvailable ? 'ok' : 'missing',
      detail: inventory.displays.some((display) => display.isVirtual)
        ? '已检测到活动虚拟屏'
        : stream.virtualDisplayAvailable
          ? 'Apollo 支持虚拟显示，可在串流时创建'
          : params.ensureVirtualDisplay
            ? '请在 Apollo 设置中启用虚拟屏，并在发起串流后重新检查'
            : '未检测到虚拟显示能力',
    },
  ];
  const firewallAction: StreamBootstrapAction = {
    id: 'firewall',
    title: 'Windows 专用网络防火墙',
    status: 'missing',
    detail: '未确认所需的入站规则',
    commandHint: configure ? SETUP_FIREWALL : SETUP_CHECK,
  };
  try {
    const ready = await firewall(directPort, false).catch((error: unknown) => {
      if (configure) {
        return false;
      }
      throw error;
    });
    if (ready) {
      firewallAction.status = 'ok';
      firewallAction.detail = '已检测到 NexDesk 和 Apollo 所需的入站规则';
    } else if (configure) {
      const applied = await firewall(directPort, true);
      firewallAction.status = applied ? 'applied' : 'error';
      firewallAction.detail = applied ? '所需入站规则已就绪' : '存在同名规则冲突，请检查 Windows 防火墙';
    }
  } catch (error) {
    firewallAction.status = configure ? 'error' : 'skipped';
    firewallAction.detail = error instanceof Error ? error.message : String(error);
  }
  actions.push(firewallAction);
  return { dryRun, actions, setupCommand: configure ? SETUP_FIREWALL : SETUP_CHECK };
}

export type PrivacyScreenControl = (enabled: boolean) => Promise<{ method: string; message: string }>;

export const setWindowsPrivacyScreen: PrivacyScreenControl = async (enabled) => {
  if (process.platform !== 'win32') {
    throw new Error('显示器电源控制仅支持交互式 Windows 桌面');
  }
  await runPowerShell(`
    $ErrorActionPreference = 'Stop'
    if ([System.Diagnostics.Process]::GetCurrentProcess().SessionId -eq 0) {
      throw 'Display power control requires an interactive Windows session'
    }
    Add-Type -Name DisplayPower -Namespace NexDesk -MemberDefinition @'
    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    public static extern bool PostMessage(System.IntPtr hWnd, uint msg, System.IntPtr wParam, System.IntPtr lParam);
'@
    if (-not [NexDesk.DisplayPower]::PostMessage([IntPtr]0xffff, 0x0112, [IntPtr]0xf170, [IntPtr](${enabled ? '2' : '-1'}))) {
      throw (New-Object System.ComponentModel.Win32Exception)
    }
  `);
  return {
    method: 'windows-monitor-power',
    message: enabled
      ? '已请求显示器进入待机。键鼠输入可能唤醒屏幕'
      : '已请求唤醒显示器',
  };
};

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
