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
    private const int SignalingPort = 18790;
    private const int DefaultAgentPort = 18794;
    internal Uri GatewayUrl { get; private set; } = new($"http://127.0.0.1:{DefaultGatewayPort}/");
    private Uri _agentUrl = new($"http://127.0.0.1:{DefaultAgentPort}/api/agent/");
    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromMilliseconds(700),
    };

    private readonly List<(string Name, Process Process)> _children = new();
    private readonly Queue<string> _errors = new();
    private ChildProcessJob? _job;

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
        await StopAsync();
        lock (_errors) _errors.Clear();

        try
        {
            var runtime = ResolveRuntime();
            var (configDir, serverUrl, ownerToken) = ReadConfig();
            var server = new Uri(serverUrl);
            bool localServer = server.Port == SignalingPort &&
                (server.Host == "127.0.0.1" || server.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));

            int gatewayPort = PickPort(DefaultGatewayPort);
            int agentPort = await IsListeningAsync(DefaultAgentPort, cancellationToken) ? DefaultAgentPort : PickPort(DefaultAgentPort);
            GatewayUrl = new Uri($"http://127.0.0.1:{gatewayPort}/");
            _agentUrl = new Uri($"http://127.0.0.1:{agentPort}/api/agent/");

            var common = new Dictionary<string, string>
            {
                ["NEXDESK_MESH_API_PORT"] = meshPort.ToString(),
                ["NEXDESK_AGENT_API_PORT"] = agentPort.ToString(),
                ["NEXDESK_WINBRIDGE_PATH"] = runtime.Bridge,
            };

            if (localServer && !await IsListeningAsync(SignalingPort, cancellationToken))
            {
                var signalingEnvironment = new Dictionary<string, string>(common)
                {
                    ["NEXDESK_HOST"] = "127.0.0.1",
                    ["NEXDESK_PORT"] = SignalingPort.ToString(),
                    ["NEXDESK_DATA_DIR"] = Path.Combine(configDir, "server-data"),
                };
                var legacyToken = Environment.GetEnvironmentVariable("NEXDESK_OWNER_TOKEN")?.Trim();
                if (legacyToken?.StartsWith("nxa_", StringComparison.Ordinal) == true) legacyToken = null;
                if (ownerToken != null && !ownerToken.StartsWith("nxa_", StringComparison.Ordinal))
                    legacyToken = ownerToken;
                // Account tokens must be resolved by the persisted account store.
                signalingEnvironment["NEXDESK_OWNER_TOKEN"] = legacyToken ?? "";
                StartChild("信令服务", runtime, runtime.Signaling, signalingEnvironment);
            }

            // Always start our own version-matched Gateway so WebView2 never attaches to a stale legacy listener.
            StartChild("控制网关", runtime, runtime.Gateway, common,
                "gateway", "--port", gatewayPort.ToString(), "--host", "127.0.0.1");

            if (!await IsListeningAsync(agentPort, cancellationToken))
            {
                var agentEnvironment = new Dictionary<string, string>(common)
                {
                    ["NEXDESK_AUTO_APPROVE"] = "0",
                };
                if (EasyTierLocator.Find() is { } easyTier)
                    agentEnvironment["NEXDESK_EASYTIER_PATH"] = easyTier.CorePath;

                agentEnvironment["NEXDESK_OWNER_TOKEN"] = ownerToken ?? "";
                StartChild("本机 Agent", runtime, runtime.Agent, agentEnvironment,
                    "--mode", ownerToken != null ? "owned" : "assist",
                    "--server", serverUrl, "--local-api-port", agentPort.ToString());
            }

            await WaitUntilReadyAsync(localServer, cancellationToken);
        }
        catch (Exception error)
        {
            await StopAsync();
            if (error is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;

            string details;
            lock (_errors) details = string.Join(Environment.NewLine, _errors.TakeLast(8));
            throw new InvalidOperationException(
                string.IsNullOrEmpty(details) ? error.Message : error.Message + Environment.NewLine + details, error);
        }
    }

    private static (string ConfigDir, string ServerUrl, string? OwnerToken) ReadConfig()
    {
        string? configDir = Environment.GetEnvironmentVariable("NEXDESK_CONFIG_DIR")?.Trim();
        if (string.IsNullOrEmpty(configDir))
            configDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nexdesk");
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

        string url = FirstValue(Environment.GetEnvironmentVariable("NEXDESK_SERVER"), configuredUrl)
            ?? $"ws://127.0.0.1:{SignalingPort}/ws";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var server) ||
            server.Scheme is not ("ws" or "wss") || string.IsNullOrEmpty(server.Host) ||
            !string.IsNullOrEmpty(server.UserInfo))
            throw new InvalidOperationException("NexDesk 信令地址必须是有效的 ws:// 或 wss:// 地址。");

        var environmentToken = Environment.GetEnvironmentVariable("NEXDESK_OWNER_TOKEN");
        bool savedAccount = configuredToken?.StartsWith("nxa_", StringComparison.Ordinal) == true;
        var ownerToken = signedOut ? null :
            savedAccount && (configuredUrl == null || configuredUrl.Trim() == url) ? configuredToken!.Trim() :
            FirstValue(environmentToken, savedAccount ? null : configuredToken);
        return (configDir, url, ownerToken);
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
        bool packaged = Directory.Exists(bundled);
        var root = new DirectoryInfo(packaged ? bundled : AppContext.BaseDirectory);
        while (!packaged && root != null && !File.Exists(Path.Combine(root.FullName, "pnpm-workspace.yaml")))
            root = root.Parent;
        if (root == null)
            throw new DirectoryNotFoundException("找不到 NexDesk 工作区或程序旁的 runtime 目录。");

        string Required(string relativePath)
        {
            string fullPath = Path.Combine(root.FullName, relativePath);
            return File.Exists(fullPath) ? fullPath
                : throw new FileNotFoundException($"缺少运行文件：{fullPath}。请重新完整解压或运行 start-nexdesk.ps1 构建。");
        }

        string bundledNode = Path.Combine(bundled, "node.exe");
        string? node = File.Exists(bundledNode) ? bundledNode :
            (Environment.GetEnvironmentVariable("PATH") ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Select(entry => Path.Combine(entry.Trim().Trim('"'), "node.exe"))
                .FirstOrDefault(File.Exists);
        if (node == null)
            throw new FileNotFoundException("找不到 Node.js，请安装 Node.js 22 或使用带 Node.js 的 NexDesk 便携包。");

        Required("apps/desktop-ui/dist/index.html");
        string? bridgeOverride = Environment.GetEnvironmentVariable("NEXDESK_WINBRIDGE_PATH")?.Trim();
        string bridge = File.Exists(bridgeOverride) ? Path.GetFullPath(bridgeOverride!) :
            Required(packaged ? "NexDesk.WinBridge.exe" : "native/NexDesk.WinBridge/bin/Release/net6.0-windows/NexDesk.WinBridge.exe");
        return new RuntimeLayout(root.FullName, node, bridge,
            Required("apps/signaling-server/dist/index.js"),
            Required("apps/cli-mcp/dist/cli.js"),
            Required("apps/agent/dist/index.js"));
    }

    private void StartChild(string name, RuntimeLayout runtime, string entry, Dictionary<string, string> environment, params string[] arguments)
    {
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
        process.OutputDataReceived += (_, _) => { }; // Drain stdout. The Agent prints assist credentials there.
        process.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            lock (_errors)
            {
                if (_errors.Count >= 40) _errors.Dequeue();
                _errors.Enqueue($"[{name}] {e.Data[..Math.Min(e.Data.Length, 800)]}");
            }
        };
        try
        {
            if (!process.Start()) throw new InvalidOperationException($"无法启动{name}。");
            _children.Add((name, process));
            _job.Add(process);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        catch
        {
            if (!_children.Any(child => child.Process == process)) process.Dispose();
            throw;
        }
    }

    private async Task WaitUntilReadyAsync(bool localServer, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        var pending = new List<(string Name, Uri Url)>
        {
            ("控制网关", new Uri(GatewayUrl, "api/status")),
            ("本机 Agent", new Uri(_agentUrl, "status")),
        };
        if (localServer) pending.Add(("信令服务", new Uri($"http://127.0.0.1:{SignalingPort}/health")));

        try
        {
            while (pending.Count > 0)
            {
                foreach (var (name, process) in _children)
                {
                    if (process.HasExited)
                        throw new InvalidOperationException($"{name}已退出（代码 {process.ExitCode}）。");
                }
                var results = await Task.WhenAll(pending.Select(item => IsReadyAsync(item.Url, deadline.Token)));
                for (int index = pending.Count - 1; index >= 0; index--)
                    if (results[index]) pending.RemoveAt(index);
                if (pending.Count > 0) await Task.Delay(200, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"本机服务启动超时：{string.Join("、", pending.Select(item => item.Name))}。");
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
        if (_children.Exists(child => child.Name == "本机 Agent" && !child.Process.HasExited))
        {
            try
            {
                using var response = await Http.PostAsync(new Uri(_agentUrl, "revoke"), null);
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) { }
        }

        _job?.Dispose();
        _job = null;

        foreach (var (_, process) in _children)
        {
            using (process)
            {
                try
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
                }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
                catch (TimeoutException) { }
            }
        }
        _children.Clear();
    }

    private sealed record RuntimeLayout(string Root, string Node, string Bridge, string Signaling, string Gateway, string Agent);
}
