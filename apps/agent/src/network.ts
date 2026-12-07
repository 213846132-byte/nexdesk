import os from 'node:os';

import type { EndpointKind, NetworkEndpoint } from '@nexdesk/protocol';

/**
 * Result of a full local network probe.
 *
 * `endpoints` use the direct-control port, while `apolloEndpoints` expose the
 * same hosts on the Apollo/Moonlight port. Controllers use the latter to pick a
 * streaming target without a second probe round-trip.
 */
export interface NetworkProbeResult {
  endpoints: NetworkEndpoint[];
  apolloEndpoints: NetworkEndpoint[];
  hasPublicIpv6: boolean;
  hasEasyTier: boolean;
  hasTailscale: boolean;
}

export type NetworkInterfaceMap = NodeJS.Dict<os.NetworkInterfaceInfo[]>;

export function normalizeMacAddress(value: string): string | undefined {
  const mac = value.trim().toLowerCase();
  if (!/^(?:[0-9a-f]{12}|[0-9a-f]{2}([:-])(?:[0-9a-f]{2}\1){4}[0-9a-f]{2})$/.test(mac)) {
    return undefined;
  }
  const bytes = mac.replace(/[:-]/g, '');
  return bytes === '000000000000' ? undefined : bytes.match(/../g)?.join(':');
}

export function collectMacAddresses(
  interfaces: NetworkInterfaceMap = os.networkInterfaces(),
): string[] {
  const macs = new Set<string>();
  for (const addresses of Object.values(interfaces)) {
    for (const info of addresses ?? []) {
      const host = normalizeHost(info.address);
      if (info.internal || isIpv4Loopback(host) || isIpv6Loopback(host)) {
        continue;
      }
      const mac = normalizeMacAddress(info.mac);
      if (mac) {
        macs.add(mac);
      }
    }
  }
  return [...macs].sort();
}

const PRIORITY: Record<EndpointKind, number> = {
  ipv6: 100,
  ipv4_lan: 80,
  easytier: 70,
  tailscale: 65,
  relay: 10,
};

function stripScopeId(address: string): string {
  const scopeIndex = address.indexOf('%');
  return scopeIndex === -1 ? address : address.slice(0, scopeIndex);
}

function normalizeHost(address: string): string {
  return stripScopeId(address.trim()).toLowerCase();
}

function isIpv4Loopback(host: string): boolean {
  return host.startsWith('127.');
}

function isIpv4LinkLocal(host: string): boolean {
  return host.startsWith('169.254.');
}

function isIpv4FakeIp(host: string): boolean {
  // RFC 2544 / Clash Meta Fake-IP range 198.18.0.0/15
  return host.startsWith('198.18.') || host.startsWith('198.19.');
}

function isIpv4Cgnat(host: string): boolean {
  // Tailscale uses the 100.64.0.0/10 CGNAT range.
  const parts = host.split('.');
  if (parts.length !== 4 || parts[0] !== '100') {
    return false;
  }
  const second = Number(parts[1]);
  return Number.isInteger(second) && second >= 64 && second <= 127;
}

function isTailscaleIpv6(host: string): boolean {
  // Tailscale ULA prefix fd7a:115c:a1e0::/48.
  return host.startsWith('fd7a:115c:a1e0:');
}

function isIpv6Loopback(host: string): boolean {
  return host === '::1' || host === '0:0:0:0:0:0:0:1';
}

function isIpv6Unspecified(host: string): boolean {
  return host === '::' || host === '0:0:0:0:0:0:0:0';
}

function isIpv6LinkLocal(host: string): boolean {
  return /^fe[89ab][0-9a-f]:/.test(host);
}

function isIpv6UniqueLocal(host: string): boolean {
  // fc00::/7 -> fc00 .. fdff.
  return /^f[cd][0-9a-f]{2}:/.test(host);
}

function isIpv6Multicast(host: string): boolean {
  return host.startsWith('ff');
}

function isIpv4MappedIpv6(host: string): boolean {
  return host.startsWith('::ffff:');
}

function interfaceLooksTailscale(name: string): boolean {
  const lower = name.toLowerCase();
  return lower.includes('tailscale') || lower.includes('ts.net');
}

function interfaceLooksEasyTier(name: string, host: string): boolean {
  const lower = name.toLowerCase();
  const compact = lower.replace(/[\s_-]+/g, '');

  if (compact.includes('easytier') || compact.includes('nexdeskmesh')) {
    return true;
  }
  // EasyTier's TUN adapter is commonly aliased to "et", "et0", "et1"...
  // Guard against "Ethernet", which also starts with "et".
  if (compact === 'et' || /^et\d+$/.test(compact) || compact.startsWith('ettun')) {
    return true;
  }
  // Known EasyTier default virtual subnets, only trusted on TUN/TAP/VPN-like
  // interface names to avoid misclassifying an ordinary 10.x LAN.
  if (/(tun|tap|vpn)/.test(compact) && /^10\.(126|144)\./.test(host)) {
    return true;
  }
  return false;
}

interface ClassifiedAddress {
  kind: EndpointKind;
  host: string;
  interfaceName: string;
}

function classifyAddress(
  interfaceName: string,
  info: os.NetworkInterfaceInfo,
): ClassifiedAddress | undefined {
  if (info.internal) {
    return undefined;
  }

  const host = normalizeHost(info.address);
  if (!host) {
    return undefined;
  }

  // Never advertise loopback, link-local, unspecified or multicast addresses,
  // regardless of which virtual adapter they belong to.
  if (
    isIpv4Loopback(host) ||
    isIpv4LinkLocal(host) ||
    isIpv4FakeIp(host) ||
    host === '0.0.0.0' ||
    host === '255.255.255.255' ||
    isIpv6Loopback(host) ||
    isIpv6Unspecified(host) ||
    isIpv6LinkLocal(host) ||
    isIpv6Multicast(host) ||
    isIpv4MappedIpv6(host)
  ) {
    return undefined;
  }

  const isV6 = info.family === 'IPv6';

  // Tailscale must be detected before generic ULA filtering because its
  // addresses live in the fd00::/8 unique-local range.
  if (interfaceLooksTailscale(interfaceName) || isTailscaleIpv6(host) || isIpv4Cgnat(host)) {
    return { kind: 'tailscale', host, interfaceName };
  }

  if (interfaceLooksEasyTier(interfaceName, host)) {
    return { kind: 'easytier', host, interfaceName };
  }

  if (isV6) {
    if (isIpv6UniqueLocal(host)) {
      return undefined;
    }
    return { kind: 'ipv6', host, interfaceName };
  }

  return { kind: 'ipv4_lan', host, interfaceName };
}

function sortEndpoints(endpoints: NetworkEndpoint[]): NetworkEndpoint[] {
  return endpoints.slice().sort((a, b) => {
    if (b.priority !== a.priority) {
      return b.priority - a.priority;
    }
    return a.host.localeCompare(b.host);
  });
}

/**
 * Probe every local interface and produce prioritized direct-control and
 * Apollo endpoints.
 *
 * Priority order: public IPv6 (100) > LAN IPv4 (80) > EasyTier (70) >
 * Tailscale (65). The `interfaces` argument exists for deterministic tests.
 */
export function probeNetworkEndpoints(
  controlPort: number,
  apolloPort: number,
  interfaces: NetworkInterfaceMap = os.networkInterfaces(),
): NetworkProbeResult {
  const classified: ClassifiedAddress[] = [];
  const seen = new Set<string>();

  for (const [interfaceName, addresses] of Object.entries(interfaces)) {
    if (!addresses) {
      continue;
    }
    for (const info of addresses) {
      const candidate = classifyAddress(interfaceName, info);
      if (!candidate) {
        continue;
      }
      const key = `${candidate.kind}|${candidate.host}`;
      if (seen.has(key)) {
        continue;
      }
      seen.add(key);
      classified.push(candidate);
    }
  }

  const endpoints = sortEndpoints(
    classified.map((candidate) => ({
      kind: candidate.kind,
      host: candidate.host,
      port: controlPort,
      priority: PRIORITY[candidate.kind],
      interfaceName: candidate.interfaceName,
    })),
  );

  const apolloEndpoints =
    apolloPort > 0
      ? endpoints.map((endpoint) => ({ ...endpoint, port: apolloPort }))
      : [];

  return {
    endpoints,
    apolloEndpoints,
    hasPublicIpv6: endpoints.some((endpoint) => endpoint.kind === 'ipv6'),
    hasEasyTier: endpoints.some((endpoint) => endpoint.kind === 'easytier'),
    hasTailscale: endpoints.some((endpoint) => endpoint.kind === 'tailscale'),
  };
}

export function endpointPriority(kind: EndpointKind): number {
  return PRIORITY[kind];
}
