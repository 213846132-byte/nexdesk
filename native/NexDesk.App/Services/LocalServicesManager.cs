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
    private const string AgentService = "本机 Agent";
    private const string GatewayService = "控制网关";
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
    private ChildProcessJob? _job;
    private int _meshPort;

    internal RuntimeSnapshot Snapshot()
    {
        lock (_children)
        {
            var services = _children.Values.Select(child => child.Status()).Concat(
                _failures.Values.Where(failure => !_children.ContainsKey(failure.Name))).ToArray();
            return new RuntimeSnapshot(GatewayUrl, _agentUrl, ResolveRuntime(), services);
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
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            await StopCoreAsync();
            lock (_children) _failures.Clear();
            _meshPort = meshPort;
            var runtime = ResolveRuntime();
            var config = ReadConfig();
            int gatewayPort = PickPort(DefaultGatewayPort);
            int agentPort = PickPort(DefaultAgentPort);
            lock (_children)
            {
                GatewayUrl = new Uri($"http://127.0.0.1:{gatewayPort}/");
                _agentUrl = new Uri($"http://127.0.0.1:{agentPort}/api/agent/");
            }
            RequireFile(Path.Combine(runtime.Root, "apps/desktop-ui/dist/index.html"));
            StartChild(GatewayService, runtime, runtime.Gateway, ServiceEnvironment(runtime),
                "gateway", "--port", gatewayPort.ToString(), "--host", "127.0.0.1");
            await TryStartAsync(SignalingService, () => StartSignalingAsync(runtime, config, cancellationToken), cancellationToken);
            await TryStartAsync(AgentService, () => StartAgentAsync(runtime, config), cancellationToken);
            await WaitUntilReadyAsync(GatewayService, new Uri(GatewayUrl, "api/status"), cancellationToken);
        }
        catch
        {
            await StopCoreAsync();
            throw;
        }
        finally { _lifecycle.Release(); }
    }

    private Dictionary<string, string> ServiceEnvironment(RuntimeLayout runtime) => new()
    {
        ["NEXDESK_MESH_API_PORT"] = _meshPort.ToString(),
        ["NEXDESK_AGENT_API_PORT"] = _agentUrl.Port.ToString(),
        ["NEXDESK_CONFIG_DIR"] = Path.GetFullPath(ConfigDirectory()),
        ["NEXDESK_WINBRIDGE_PATH"] = runtime.Bridge,
    };

    private async Task StartSignalingAsync(RuntimeLayout runtime, ServiceConfig config, CancellationToken cancellationToken)
    {
        var server = new Uri(config.ServerUrl);
        if (!server.IsLoopback || server.Port != SignalingPort || server.Scheme != "ws" ||
            await IsListeningAsync(SignalingPort, cancellationToken)) return;

        var environment = ServiceEnvironment(runtime);
        environment["NEXDESK_HOST"] = "127.0.0.1";
        environment["NEXDESK_PORT"] = SignalingPort.ToString();
        environment["NEXDESK_DATA_DIR"] = Path.Combine(config.Directory, "server-data");
        var legacyToken = FirstValue(config.OwnerToken, Environment.GetEnvironmentVariable("NEXDESK_OWNER_TOKEN"));
        // Account tokens are validated by the signaling server's account store.
        environment["NEXDESK_OWNER_TOKEN"] = legacyToken?.StartsWith("nxa_", StringComparison.Ordinal) == false ? legacyToken : "";
        StartChild(SignalingService, runtime, runtime.Signaling, environment);
    }

    private Task StartAgentAsync(RuntimeLayout runtime, ServiceConfig config)
    {
        var environment = ServiceEnvironment(runtime);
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
        try { await start(); }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            lock (_children) _failures[name] = new ServiceStatus(name, null, null, new[] { error.Message }, true);
        }
    }

    private static string ConfigDirectory() => FirstValue(Environment.GetEnvironmentVariable("NEXDESK_CONFIG_DIR"), null)
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nexdesk");

    internal static ServiceConfig ReadConfig(string? gatewayServerUrl = null)
    {
        string configDir = Path.GetFullPath(ConfigDirectory());
        string path = Path.Combine(configDir, "config.json");

        string? configuredUrl = null;
        string? configuredToken = null;
        bool signedOut = false;
        if (File.Exists(path))
        {
            try
            {
                using var config = JsonDocument.Parse(File.ReadAllText(path));
                configuredUrl = GetString(config.RootElement, "serverUrl");
                configuredToken = GetString(config.RootElement, "ownerToken");
                signedOut = config.RootElement.TryGetProperty("ownerToken", out var token) &&
                    token.ValueKind == JsonValueKind.Null;
            }
            catch (Exception error) when (error is IOException or JsonException or InvalidOperationException)
            {
                throw new InvalidOperationException($"无法读取 NexDesk 配置文件：{path}。请检查文件是否为有效的 JSON 对象。", error);
            }
        }

        string url = FirstValue(gatewayServerUrl, FirstValue(Environment.GetEnvironmentVariable("NEXDESK_SERVER"), configuredUrl))
            ?? $"ws://127.0.0.1:{SignalingPort}/ws";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var server) ||
            server.Scheme is not ("ws" or "wss") || string.IsNullOrEmpty(server.Host) ||
            !string.IsNullOrEmpty(server.UserInfo))
            throw new InvalidOperationException("NexDesk 信令地址必须是有效的 ws:// 或 wss:// 地址。");

        var environmentToken = Environment.GetEnvironmentVariable("NEXDESK_OWNER_TOKEN");
        bool savedAccount = configuredToken?.StartsWith("nxa_", StringComparison.Ordinal) == true;
        var ownerToken = signedOut ? null : gatewayServerUrl != null && configuredUrl == gatewayServerUrl && configuredToken != null
            ? configuredToken.Trim() :
            savedAccount && (configuredUrl == null || configuredUrl.Trim() == url) ? configuredToken!.Trim() :
            FirstValue(environmentToken, savedAccount ? null : configuredToken);
        return new ServiceConfig(configDir, url, ownerToken);
    }

    private static string? GetString(JsonElement config, string name) =>
        config.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static string? FirstValue(string? first, string? second) =>
        !string.IsNullOrWhiteSpace(first) ? first.Trim() :
        !string.IsNullOrWhiteSpace(second) ? second.Trim() : null;

    private static RuntimeLayout ResolveRuntime()
    {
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
            lock (_children)
                if (!_children.ContainsKey(name)) process.Dispose();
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
                if (_children.TryGetValue(name, out var child) && child.Process.HasExited)
                {
                    var status = child.Status();
                    throw new InvalidOperationException($"{name}已退出（代码 {status.ExitCode}）。{status.Stderr.LastOrDefault()}");
                }
                if (await IsReadyAsync(url, deadline.Token)) return;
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
        await _lifecycle.WaitAsync();
        try { await StopCoreAsync(); }
        finally
        {
            _meshPort = 0;
            _lifecycle.Release();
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
            await StopChildAsync(AgentService);
            await EnsureAgentPortAvailableAsync(cancellationToken);

            // Keep the Gateway alive while it proxies the repair response.
            if (!resetIdentity) await StopChildAsync(SignalingService);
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
                foreach (string identity in IdentityFiles(runtime, config.Directory).Where(File.Exists))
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

    private static IEnumerable<string> IdentityFiles(RuntimeLayout runtime, string configDir)
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string defaultAgentDir = Path.Combine(appData, "NexDesk", "agent");
        string configuredAgentDir = Environment.GetEnvironmentVariable("NEXDESK_AGENT_DATA_DIR") ?? defaultAgentDir;
        string directory = Path.GetFullPath(configuredAgentDir, runtime.Root);
        yield return Path.Combine(configDir, "agent-identity.json");
        foreach (string name in new[] { "identity.json", "device-id", "device-id.json", "deviceId", "deviceId.json" })
            yield return Path.Combine(directory, name);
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

    internal sealed record ServiceConfig(string Directory, string ServerUrl, string? OwnerToken);
    internal sealed record RuntimeSnapshot(Uri GatewayUrl, Uri AgentUrl, RuntimeLayout Paths, ServiceStatus[] Services);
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
