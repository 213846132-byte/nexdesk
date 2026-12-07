using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace NexDesk.Mesh.Core
{
    public enum EngineState
    {
        Stopped,
        Starting,
        Running,
        Stopping,
        Faulted,
    }

    public sealed class PeerSnapshot
    {
        public string Id { get; init; } = string.Empty;
        public string Ipv4 { get; init; } = string.Empty;
        public string Hostname { get; init; } = string.Empty;
        public string Cost { get; init; } = string.Empty;
        public double? LatencyMs { get; init; }
        public string LossRate { get; init; } = "-";
        public string RxBytes { get; init; } = "-";
        public string TxBytes { get; init; } = "-";
        public string Tunnel { get; init; } = "-";
        public string NatType { get; init; } = string.Empty;
        public string Version { get; init; } = string.Empty;
        public bool IsLocal => string.Equals(Cost, "Local", StringComparison.OrdinalIgnoreCase);
        public bool IsP2P => Cost.StartsWith("p2p", StringComparison.OrdinalIgnoreCase);
    }

    public sealed class NodeSnapshot
    {
        public string PeerId { get; init; } = string.Empty;
        public string Ipv4Cidr { get; init; } = string.Empty;
        public string Hostname { get; init; } = string.Empty;
        public int UdpNatType { get; init; }
        public int TcpNatType { get; init; }
        public List<string> PublicIps { get; init; } = new();
        public List<string> Listeners { get; init; } = new();
        public string Version { get; init; } = string.Empty;

        public string Ipv4 => Ipv4Cidr.Split('/')[0];
    }

    public sealed class MeshSnapshot
    {
        public NodeSnapshot? Node { get; init; }
        public List<PeerSnapshot> Peers { get; init; } = new();
        public DateTime At { get; init; } = DateTime.Now;
    }

    /// <summary>Runs easytier-core as a supervised child process and polls easytier-cli.</summary>
    public sealed class EasyTierEngine : IDisposable
    {
        public const string DeviceName = "NexDeskMesh";
        public const string InstanceName = "nexdesk-mesh";

        private static readonly Regex Ansi = new("\u001b\\[[0-9;]*[A-Za-z]", RegexOptions.Compiled);
        private static readonly string[] NoisyFragments =
        {
            "collect_peers_need_task", "token_bucket", "time.busy=", "tcp_hole_punch: new",
        };

        private readonly object _gate = new();
        private ChildProcessJob? _job;
        private Process? _process;
        private CancellationTokenSource? _pollCts;
        private EasyTierBinaries? _binaries;
        private bool _stopping;
        private readonly Queue<string> _recentErrors = new();

        public event Action<string>? LogLine;
        public event Action<EngineState, string?>? StateChanged;
        public event Action<MeshSnapshot>? SnapshotReceived;

        public EngineState State { get; private set; } = EngineState.Stopped;
        public string RpcPortal { get; private set; } = string.Empty;
        public MeshRoom? Room { get; private set; }
        public DateTime? StartedAt { get; private set; }

        public static string StateFilePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexDesk", "mesh", "state.json");

        public static string LogDirectory => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexDesk", "mesh", "logs");

        /// <summary>Build the easytier-core command line. Pure function for tests and diagnostics.</summary>
        public static List<string> BuildArguments(MeshRoom room, MeshSettings settings, int rpcPort)
        {
            var args = new List<string>
            {
                "--network-name", room.NetworkName,
                "--network-secret", room.NetworkSecret,
                "--hostname", SanitizeHostname(settings.Nickname),
                "--instance-name", InstanceName,
                "--dev-name", DeviceName,
                "--rpc-portal", $"127.0.0.1:{rpcPort}",
                "--console-log-level", "info",
            };

            if (!string.IsNullOrWhiteSpace(settings.FixedIpv4))
            {
                string fixedIp = settings.FixedIpv4.Trim();
                args.Add("--ipv4");
                args.Add(fixedIp.Contains('/') ? fixedIp : fixedIp + "/24");
            }
            else
            {
                args.Add("--dhcp");
                args.Add("--ipv4");
                args.Add(settings.Subnet);
            }

            foreach (string peer in room.Peers.Concat(settings.RelayPeers)
                         .Select(item => item.Trim())
                         .Where(item => item.Length > 0)
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                args.Add("--peers");
                args.Add(peer);
            }

            args.Add("--listeners");
            args.Add($"tcp://0.0.0.0:{settings.ListenPort}");
            args.Add("--listeners");
            args.Add($"udp://0.0.0.0:{settings.ListenPort}");

            if (settings.LatencyFirst) args.Add("--latency-first");
            if (settings.KcpProxy) args.Add("--enable-kcp-proxy");
            if (settings.MultiThread) args.Add("--multi-thread");
            if (settings.BroadcastRelay) args.Add("--enable-udp-broadcast-relay");
            if (settings.MagicDns)
            {
                args.Add("--accept-dns");
                args.Add("true");
            }
            return args;
        }

        public static string SanitizeHostname(string value)
        {
            string trimmed = (value ?? string.Empty).Trim();
            if (trimmed.Length == 0)
            {
                trimmed = Environment.MachineName;
            }
            return trimmed.Length > 32 ? trimmed.Substring(0, 32) : trimmed;
        }

        public static string QuoteArgument(string value)
        {
            if (value.Length > 0 && value.IndexOfAny(new[] { ' ', '\t', '"' }) < 0)
            {
                return value;
            }
            return "\"" + value.Replace("\\\"", "\\\\\"").Replace("\"", "\\\"") + "\"";
        }

        public void Start(EasyTierBinaries binaries, MeshRoom room, MeshSettings settings)
        {
            lock (_gate)
            {
                if (_process != null)
                {
                    throw new InvalidOperationException("组网引擎已在运行");
                }
                _stopping = false;
                _binaries = binaries;
                Room = room;
                _recentErrors.Clear();
                int rpcPort = PickRpcPort();
                RpcPortal = $"127.0.0.1:{rpcPort}";
                var args = BuildArguments(room, settings, rpcPort);

                var info = new ProcessStartInfo(binaries.CorePath)
                {
                    Arguments = string.Join(" ", args.Select(QuoteArgument)),
                    WorkingDirectory = binaries.Directory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };

                SetState(EngineState.Starting, null);
                Emit($"[NexDesk] 启动 EasyTier：房间「{room.Title}」 网络 {room.NetworkName}  RPC {RpcPortal}");
                Emit("[NexDesk] 参数：" + string.Join(" ", args.Select((item, index) =>
                    index > 0 && args[index - 1] == "--network-secret" ? "******" : QuoteArgument(item))));

                var process = new Process { StartInfo = info, EnableRaisingEvents = true };
                process.OutputDataReceived += (_, e) => HandleOutput(e.Data);
                process.ErrorDataReceived += (_, e) => HandleOutput(e.Data);
                process.Exited += (_, _) => HandleExit(process);
                if (!process.Start())
                {
                    SetState(EngineState.Faulted, "无法启动 easytier-core.exe");
                    return;
                }
                try
                {
                    _job ??= new ChildProcessJob();
                    _job.Add(process);
                }
                catch (Exception error)
                {
                    Emit("[NexDesk] 警告：无法把引擎加入作业对象：" + error.Message);
                }
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                _process = process;
                StartedAt = DateTime.Now;
                WriteStateFile(room, binaries, process.Id);

                _pollCts = new CancellationTokenSource();
                _ = PollLoopAsync(_pollCts.Token);
            }
        }

        public async Task StopAsync()
        {
            Process? process;
            lock (_gate)
            {
                process = _process;
                if (process == null)
                {
                    return;
                }
                _stopping = true;
                _pollCts?.Cancel();
            }
            SetState(EngineState.Stopping, null);
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(true);
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
            }
            catch (Exception error)
            {
                Emit("[NexDesk] 停止引擎时出错：" + error.Message);
            }
            Cleanup();
            SetState(EngineState.Stopped, null);
        }

        public async Task<MeshSnapshot?> QueryAsync(CancellationToken cancellationToken)
        {
            if (_binaries == null || string.IsNullOrEmpty(RpcPortal))
            {
                return null;
            }
            string? peerJson = await RunCliAsync(_binaries.CliPath, RpcPortal, "peer list", cancellationToken).ConfigureAwait(false);
            string? nodeJson = await RunCliAsync(_binaries.CliPath, RpcPortal, "node info", cancellationToken).ConfigureAwait(false);
            if (peerJson == null && nodeJson == null)
            {
                return null;
            }
            return new MeshSnapshot
            {
                Node = nodeJson != null ? ParseNode(nodeJson) : null,
                Peers = peerJson != null ? ParsePeers(peerJson) : new List<PeerSnapshot>(),
            };
        }

        public static async Task<string?> RunCliAsync(string cliPath, string rpcPortal, string command, CancellationToken cancellationToken)
        {
            try
            {
                var info = new ProcessStartInfo(cliPath, $"-p {rpcPortal} -o json {command}")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                };
                using var process = Process.Start(info);
                if (process == null)
                {
                    return null;
                }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                var outputTask = process.StandardOutput.ReadToEndAsync();
                try
                {
                    await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    try { process.Kill(true); } catch { /* already gone */ }
                    return null;
                }
                string output = await outputTask.ConfigureAwait(false);
                return process.ExitCode == 0 && output.TrimStart().Length > 0 && (output.TrimStart()[0] is '[' or '{') ? output : null;
            }
            catch
            {
                return null;
            }
        }

        public static List<PeerSnapshot> ParsePeers(string json)
        {
            var list = new List<PeerSnapshot>();
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return list;
            }
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                string Str(string name) => item.TryGetProperty(name, out var value)
                    ? (value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : value.ToString())
                    : string.Empty;

                string ipv4 = Str("ipv4");
                if (ipv4.Length == 0)
                {
                    ipv4 = Str("cidr").Split('/')[0];
                }
                double? latency = double.TryParse(Str("lat_ms"), NumberStyles.Float, CultureInfo.InvariantCulture, out double ms) ? ms : null;
                list.Add(new PeerSnapshot
                {
                    Id = Str("id"),
                    Ipv4 = ipv4.Split('/')[0],
                    Hostname = Str("hostname"),
                    Cost = Str("cost"),
                    LatencyMs = latency,
                    LossRate = Str("loss_rate"),
                    RxBytes = Str("rx_bytes"),
                    TxBytes = Str("tx_bytes"),
                    Tunnel = Str("tunnel_proto"),
                    NatType = Str("nat_type"),
                    Version = Str("version"),
                });
            }
            return list;
        }

        public static NodeSnapshot ParseNode(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string Str(JsonElement element, string name) => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? string.Empty
                : element.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Number ? value.ToString() : string.Empty;

            int udpNat = 0, tcpNat = 0;
            var publicIps = new List<string>();
            if (root.TryGetProperty("stun_info", out var stun) && stun.ValueKind == JsonValueKind.Object)
            {
                if (stun.TryGetProperty("udp_nat_type", out var udp) && udp.ValueKind == JsonValueKind.Number) udpNat = udp.GetInt32();
                if (stun.TryGetProperty("tcp_nat_type", out var tcp) && tcp.ValueKind == JsonValueKind.Number) tcpNat = tcp.GetInt32();
                if (stun.TryGetProperty("public_ip", out var ips) && ips.ValueKind == JsonValueKind.Array)
                {
                    publicIps.AddRange(ips.EnumerateArray().Select(ip => ip.GetString() ?? string.Empty).Where(ip => ip.Length > 0));
                }
            }
            var listeners = new List<string>();
            if (root.TryGetProperty("listeners", out var listenerArray) && listenerArray.ValueKind == JsonValueKind.Array)
            {
                listeners.AddRange(listenerArray.EnumerateArray().Select(item => item.GetString() ?? string.Empty).Where(item => item.Length > 0));
            }
            return new NodeSnapshot
            {
                PeerId = Str(root, "peer_id"),
                Ipv4Cidr = Str(root, "ipv4_addr"),
                Hostname = Str(root, "hostname"),
                UdpNatType = udpNat,
                TcpNatType = tcpNat,
                PublicIps = publicIps,
                Listeners = listeners,
                Version = Str(root, "version"),
            };
        }

        public string RecentErrorSummary()
        {
            lock (_recentErrors)
            {
                return string.Join(Environment.NewLine, _recentErrors);
            }
        }

        private async Task PollLoopAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(1200, cancellationToken).ContinueWith(_ => { }).ConfigureAwait(false);
            while (!cancellationToken.IsCancellationRequested)
            {
                var snapshot = await QueryAsync(cancellationToken).ConfigureAwait(false);
                if (snapshot != null && !cancellationToken.IsCancellationRequested)
                {
                    if (State == EngineState.Starting)
                    {
                        SetState(EngineState.Running, null);
                    }
                    SnapshotReceived?.Invoke(snapshot);
                }
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private void HandleOutput(string? line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return;
            }
            string clean = Ansi.Replace(line, string.Empty).TrimEnd();
            if (NoisyFragments.Any(fragment => clean.Contains(fragment, StringComparison.Ordinal)))
            {
                return;
            }
            if (clean.Contains("ERROR", StringComparison.Ordinal) || clean.Contains("error", StringComparison.Ordinal) ||
                clean.Contains("panicked", StringComparison.Ordinal))
            {
                lock (_recentErrors)
                {
                    _recentErrors.Enqueue(clean.Length > 300 ? clean.Substring(0, 300) : clean);
                    while (_recentErrors.Count > 6)
                    {
                        _recentErrors.Dequeue();
                    }
                }
            }
            Emit(clean);
        }

        private void HandleExit(Process process)
        {
            int code;
            try { code = process.ExitCode; } catch { code = -1; }
            bool expected;
            lock (_gate)
            {
                expected = _stopping || !ReferenceEquals(_process, process);
            }
            if (expected)
            {
                return;
            }
            Emit($"[NexDesk] EasyTier 意外退出（代码 {code}）");
            Cleanup();
            string summary = RecentErrorSummary();
            SetState(EngineState.Faulted, string.IsNullOrWhiteSpace(summary) ? $"引擎退出，代码 {code}" : summary);
        }

        private void Cleanup()
        {
            lock (_gate)
            {
                _pollCts?.Cancel();
                _pollCts?.Dispose();
                _pollCts = null;
                _process?.Dispose();
                _process = null;
                StartedAt = null;
            }
            try { File.Delete(StateFilePath); } catch { /* best effort */ }
        }

        private void WriteStateFile(MeshRoom room, EasyTierBinaries binaries, int pid)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(StateFilePath)!);
                var state = new
                {
                    pid,
                    guiPid = Environment.ProcessId,
                    rpcPortal = RpcPortal,
                    cliPath = binaries.CliPath,
                    corePath = binaries.CorePath,
                    deviceName = DeviceName,
                    roomTitle = room.Title,
                    networkName = room.NetworkName,
                    startedAt = DateTime.Now.ToString("o"),
                };
                File.WriteAllText(StateFilePath, JsonSerializer.Serialize(state, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                }), new UTF8Encoding(false));
            }
            catch
            {
                // State file is only a convenience for the NexDesk CLI.
            }
        }

        private void Emit(string line)
        {
            string stamped = line.StartsWith("20", StringComparison.Ordinal) ? line : $"{DateTime.Now:HH:mm:ss} {line}";
            LogLine?.Invoke(stamped);
            try
            {
                Directory.CreateDirectory(LogDirectory);
                File.AppendAllText(Path.Combine(LogDirectory, $"easytier-{DateTime.Now:yyyyMMdd}.log"), stamped + Environment.NewLine);
            }
            catch
            {
                // Logging must never break the engine.
            }
        }

        private void SetState(EngineState state, string? reason)
        {
            State = state;
            StateChanged?.Invoke(state, reason);
        }

        private static int PickRpcPort()
        {
            foreach (int preferred in new[] { 15890, 15891, 15892 })
            {
                if (IsPortFree(preferred))
                {
                    return preferred;
                }
            }
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private static bool IsPortFree(int port)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                listener.Stop();
                return true;
            }
            catch
            {
                return false;
            }
        }

        public void Dispose()
        {
            try
            {
                lock (_gate)
                {
                    _stopping = true;
                    _pollCts?.Cancel();
                    if (_process is { HasExited: false })
                    {
                        _process.Kill(true);
                    }
                }
            }
            catch
            {
                // Process already gone.
            }
            Cleanup();
            _job?.Dispose();
        }
    }
}
