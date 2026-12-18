using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NexDesk.Mesh.Core;

namespace NexDesk.App.Services;

internal sealed class LocalServicesManager
{
    internal const int DefaultGatewayPort = 18792;
    internal const int SignalingPort = 18790;
    internal const int DefaultAgentPort = 18794;
    internal const string AgentService = "本机 Agent";
    internal const string GatewayService = "控制网关";
    private const string SignalingService = "信令服务";
    internal Uri GatewayUrl { get; private set; } = new($"http://127.0.0.1:{DefaultGatewayPort}/");
    private Uri _agentUrl = new($"http://127.0.0.1:{DefaultAgentPort}/api/agent/");
    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromMilliseconds(700),
    };

    private readonly SemaphoreSlim _lifecycle = new(1);
    private readonly Dictionary<string, ChildService> _children = new();
    private readonly Dictionary<string, ServiceStatus> _failures = new();
    private readonly Dictionary<string, RecoveryStatus> _recovery = new();
    private readonly RuntimeLayout? _runtime;
    private ChildProcessJob? _job;
    private CancellationTokenSource? _monitorCancellation;
    private Task? _monitor;
    private ServiceConfig? _config;
    private int _meshPort;

    internal LocalServicesManager(RuntimeLayout? runtime = null) => _runtime = runtime;

    internal RuntimeSnapshot Snapshot()
    {
        lock (_children)
        {
            var services = _children.Values.Select(child => child.Status()).Concat(
                _failures.Values.Where(failure => !_children.ContainsKey(failure.Name))).ToArray();
            return new RuntimeSnapshot(GatewayUrl, _agentUrl, ResolveRuntime(), services,
                _config?.ServerUrl, _recovery.ToDictionary(pair => pair.Key, pair => pair.Value));
        }
    }

    private static int PickPort(int preferred)
    {
        try
        {
            var probe = new TcpListener(IPAddress.Loopback, preferred);
            probe.Start();
            probe.Stop();
            return preferred;
        }
        catch (SocketException)
        {
            var ephemeral = new TcpListener(IPAddress.Loopback, 0);
            ephemeral.Start();
            int port = ((IPEndPoint)ephemeral.LocalEndpoint).Port;
            ephemeral.Stop();
            return port;
        }
    }

    public async Task StartAsync(int meshPort, CancellationToken cancellationToken)
    {
        await StopMonitoringAsync();
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            await StopCoreAsync();
            _meshPort = meshPort;
            var runtime = ResolveRuntime();
            lock (_children)
            {
                _failures.Clear();
                _recovery.Clear();
                _config = null;
            }
            var config = DesktopSignalingConfig.Read(runtime.Root);
            DesktopSignalingConfig.Prepare(config);
            int gatewayPort = PickPort(DefaultGatewayPort);
            int agentPort = PickPort(DefaultAgentPort);
            lock (_children)
            {
                _config = config;
                GatewayUrl = new Uri($"http://127.0.0.1:{gatewayPort}/");
                _agentUrl = new Uri($"http://127.0.0.1:{agentPort}/api/agent/");
            }
            await TryStartAsync(SignalingService, () => StartSignalingAsync(runtime, config, cancellationToken), cancellationToken);
            await TryStartAsync(GatewayService, () => StartGatewayAsync(runtime, config), cancellationToken);
            await TryStartAsync(AgentService, () => StartAgentAsync(runtime, config), cancellationToken);
            _monitorCancellation = new();
            var monitoringToken = _monitorCancellation.Token;
            _monitor = Task.Run(() => MonitorAsync(monitoringToken), monitoringToken);
            await WaitUntilReadyAsync(GatewayService, new Uri(GatewayUrl, "api/status"), cancellationToken);
        }
        finally { _lifecycle.Release(); }
    }

    private Dictionary<string, string> ServiceEnvironment(RuntimeLayout runtime, ServiceConfig config) => new()
    {
        ["NEXDESK_MESH_API_PORT"] = _meshPort.ToString(),
        ["NEXDESK_AGENT_API_PORT"] = _agentUrl.Port.ToString(),
        ["NEXDESK_CONFIG_DIR"] = config.Directory,
        ["NEXDESK_AGENT_DATA_DIR"] = config.AgentDirectory,
        ["NEXDESK_SERVER"] = config.ServerUrl,
        ["NEXDESK_OWNER_TOKEN"] = config.OwnerToken ?? "",
        ["NEXDESK_WINBRIDGE_PATH"] = runtime.Bridge,
        ["NEXDESK_STREAM_HOST_PATH"] = Path.Combine(runtime.Root, "NexDesk.Stream.Host.exe"),
        ["NEXDESK_STREAM_VIEWER_PATH"] = Path.Combine(runtime.Root, "NexDesk.Stream.Viewer.exe"),
    };

    private Task StartGatewayAsync(RuntimeLayout runtime, ServiceConfig config)
    {
        RequireFile(Path.Combine(runtime.Root, "apps/desktop-ui/dist/index.html"));
        StartChild(GatewayService, runtime, runtime.Gateway, ServiceEnvironment(runtime, config),
            "gateway", "--port", GatewayUrl.Port.ToString(), "--host", "127.0.0.1");
        return Task.CompletedTask;
    }

    private async Task StartSignalingAsync(RuntimeLayout runtime, ServiceConfig config, CancellationToken cancellationToken)
    {
        var server = new Uri(config.ServerUrl);
        if (!server.IsLoopback || server.Port != SignalingPort || server.Scheme != "ws" ||
            await IsListeningAsync(SignalingPort, cancellationToken)) return;
        await StopChildAsync(SignalingService);

        var environment = ServiceEnvironment(runtime, config);
        environment["NEXDESK_HOST"] = "127.0.0.1";
        environment["NEXDESK_PORT"] = SignalingPort.ToString();
        environment["NEXDESK_DATA_DIR"] = Path.Combine(config.Directory, "server-data");
        var legacyToken = config.OwnerToken;
        // Account tokens are validated by the signaling server's account store.
        environment["NEXDESK_OWNER_TOKEN"] = legacyToken?.StartsWith("nxa_", StringComparison.Ordinal) == false ? legacyToken : "";
        StartChild(SignalingService, runtime, runtime.Signaling, environment);
    }

    private Task StartAgentAsync(RuntimeLayout runtime, ServiceConfig config)
    {
        var environment = ServiceEnvironment(runtime, config);
        environment["NEXDESK_AUTO_APPROVE"] = "0";
        if (File.Exists(runtime.EasyTier)) environment["NEXDESK_EASYTIER_PATH"] = runtime.EasyTier;
        environment["NEXDESK_OWNER_TOKEN"] = config.OwnerToken ?? "";
        StartChild(AgentService, runtime, runtime.Agent, environment,
            "--mode", config.OwnerToken != null ? "owned" : "assist",
            "--server", config.ServerUrl, "--local-api-port", _agentUrl.Port.ToString());
        return Task.CompletedTask;
    }

    private async Task TryStartAsync(string name, Func<Task> start, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try { await start(); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_children) _failures[name] = new ServiceStatus(name, null, null, new[] { error.Message }, true);
        }
    }

    private Task MonitorAsync(CancellationToken cancellationToken) => Task.WhenAll(
        MonitorServiceAsync(GatewayService, new Uri(GatewayUrl, "api/status"), cancellationToken),
        MonitorServiceAsync(AgentService, new Uri(_agentUrl, "status"), cancellationToken));

    private async Task StopMonitoringAsync()
    {
        var cancellation = _monitorCancellation;
        if (cancellation == null) return;
        cancellation.Cancel();
        try { await _monitor!; }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            cancellation.Dispose();
            _monitorCancellation = null;
            _monitor = null;
        }
    }

    private async Task MonitorServiceAsync(string name, Uri statusUrl, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            await _lifecycle.WaitAsync(cancellationToken);
            try
            {
                bool alive = _children.TryGetValue(name, out var child) && !child.Process.HasExited;
                bool ready = alive && await IsServiceReadyAsync(name, statusUrl, cancellationToken);
                var now = DateTimeOffset.UtcNow;
                RecoveryStatus recovery;
                lock (_children)
                {
                    recovery = (_recovery.GetValueOrDefault(name) ?? new()).Observe(ready, now);
                    _recovery[name] = recovery;
                }
                if (ready || !recovery.CanRetry(now)) continue;
                lock (_children) _recovery[name] = recovery.RecordAttempt();
                await TryStartAsync(name, async () =>
                {
                    var config = DesktopSignalingConfig.Refresh(_config!);
                    var runtime = ResolveRuntime();
                    await StopChildAsync(name);
                    if (name == GatewayService) await StartGatewayAsync(runtime, config);
                    else await StartAgentAsync(runtime, config);
                    lock (_children) _config = config;
                }, cancellationToken);
            }
            finally { _lifecycle.Release(); }
        }
    }

    private static async Task<bool> IsServiceReadyAsync(string name, Uri url, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Http.Timeout);
        try
        {
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode) return false;
            using var status = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(timeout.Token),
                cancellationToken: timeout.Token);
            var root = status.RootElement;
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("serverUrl", out var server) &&
                server.ValueKind == JsonValueKind.String &&
                root.TryGetProperty(name == GatewayService ? "connectedToSignaling" : "online", out var online) &&
                online.ValueKind is JsonValueKind.True or JsonValueKind.False;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException ||
            error is OperationCanceledException && !cancellationToken.IsCancellationRequested) { return false; }
    }

    internal async Task<bool> IsGatewayReadyAsync(CancellationToken cancellationToken)
    {
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            return _children.TryGetValue(GatewayService, out var child) && !child.Process.HasExited &&
                await IsServiceReadyAsync(GatewayService, new Uri(GatewayUrl, "api/status"), cancellationToken);
        }
        finally { _lifecycle.Release(); }
    }

    private RuntimeLayout ResolveRuntime()
    {
        if (_runtime != null) return _runtime;
        string bundled = Path.Combine(AppContext.BaseDirectory, "runtime");
        DirectoryInfo? repo = new(AppContext.BaseDirectory);
        while (repo != null && !File.Exists(Path.Combine(repo.FullName, "pnpm-workspace.yaml"))) repo = repo.Parent;
        bool packaged = Directory.Exists(bundled) || repo == null;
        string root = packaged ? bundled : repo!.FullName;

        string bundledNode = Path.Combine(bundled, "node.exe");
        string node = File.Exists(bundledNode) ? bundledNode :
            (Environment.GetEnvironmentVariable("PATH") ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Select(entry => Path.Combine(entry.Trim().Trim('"'), "node.exe"))
                .FirstOrDefault(File.Exists) ?? bundledNode;
        string? bridgeOverride = Environment.GetEnvironmentVariable("NEXDESK_WINBRIDGE_PATH")?.Trim();
        string bridge = File.Exists(bridgeOverride) ? Path.GetFullPath(bridgeOverride!) :
            Path.Combine(root, packaged ? "NexDesk.WinBridge.exe" : "native/NexDesk.WinBridge/bin/Release/net6.0-windows/NexDesk.WinBridge.exe");
        return new RuntimeLayout(root, Path.Combine(AppContext.BaseDirectory, "NexDesk.exe"),
            Path.GetFullPath(node), bridge,
            EasyTierLocator.Find()?.CorePath ?? Path.Combine(EasyTierLocator.ManagedDirectory, "easytier-core.exe"),
            Path.GetFullPath(Path.Combine(root, "apps/signaling-server/dist/index.js")),
            Path.GetFullPath(Path.Combine(root, "apps/cli-mcp/dist/cli.js")),
            Path.GetFullPath(Path.Combine(root, "apps/agent/dist/index.js")));
    }

    private static void RequireFile(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"缺少运行文件：{path}。请恢复文件或重新完整解压。");
    }

    private void StartChild(string name, RuntimeLayout runtime, string entry, Dictionary<string, string> environment, params string[] arguments)
    {
        RequireFile(runtime.Node);
        RequireFile(entry);
        _job ??= new ChildProcessJob();
        var info = new ProcessStartInfo(runtime.Node)
        {
            WorkingDirectory = runtime.Root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        info.ArgumentList.Add(entry);
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        foreach (var (key, value) in environment) info.Environment[key] = value;

        var process = new Process { StartInfo = info };
        var child = new ChildService(name, process);
        process.OutputDataReceived += (_, _) => { }; // Drain stdout. The Agent prints assist credentials there.
        process.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            lock (child.Errors)
            {
                if (child.Errors.Count >= 12) child.Errors.Dequeue();
                child.Errors.Enqueue(e.Data[..Math.Min(e.Data.Length, 800)]);
            }
        };
        try
        {
            if (!process.Start()) throw new InvalidOperationException($"无法启动{name}。");
            lock (_children)
            {
                _children.Add(name, child);
                _failures.Remove(name);
            }
            _job.Add(process);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        catch
        {
            try
            {
                if (process.Id != 0 && !process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { }
            finally
            {
                lock (_children)
                {
                    if (_children.TryGetValue(name, out var registered) && ReferenceEquals(child, registered))
                        _children.Remove(name);
                    process.Dispose();
                }
            }
            throw;
        }
    }

    private async Task WaitUntilReadyAsync(string name, Uri url, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            while (true)
            {
                if (_failures.TryGetValue(name, out var failure) && failure.StartFailed)
                    throw new InvalidOperationException($"{name}启动失败。{failure.Stderr.LastOrDefault()}");
                if (_children.TryGetValue(name, out var child) && child.Process.HasExited)
                {
                    var status = child.Status();
                    throw new InvalidOperationException($"{name}已退出（代码 {status.ExitCode}）。{status.Stderr.LastOrDefault()}");
                }
                if (name == SignalingService ? await IsReadyAsync(url, deadline.Token) :
                    await IsServiceReadyAsync(name, url, deadline.Token)) return;
                await Task.Delay(200, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"{name}启动超时。");
        }
    }

    private static async Task<bool> IsReadyAsync(Uri url, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            return response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "application/json";
        }
        catch (HttpRequestException) { return false; }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }
    }

    private static async Task<bool> IsListeningAsync(int port, CancellationToken cancellationToken)
    {
        using var client = new TcpClient(AddressFamily.InterNetwork);
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port, cancellationToken);
            return true;
        }
        catch (SocketException) { return false; }
    }

    public async Task StopAsync()
    {
        await StopMonitoringAsync();
        await _lifecycle.WaitAsync();
        try { await StopCoreAsync(); }
        finally
        {
            _meshPort = 0;
            _lifecycle.Release();
        }
    }

    internal ServiceConfig CurrentConfig(string? gatewayServerUrl = null)
    {
        lock (_children)
        {
            if (_config == null) throw new InvalidOperationException("本机信令配置尚未加载。");
            return DesktopSignalingConfig.Refresh(_config, gatewayServerUrl);
        }
    }

    internal async Task RestartServicesAsync(ServiceConfig config, bool resetIdentity, CancellationToken cancellationToken)
    {
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            if (_meshPort == 0) throw new InvalidOperationException("本机服务尚未启动。");
            var runtime = ResolveRuntime();
            RequireFile(runtime.Node);
            RequireFile(runtime.Agent);
            lock (_children) _config = config;
            if (!resetIdentity && (!_children.TryGetValue(GatewayService, out var gateway) || gateway.Process.HasExited ||
                !await IsServiceReadyAsync(GatewayService, new Uri(GatewayUrl, "api/status"), cancellationToken)))
            {
                lock (_children) _recovery.Remove(GatewayService);
                await StopChildAsync(GatewayService);
                // Agent repair can proceed even if the Gateway cannot start.
                await TryStartAsync(GatewayService, () => StartGatewayAsync(runtime, config), cancellationToken);
            }
            lock (_children) _recovery.Remove(AgentService);
            await StopChildAsync(AgentService);
            await EnsureAgentPortAvailableAsync(cancellationToken);

            await StartSignalingAsync(runtime, config, cancellationToken);
            if (_children.ContainsKey(SignalingService) && !resetIdentity)
                await WaitUntilReadyAsync(SignalingService, new Uri($"http://127.0.0.1:{SignalingPort}/health"), cancellationToken);
            if (!resetIdentity)
            {
                await StartAgentAsync(runtime, config);
                await WaitUntilReadyAsync(AgentService, new Uri(_agentUrl, "status"), cancellationToken);
                return;
            }

            var identityBackups = new List<(string Original, string Backup)>();
            try
            {
                foreach (string identity in IdentityFiles(config).Where(File.Exists))
                {
                    string backup = identity + ".backup-" + Guid.NewGuid().ToString("N");
                    File.Move(identity, backup);
                    identityBackups.Add((identity, backup));
                }
                await StartAgentAsync(runtime, config);
                await WaitUntilReadyAsync(AgentService, new Uri(_agentUrl, "status"), cancellationToken);
            }
            catch
            {
                await StopChildAsync(AgentService);
                foreach (var (original, backup) in identityBackups) File.Move(backup, original, overwrite: true);
                throw;
            }
        }
        finally { _lifecycle.Release(); }
    }

    private async Task EnsureAgentPortAvailableAsync(CancellationToken cancellationToken)
    {
        if (await IsListeningAsync(_agentUrl.Port, cancellationToken))
            throw new InvalidOperationException($"端口 {_agentUrl.Port} 仍被占用。");
    }

    private static IEnumerable<string> IdentityFiles(ServiceConfig config)
    {
        yield return Path.Combine(config.Directory, "agent-identity.json");
        foreach (string name in new[] { "identity.json", "device-id", "device-id.json", "deviceId", "deviceId.json" })
            yield return Path.Combine(config.AgentDirectory, name);
    }

    private async Task StopCoreAsync()
    {
        try { await StopChildAsync(AgentService); }
        finally
        {
            _job?.Dispose();
            _job = null;
            foreach (string name in _children.Keys.ToArray()) await StopChildAsync(name);
        }
    }

    private async Task StopChildAsync(string name)
    {
        if (!_children.TryGetValue(name, out var child)) return;
        var process = child.Process;
        bool requestedStop = !process.HasExited;
        if (name == AgentService && requestedStop)
        {
            try
            {
                using var response = await Http.PostAsync(new Uri(_agentUrl, "revoke"), null);
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) { }
        }

        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (InvalidOperationException) when (process.HasExited) { }
        finally
        {
            if (process.HasExited)
            {
                lock (_children)
                {
                    if (!requestedStop) _failures[name] = child.Status();
                    _children.Remove(name);
                    process.Dispose();
                }
            }
        }
    }

    internal sealed record RuntimeSnapshot(Uri GatewayUrl, Uri AgentUrl, RuntimeLayout Paths, ServiceStatus[] Services,
        string? ServerUrl, IReadOnlyDictionary<string, RecoveryStatus> Recovery);
    internal sealed record RuntimeLayout(string Root, string App, string Node, string Bridge, string EasyTier, string Signaling, string Gateway, string Agent);
    internal sealed record ServiceStatus(string Name, int? Pid, int? ExitCode, string[] Stderr, bool StartFailed = false);

    private sealed record ChildService(string Name, Process Process)
    {
        public Queue<string> Errors { get; } = new();

        public ServiceStatus Status()
        {
            int? exitCode = Process.HasExited ? Process.ExitCode : null;
            lock (Errors) return new ServiceStatus(Name, Process.Id, exitCode, Errors.ToArray());
        }
    }
}
