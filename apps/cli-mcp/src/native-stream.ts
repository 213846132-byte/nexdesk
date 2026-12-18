import fs from 'node:fs';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

import type { EndpointKind, NetworkEndpoint } from '@nexdesk/protocol';

const VIEWER_EXE = 'NexDesk.Stream.Viewer.exe';
const BRIDGE_EXE = 'NexDesk.WinBridge.exe';
const VIEWER_RELATIVE_SUFFIX = ['native', 'NexDesk.Stream.Viewer', 'bin'];
const BRIDGE_RELATIVE_SUFFIX = ['native', 'NexDesk.WinBridge', 'bin'];

/** Clearly virtual / non-routable adapters that must never be chosen as a native media target. */
const VIRTUAL_ADAPTER_PATTERN =
  /(vethernet|hyper-v|wsl|teredo|isatap|virtualbox|vmware|vmnet|docker|loopback|bluetooth|npcap|wi-fi direct|hosted network|pseudo-interface|蓝牙)/i;

const DIRECT_ENDPOINT_KINDS: ReadonlySet<string> = new Set(['ipv4_lan', 'easytier', 'tailscale', 'ipv6']);

// Same-subnet ipv4_lan adds a large bonus and therefore ranks above mesh/VPN and public IPv6;
// a non-matching LAN address ranks last so virtual/foreign adapters never win over proven paths.
const BASE_SCORE: Record<string, number> = {
  ipv4_lan: 60,
  easytier: 80,
  tailscale: 75,
  ipv6: 70,
};
const SAME_SUBNET_BONUS = 60;

export interface LocalIpv4Interface {
  address: string;
  netmask: string;
  interfaceName?: string;
}

export interface NativeViewerResolutionOptions {
  env?: NodeJS.ProcessEnv;
  repoRoot?: string;
  bridgeExecutablePath?: string;
  explicitPath?: string;
}

function isFile(candidate: string | undefined): candidate is string {
  if (!candidate) {
    return false;
  }
  try {
    return fs.statSync(candidate).isFile();
  } catch {
    return false;
  }
}

function defaultRepoRoot(): string {
  const moduleDir = path.dirname(fileURLToPath(import.meta.url));
  // dist (or src) -> cli-mcp -> apps -> repo root
  return path.resolve(moduleDir, '..', '..', '..');
}

function resolveBridgePath(env: NodeJS.ProcessEnv, repoRoot: string): string | undefined {
  const explicit = env['NEXDESK_WINBRIDGE_PATH'];
  if (isFile(explicit)) {
    return explicit;
  }
  const candidates: string[] = [];
  for (const root of [repoRoot, process.cwd(), path.join(process.cwd(), '..', '..')]) {
    for (const configuration of ['Release', 'Debug']) {
      candidates.push(path.join(root, ...BRIDGE_RELATIVE_SUFFIX, configuration, 'net6.0-windows', BRIDGE_EXE));
    }
  }
  return candidates.find(isFile);
}

/**
 * Locate `NexDesk.Stream.Viewer.exe` in the documented order:
 * 1. explicit path (tests)
 * 2. `NEXDESK_STREAM_VIEWER_PATH`
 * 3. same directory as the resolved `NexDesk.WinBridge.exe`
 * 4. repository `native/NexDesk.Stream.Viewer/bin/Release/net6.0-windows`
 * 5. repository `native/NexDesk.Stream.Viewer/bin/Debug/net6.0-windows`
 */
export function resolveNativeViewerExecutable(options: NativeViewerResolutionOptions = {}): string | undefined {
  const env = options.env ?? process.env;
  const repoRoot = options.repoRoot ?? defaultRepoRoot();
  const bridgePath = options.bridgeExecutablePath ?? resolveBridgePath(env, repoRoot);
  const candidates: Array<string | undefined> = [
    options.explicitPath,
    env['NEXDESK_STREAM_VIEWER_PATH'],
    bridgePath ? path.join(path.dirname(bridgePath), VIEWER_EXE) : undefined,
    ...['Release', 'Debug'].map((configuration) =>
      path.join(repoRoot, ...VIEWER_RELATIVE_SUFFIX, configuration, 'net6.0-windows', VIEWER_EXE),
    ),
    ...['Release', 'Debug'].map((configuration) =>
      path.join(process.cwd(), ...VIEWER_RELATIVE_SUFFIX, configuration, 'net6.0-windows', VIEWER_EXE),
    ),
  ];
  for (const candidate of candidates) {
    if (isFile(candidate)) {
      return candidate;
    }
  }
  return undefined;
}

/** Enumerate local non-internal IPv4 interfaces (used for same-subnet scoring). */
export function collectLocalIpv4Interfaces(
  interfaces: NodeJS.Dict<os.NetworkInterfaceInfo[]> = os.networkInterfaces(),
): LocalIpv4Interface[] {
  const result: LocalIpv4Interface[] = [];
  for (const [interfaceName, addresses] of Object.entries(interfaces)) {
    for (const info of addresses ?? []) {
      const family = info.family as unknown;
      if (info.internal || (family !== 'IPv4' && family !== 4)) {
        continue;
      }
      if (!info.address || !info.netmask || info.address.startsWith('127.') || info.address.startsWith('169.254.')) {
        continue;
      }
      result.push({ address: info.address, netmask: info.netmask, interfaceName });
    }
  }
  return result;
}

function ipv4ToUint(address: string): number | undefined {
  const parts = address.trim().split('.');
  if (parts.length !== 4) {
    return undefined;
  }
  let value = 0;
  for (const part of parts) {
    if (!/^\d{1,3}$/.test(part)) {
      return undefined;
    }
    const octet = Number(part);
    if (octet > 255) {
      return undefined;
    }
    value = ((value << 8) | octet) >>> 0;
  }
  return value;
}

function netmaskBits(netmask: string): number | undefined {
  const mask = ipv4ToUint(netmask);
  if (mask === undefined) {
    return undefined;
  }
  let bits = 0;
  for (let i = 31; i >= 0; i -= 1) {
    if ((mask & (1 << i)) !== 0) {
      bits += 1;
    } else {
      break;
    }
  }
  // Reject non-contiguous masks by rebuilding them.
  const rebuilt = bits === 0 ? 0 : (0xffffffff << (32 - bits)) >>> 0;
  return rebuilt === mask ? bits : undefined;
}

/** True when `remote` and `local` are IPv4 addresses inside the same non-trivial subnet. */
export function sameIpv4Subnet(remote: string, local: string, netmask: string): boolean {
  const remoteValue = ipv4ToUint(remote);
  const localValue = ipv4ToUint(local);
  const bits = netmaskBits(netmask);
  if (remoteValue === undefined || localValue === undefined || bits === undefined || bits < 8 || bits > 30) {
    return false;
  }
  const mask = bits === 0 ? 0 : (0xffffffff << (32 - bits)) >>> 0;
  return ((remoteValue & mask) >>> 0) === ((localValue & mask) >>> 0);
}

/** True for IPv6 literals inside fe80::/10 (link-local: first hextet 0xfe80..0xfebf). */
function isIpv6LinkLocal(host: string): boolean {
  if (net.isIP(host) !== 6) {
    return false;
  }
  const colon = host.indexOf(':');
  if (colon <= 0) {
    return false;
  }
  const firstHextet = Number.parseInt(host.slice(0, colon), 16);
  return Number.isFinite(firstHextet) && firstHextet >= 0xfe80 && firstHextet <= 0xfebf;
}

function isUsableDirectEndpointHost(host: string): boolean {
  if (!host || host.length > 255 || /[\s%\x00-\x1f]/.test(host)) {
    return false;
  }
  const lower = host.toLowerCase();
  if (lower === '::' || lower === '0.0.0.0' || lower.startsWith('169.254.') || isIpv6LinkLocal(lower) || lower.startsWith('ff')) {
    return false;
  }
  if (net.isIP(lower) !== 0) {
    return true;
  }
  return /^[a-z0-9](?:[a-z0-9.-]*[a-z0-9])?$/i.test(lower);
}

function isUsableEndpointHost(host: string): boolean {
  if (!host || host.length > 255 || /[\s%\x00-\x1f]/.test(host)) {
    return false;
  }
  const lower = host.toLowerCase();
  if (lower === '::1' || lower === '::' || lower === '0.0.0.0' || lower.startsWith('127.') ||
      lower.startsWith('169.254.') || isIpv6LinkLocal(lower) || lower.startsWith('ff')) {
    return false;
  }
  return net.isIP(lower) !== 0;
}

/** Extract the host (IPv4, IPv6 without brackets, or hostname) from a direct endpoint URL. */
export function extractDirectEndpointHost(directEndpoint: string | undefined): string | undefined {
  const raw = directEndpoint?.trim();
  if (!raw) {
    return undefined;
  }
  // Bare IPv6 literals (bracketed or not, with or without a scheme) are validated with net.isIP
  // before URL parsing: `new URL('ws://fe80::1')` throws and a naive fallback would truncate the
  // address to its first hextet, bypassing link-local fe80::/10 filtering.
  const literal = raw.startsWith('[') && raw.endsWith(']') ? raw.slice(1, -1) : raw;
  if (net.isIP(literal) !== 0) {
    return isUsableDirectEndpointHost(literal) ? literal : undefined;
  }
  let host: string | undefined;
  try {
    const url = new URL(raw.includes('://') ? raw : `ws://${raw}`);
    host = url.hostname;
  } catch {
    const match = /^\[([^\]]+)\](?::\d+)?(?:\/.*)?$/.exec(raw) ?? /^([^/:]+)(?::\d+)?(?:\/.*)?$/.exec(raw);
    host = match?.[1];
  }
  if (!host) {
    return undefined;
  }
  if (host.startsWith('[') && host.endsWith(']')) {
    host = host.slice(1, -1);
  }
  return isUsableDirectEndpointHost(host) ? host : undefined;
}

export function isVirtualAdapterName(interfaceName: string | undefined): boolean {
  return Boolean(interfaceName && VIRTUAL_ADAPTER_PATTERN.test(interfaceName));
}

export interface NativeStreamTarget {
  host: string;
  kind: EndpointKind | 'direct';
  interfaceName?: string;
  sameSubnet?: boolean;
  priority?: number;
}

export interface NativeStreamTargetSelection {
  directEndpoint?: string;
  endpoints?: readonly NetworkEndpoint[];
  localIpv4?: readonly LocalIpv4Interface[];
}

function isSameSubnet(host: string, localIpv4: readonly LocalIpv4Interface[]): boolean {
  if (net.isIP(host) !== 4) {
    return false;
  }
  return localIpv4.some((item) => sameIpv4Subnet(host, item.address, item.netmask));
}

/**
 * Choose the best direct UDP target for the native viewer:
 * 1. The host of an already-connected `session.directEndpoint` (verified reachable).
 * 2. A same-subnet `ipv4_lan` endpoint (highest priority).
 * 3. Any other `ipv4_lan`, then `easytier`, `tailscale`, and finally public `ipv6`.
 * Virtual adapters (Hyper-V / WSL / Teredo / VM / Docker / loopback) are filtered out.
 */
export function selectNativeStreamTarget(selection: NativeStreamTargetSelection): NativeStreamTarget | undefined {
  const localIpv4 = selection.localIpv4 ?? [];
  const directHost = extractDirectEndpointHost(selection.directEndpoint);
  if (directHost) {
    return {
      host: directHost,
      kind: 'direct',
      ...(isSameSubnet(directHost, localIpv4) ? { sameSubnet: true } : {}),
    };
  }

  const seen = new Set<string>();
  const candidates: Array<NativeStreamTarget & { score: number }> = [];
  for (const endpoint of selection.endpoints ?? []) {
    if (!endpoint || !DIRECT_ENDPOINT_KINDS.has(endpoint.kind)) {
      continue;
    }
    let host = typeof endpoint.host === 'string' ? endpoint.host.trim() : '';
    if (host.startsWith('[') && host.endsWith(']')) {
      // Tolerate endpoints stored with URL-style IPv6 brackets.
      host = host.slice(1, -1);
    }
    if (!isUsableEndpointHost(host)) {
      continue;
    }
    if (isVirtualAdapterName(endpoint.interfaceName)) {
      continue;
    }
    // Only public IPv6 literals are useful direct media targets.
    if (endpoint.kind === 'ipv6') {
      const lower = host.toLowerCase();
      if (lower.startsWith('fc') || lower.startsWith('fd')) {
        continue;
      }
    }
    const key = host.toLowerCase();
    if (seen.has(key)) {
      continue;
    }
    seen.add(key);
    const same = endpoint.kind === 'ipv4_lan' && isSameSubnet(host, localIpv4);
    candidates.push({
      host,
      kind: endpoint.kind,
      ...(endpoint.interfaceName ? { interfaceName: endpoint.interfaceName } : {}),
      ...(same ? { sameSubnet: true } : {}),
      ...(typeof endpoint.priority === 'number' ? { priority: endpoint.priority } : {}),
      score: (BASE_SCORE[endpoint.kind] ?? 0) + (same ? SAME_SUBNET_BONUS : 0),
    });
  }

  candidates.sort((a, b) =>
    (b.score - a.score) ||
    ((b.priority ?? 0) - (a.priority ?? 0)) ||
    a.host.localeCompare(b.host),
  );
  const best = candidates[0];
  if (!best) {
    return undefined;
  }
  const { score: _score, ...target } = best;
  return target;
}

export function describeNativeStreamTarget(target: NativeStreamTarget): string {
  if (target.kind === 'direct') {
    return '当前直连地址';
  }
  if (target.sameSubnet) {
    return '同网段局域网';
  }
  return target.kind;
}
