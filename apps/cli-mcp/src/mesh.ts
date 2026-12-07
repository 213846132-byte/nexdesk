import { execFile } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { promisify } from 'node:util';

export interface MeshPeerInfo {
  id: string;
  ipv4: string;
  hostname: string;
  cost: string;
  isLocal: boolean;
  isP2P: boolean;
  latencyMs: number | null;
  lossRate: string;
  rxBytes: string;
  txBytes: string;
  tunnel: string;
  natType: string;
}

export interface MeshLocalStatus {
  running: boolean;
  roomTitle?: string;
  networkName?: string;
  deviceName?: string;
  virtualIpv4?: string;
  natType?: string;
  rpcPortal?: string;
  startedAt?: string;
  pid?: number;
  peers: MeshPeerInfo[];
  executablePath?: string;
  easyTierPath?: string;
  error?: string;
}

const execFileAsync = promisify(execFile);
const repoRoot = fileURLToPath(new URL('../../../', import.meta.url));
const meshExecutable = 'NexDesk.Mesh.exe';
const vendorCore = 'vendor/easytier/easytier-windows-x86_64/easytier-core.exe';
const cliTimeoutMs = 3_000;
const natTypes = [
  'Unknown', 'OpenInternet', 'NoPAT', 'FullCone', 'Restricted', 'PortRestricted',
  'Symmetric', 'SymUdpFirewall', 'SymmetricEasyInc', 'SymmetricEasyDec',
];

function existingFile(candidates: Array<string | undefined>): string | undefined {
  for (const candidate of candidates) {
    if (!candidate) continue;
    try {
      if (fs.statSync(candidate).isFile()) return path.resolve(candidate);
    } catch {
      // An unavailable candidate should not prevent checking the rest.
    }
  }
  return undefined;
}

function localAppData(...segments: string[]): string | undefined {
  const base = process.env.LOCALAPPDATA;
  return base ? path.join(base, 'NexDesk', ...segments) : undefined;
}

export function findMeshExecutable(): string | undefined {
  const locations = [
    `native/NexDesk.Mesh/bin/Release/net6.0-windows/${meshExecutable}`,
    `native/NexDesk.Mesh/bin/Debug/net6.0-windows/${meshExecutable}`,
    `native/NexDesk.Mesh/publish-sc/${meshExecutable}`,
    `release/NexDesk-Mesh-win-x64/${meshExecutable}`,
  ];
  return existingFile([
    process.env.NEXDESK_MESH_PATH,
    ...locations.flatMap((location) => [
      path.resolve(repoRoot, location),
      path.resolve(process.cwd(), location),
    ]),
  ]);
}

export function findLocalEasyTierCore(): string | undefined {
  const names = process.platform === 'win32'
    ? ['easytier-core.exe', 'easytier-core']
    : ['easytier-core', 'easytier-core.exe'];
  return existingFile([
    process.env.NEXDESK_EASYTIER_PATH,
    localAppData('easytier', 'easytier-core.exe'),
    path.resolve(repoRoot, vendorCore),
    path.resolve(process.cwd(), vendorCore),
    ...(process.env.PATH ?? '').split(path.delimiter).filter(Boolean).flatMap((directory) =>
      names.map((name) => path.join(directory.replace(/^"|"$/g, ''), name))),
  ]);
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return value !== null && typeof value === 'object' && !Array.isArray(value);
}

function fieldText(value: unknown): string {
  return typeof value === 'string' || typeof value === 'number' ? String(value).trim() : '';
}

export function parseEasyTierPeers(rawJson: string): MeshPeerInfo[] {
  const rows: unknown = JSON.parse(rawJson.trim());
  if (!Array.isArray(rows)) {
    throw new Error('EasyTier peer list 没有返回节点数组');
  }

  return rows.filter(isRecord).map((row) => {
    const cost = fieldText(row.cost);
    const latency = Number(fieldText(row.lat_ms) || NaN);
    return {
      id: fieldText(row.id),
      ipv4: (fieldText(row.ipv4) || fieldText(row.cidr)).split('/')[0],
      hostname: fieldText(row.hostname),
      cost,
      isLocal: cost.toLowerCase() === 'local',
      isP2P: cost.toLowerCase().startsWith('p2p'),
      latencyMs: Number.isFinite(latency) ? latency : null,
      lossRate: fieldText(row.loss_rate),
      rxBytes: fieldText(row.rx_bytes),
      txBytes: fieldText(row.tx_bytes),
      tunnel: fieldText(row.tunnel_proto),
      natType: fieldText(row.nat_type),
    };
  });
}

type RunMeshCli = (executable: string, args: string[], timeoutMs: number) => Promise<string>;

interface MeshStatusOptions {
  stateFilePath?: string;
  runCli?: RunMeshCli;
  isPidAlive?: (pid: number) => boolean;
}

const runEasyTierCli: RunMeshCli = async (executable, args, timeout) => {
  const { stdout } = await execFileAsync(executable, args, { windowsHide: true, timeout });
  return stdout;
};

function isProcessAlive(pid: number): boolean {
  try {
    return process.kill(pid, 0);
  } catch (error) {
    const { code } = error as NodeJS.ErrnoException;
    // The Mesh engine runs elevated, so an unelevated controller may get access denied.
    return code === 'EPERM' || code === 'EACCES';
  }
}

function errorMessage(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}

export async function getMeshStatus(options: MeshStatusOptions = {}): Promise<MeshLocalStatus> {
  const stopped: MeshLocalStatus = {
    running: false,
    peers: [],
    executablePath: findMeshExecutable(),
    easyTierPath: findLocalEasyTierCore(),
  };
  const statePath = options.stateFilePath ?? localAppData('mesh', 'state.json');
  if (!statePath) return stopped;

  let state: unknown;
  try {
    state = JSON.parse((await fs.promises.readFile(statePath, 'utf8')).trim());
  } catch (error) {
    if ((error as NodeJS.ErrnoException).code === 'ENOENT') return stopped;
    return { ...stopped, error: `无法读取 Mesh 状态：${errorMessage(error)}` };
  }
  if (!isRecord(state)) return stopped;

  const { pid } = state;
  const isPidAlive = options.isPidAlive ?? isProcessAlive;
  if (typeof pid !== 'number' || !Number.isInteger(pid) || pid <= 0 || pid > 0x7fffffff || !isPidAlive(pid)) {
    return stopped;
  }

  const status: MeshLocalStatus = {
    ...stopped,
    running: true,
    pid,
    roomTitle: fieldText(state.roomTitle) || undefined,
    networkName: fieldText(state.networkName) || undefined,
    deviceName: fieldText(state.deviceName) || undefined,
    rpcPortal: fieldText(state.rpcPortal) || undefined,
    startedAt: fieldText(state.startedAt) || undefined,
    easyTierPath: existingFile([fieldText(state.corePath)]) ?? stopped.easyTierPath,
  };
  const cliPath = fieldText(state.cliPath);
  const { rpcPortal } = status;
  if (!cliPath || !rpcPortal) {
    return { ...status, error: 'Mesh 状态缺少 EasyTier CLI 路径或 RPC 地址' };
  }

  const runCli = options.runCli ?? runEasyTierCli;
  const query = async (group: string, action: string) =>
    runCli(cliPath, ['-p', rpcPortal, '-o', 'json', group, action], cliTimeoutMs);
  const [peers, node] = await Promise.allSettled([
    query('peer', 'list').then(parseEasyTierPeers),
    query('node', 'info').then((raw) => {
      const info: unknown = JSON.parse(raw.trim());
      if (!isRecord(info)) throw new Error('EasyTier node info 没有返回节点对象');
      return info;
    }),
  ]);

  const errors: string[] = [];
  if (peers.status === 'fulfilled') {
    status.peers = peers.value;
  } else {
    errors.push(`peer list：${errorMessage(peers.reason)}`);
  }
  const localPeer = status.peers.find((peer) => peer.isLocal);
  status.virtualIpv4 = localPeer?.ipv4 || undefined;
  status.natType = localPeer?.natType || undefined;
  if (node.status === 'fulfilled') {
    const info = node.value;
    const nat = isRecord(info.stun_info) ? fieldText(info.stun_info.udp_nat_type) : '';
    status.virtualIpv4 = fieldText(info.ipv4_addr).split('/')[0] || status.virtualIpv4;
    status.natType = (nat && (natTypes[Number(nat)] ?? nat)) || status.natType;
  } else {
    errors.push(`node info：${errorMessage(node.reason)}`);
  }
  if (errors.length) status.error = errors.join('。');
  return status;
}

export async function launchMeshUi(): Promise<{
  ok: boolean;
  launched: boolean;
  executablePath?: string;
  message: string;
}> {
  const executablePath = findMeshExecutable();
  if (!executablePath) {
    return { ok: false, launched: false, message: '找不到 NexDesk.Mesh.exe，请运行 pnpm build:mesh' };
  }
  if (process.platform !== 'win32') {
    return { ok: false, launched: false, executablePath, message: 'NexDesk 联机界面仅支持 Windows' };
  }

  try {
    // ShellExecute handles the executable's elevation manifest and leaves the GUI running.
    await execFileAsync('powershell.exe', [
      '-NoProfile', '-NonInteractive', '-Command',
      'Start-Process -FilePath $env:NEXDESK_MESH_LAUNCH_PATH -ErrorAction Stop',
    ], {
      env: { ...process.env, NEXDESK_MESH_LAUNCH_PATH: executablePath },
      windowsHide: true,
    });
    return { ok: true, launched: true, executablePath, message: '已启动 NexDesk 联机界面' };
  } catch (error) {
    return { ok: false, launched: false, executablePath, message: `启动 NexDesk 联机失败：${errorMessage(error)}` };
  }
}
