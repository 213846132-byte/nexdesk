using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace NexDesk.App.Services;

internal sealed record RemoteDiagnosticCheck(
    string Id, string Label, string Status, string Detail,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Guide = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FixId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FixLabel = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FixPayload = null);

internal sealed class RemoteDiagnostics
{
    private const string FirewallRuleName = "NexDesk Direct";
    private const string CopyPaths = "copy_trust_paths";
    private const string CopyPathsLabel = "复制白名单路径";
    private const string RestartLabel = "清理残留并重启服务";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly HttpClient Loopback = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(3),
    };
    private static readonly HttpClient Health = new(new SocketsHttpHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(4),
    };
    private static readonly string PowerShell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
    private static readonly string[] SecurityProcesses =
    {
        "360tray", "360sd", "ZhuDongFangYu", "HipsTray", "HipsDaemon", "QQPCTray", "QQPCRTP", "kxetray", "KvMonXP", "wsctrlsvc",
    };

    private readonly LocalServicesManager _services;
    private readonly SemaphoreSlim _fixGate = new(1);

    public RemoteDiagnostics(LocalServicesManager services) => _services = services;

    public async Task<object> RunAsync(CancellationToken cancellationToken)
    {
        var runtime = _services.Snapshot();
        var trustPaths = new[] { runtime.Paths.App, runtime.Paths.Node, runtime.Paths.Bridge };
        var agentTask = ReadStatusAsync(new Uri(runtime.AgentUrl, "status"), cancellationToken);
        var gatewayTask = ReadStatusAsync(new Uri(runtime.GatewayUrl, "api/status"), cancellationToken);
        var portsTask = ReadListenersAsync(runtime, cancellationToken);
        var firewallTask = FirewallProtocolsAsync(cancellationToken);
        var defenderTask = ReadDefenderAsync(cancellationToken);

        var gateway = await gatewayTask.ConfigureAwait(false);
        var signalingTask = CheckSignalingAsync(ReadString(gateway, "serverUrl"), cancellationToken);
        var agent = await agentTask.ConfigureAwait(false);

        return new
        {
            checks = new[]
            {
                CheckFiles(runtime.Paths),
                CheckSecurity(runtime, agent, await defenderTask.ConfigureAwait(false), trustPaths),
                CheckPorts(runtime, await portsTask.ConfigureAwait(false)),
                CheckAgent(agent, gateway),
                await signalingTask.ConfigureAwait(false),
                CheckFirewall(await firewallTask.ConfigureAwait(false)),
            },
            trustPaths,
        };
    }

    private static RemoteDiagnosticCheck CheckFiles(LocalServicesManager.RuntimeLayout paths)
    {
        var missing = new[] { paths.Node, paths.Bridge, paths.Agent, paths.Gateway }.Where(path => !File.Exists(path)).ToArray();
        return missing.Length == 0
            ? new("runtime_files", "远控运行文件", "ok", "Node.js、WinBridge、Agent 与 Gateway 文件齐全。")
            : new("runtime_files", "远控运行文件", "fail",
                "缺少 " + string.Join("、", missing.Select(path => Path.GetRelativePath(paths.Root, path))),
                "核心文件缺失，可能被安全软件拦截或隔离，请将程序目录加入白名单后恢复/重解压",
                CopyPaths, CopyPathsLabel);
    }

    private static RemoteDiagnosticCheck CheckSecurity(LocalServicesManager.RuntimeSnapshot runtime, JsonElement agent,
        DefenderExclusions? defender, string[] trustPaths)
    {
        var active = Process.GetProcesses().Select(process =>
        {
            using (process)
            {
                try { return process.ProcessName; }
                catch (Exception error) when (error is Win32Exception or InvalidOperationException) { return ""; }
            }
        }).Where(name => SecurityProcesses.Contains(name, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        string products = active.Length == 0 ? "未发现已知第三方安全进程" : string.Join("、", active);
        string exclusions = defender == null
            ? "Defender 排除项无法读取。"
            : $"Defender 已排除 {trustPaths.Count(path => IsExcluded(path, defender))}/{trustPaths.Length} 个建议路径。";
        string detail = products + "；" + exclusions;
        bool unhealthy = !ReadBool(agent, "online") || runtime.Services.Any(child => child.StartFailed || child.ExitCode is not null and not 0);
        if (active.Length > 0 && unhealthy)
            return new("av_guard", "安全软件", "warn", detail,
                "检测到安全软件正在运行；若服务启动后被拦截失效，请将下方 3 个程序路径加入白名单",
                CopyPaths, CopyPathsLabel);
        if (active.Length == 0 && unhealthy && defender != null && trustPaths.Any(path => !IsExcluded(path, defender)))
            return new("av_guard", "安全软件", "info", detail,
                FixId: "open_defender_exclusions", FixLabel: "打开 Defender 设置");
        return new("av_guard", "安全软件", active.Length > 0 || defender == null ? "info" : "ok", detail);
    }

    private static bool IsExcluded(string path, DefenderExclusions exclusions)
    {
        var expanded = exclusions.Paths.Select(Environment.ExpandEnvironmentVariables);
        return exclusions.Processes.Any(item =>
                string.Equals(Environment.ExpandEnvironmentVariables(item), path, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(item, Path.GetFileName(path), StringComparison.OrdinalIgnoreCase)) ||
            expanded.Any(item => string.Equals(item, path, StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(Path.TrimEndingDirectorySeparator(item) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    }

    private static RemoteDiagnosticCheck CheckPorts(LocalServicesManager.RuntimeSnapshot runtime, PortListener[]? listeners)
    {
        var failed = runtime.Services.Where(service => service.StartFailed || service.ExitCode.HasValue).ToArray();
        var details = failed.Select(service =>
            (service.StartFailed ? $"{service.Name}启动失败" : $"{service.Name}已退出（代码 {service.ExitCode}）") +
            (service.Stderr.LastOrDefault() is { } stderr ? $" · {stderr}" : "")).ToList();
        var stale = listeners?.Where(item => IsStale(item, runtime)).ToArray() ?? Array.Empty<PortListener>();
        details.AddRange(stale.Select(item => $"{item.Port} 由旧 NexDesk Node 进程占用（PID {item.Pid}）").Distinct());
        if (details.Count > 0)
            return new("ports_and_stale", "端口与服务进程", "fail", string.Join("；", details),
                FixId: "clean_restart_services", FixLabel: RestartLabel);

        if (listeners == null) return new("ports_and_stale", "端口与服务进程", "info", "无法读取端口监听进程。");
        var occupied = listeners.Where(item => !IsManaged(item, runtime))
            .Select(item => $"{item.Port}（{item.Name ?? "PID"} {item.Pid}）").Distinct().ToArray();
        if (occupied.Length > 0)
            return new("ports_and_stale", "端口与服务进程", "warn", "其他监听进程占用 " + string.Join("、", occupied));
        return new("ports_and_stale", "端口与服务进程", "ok", "18790、18792、18794 无外部占用。");
    }

    private static RemoteDiagnosticCheck CheckAgent(JsonElement agent, JsonElement gateway)
    {
        const string label = "本机 Agent";
        string? agentUrl = ReadString(agent, "serverUrl");
        string? gatewayUrl = ReadString(gateway, "serverUrl");
        if (agentUrl == null || !agent.TryGetProperty("online", out var onlineField) ||
            onlineField.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return new("agent_online", label, "fail", "Agent 管理接口无响应。",
                FixId: "clean_restart_services", FixLabel: RestartLabel);

        string? error = ReadString(agent, "lastError");
        int? closeCode = agent.TryGetProperty("lastCloseCode", out var code) && code.ValueKind == JsonValueKind.Number &&
            code.TryGetInt32(out int value) ? value : null;
        bool online = onlineField.GetBoolean();
        var history = string.Join(" · ", new[] { closeCode.HasValue ? $"关闭码 {closeCode}" : null, error }
            .Where(item => !string.IsNullOrWhiteSpace(item)));
        if (!online && (closeCode == 4002 || error?.Contains("device replaced", StringComparison.OrdinalIgnoreCase) == true))
            return new("agent_online", label, "fail", "检测到设备 ID 冲突（可能从其他电脑复制了配置）" +
                (history.Length > 0 ? $" · {history}" : ""),
                FixId: "reset_device_identity", FixLabel: "重置设备 ID");

        if (gatewayUrl != null && !SameServer(agentUrl, gatewayUrl))
            return new("agent_online", label, "warn", $"Agent {agentUrl ?? "地址未知"} → Gateway {gatewayUrl}" +
                (!online && history.Length > 0 ? $" · {history}" : ""),
                FixId: "sync_agent_server", FixLabel: "立即同步重连");

        if (!online)
            return new("agent_online", label, "fail", history.Length == 0 ? "Agent 尚未注册到信令中心。" : "Agent 离线 · " + history,
                FixId: "restart_services", FixLabel: "重启本机服务");
        if (gatewayUrl == null)
            return new("agent_online", label, "warn", $"Agent 已上线 · {agentUrl} · Gateway 状态不可用。");
        return new("agent_online", label, "ok", $"已上线 · {agentUrl}");
    }

    private static bool SameServer(string? agentUrl, string gatewayUrl)
    {
        static string PathAndQuery(Uri uri) => (uri.AbsolutePath == "/" ? "/ws" : uri.AbsolutePath) + uri.Query;
        return Uri.TryCreate(agentUrl, UriKind.Absolute, out var agent) &&
            Uri.TryCreate(gatewayUrl, UriKind.Absolute, out var gateway) &&
            agent.Scheme == gateway.Scheme && agent.Host == gateway.Host && agent.Port == gateway.Port &&
            PathAndQuery(agent) == PathAndQuery(gateway);
    }

    private static async Task<RemoteDiagnosticCheck> CheckSignalingAsync(string? serverUrl, CancellationToken cancellationToken)
    {
        const string label = "信令中心";
        const string guide = "无法连接信令中心，请检查网络、代理规则或信令地址是否正确";
        if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("ws" or "wss") || uri.UserInfo.Length > 0)
            return new("signaling_health", label, "fail", "Gateway 未提供有效的信令地址。", guide,
                "restart_services", "重启本机服务");

        var healthUrl = new UriBuilder(uri.Scheme == "wss" ? "https" : "http", uri.Host, uri.Port, "/health").Uri;
        string failure;
        try
        {
            using var response = await Health.GetAsync(healthUrl, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "application/json")
                return new("signaling_health", label, "ok", $"{healthUrl} · HTTP {(int)response.StatusCode}");
            failure = response.IsSuccessStatusCode ? "响应格式异常" : $"HTTP {(int)response.StatusCode}";
        }
        catch (HttpRequestException error) { failure = error.Message; }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { failure = "请求超时（4 秒）"; }
        return new("signaling_health", label, "fail", $"{healthUrl} · {failure}", guide,
            uri.IsLoopback ? "restart_services" : "open_win_proxy_settings",
            uri.IsLoopback ? "重启本机服务" : "打开 Windows 代理设置");
    }

    private static RemoteDiagnosticCheck CheckFirewall(string[]? protocols)
    {
        const string label = "直连防火墙";
        if (protocols == null) return new("firewall_direct", label, "info", "无法读取 Windows 防火墙规则。");
        if (protocols.Contains("TCP") && protocols.Contains("UDP"))
            return new("firewall_direct", label, "ok", "18791 TCP/UDP 入站规则已启用。");
        return new("firewall_direct", label, "warn", "18791 缺少完整的 TCP/UDP 入站规则。",
            FixId: "allow_firewall_18791", FixLabel: "一键放行 18791 端口");
    }

    public async Task<object> FixAsync(string fixId, string payload, CancellationToken cancellationToken)
    {
        await _fixGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string message = fixId switch
            {
                "clean_restart_services" => await RestartAsync(cleanStale: true, resetIdentity: false, cancellationToken).ConfigureAwait(false),
                "restart_services" => await RestartAsync(cleanStale: false, resetIdentity: false, cancellationToken).ConfigureAwait(false),
                "reset_device_identity" => await RestartAsync(cleanStale: false, resetIdentity: true, cancellationToken).ConfigureAwait(false),
                "sync_agent_server" => await SyncAgentAsync(cancellationToken).ConfigureAwait(false),
                "allow_firewall_18791" => await AllowFirewallAsync(cancellationToken).ConfigureAwait(false),
                "open_defender_exclusions" => OpenSettings("windowsdefender://threatsettings/", "已打开 Windows 安全中心。"),
                "open_win_proxy_settings" => OpenSettings("ms-settings:network-proxy", "已打开 Windows 代理设置。"),
                _ => throw new ArgumentException($"未知修复操作：{fixId}"),
            };
            return new { ok = true, message };
        }
        finally { _fixGate.Release(); }
    }

    private async Task<string> RestartAsync(bool cleanStale, bool resetIdentity, CancellationToken cancellationToken)
    {
        var runtime = _services.Snapshot();
        var gateway = await ReadStatusAsync(new Uri(runtime.GatewayUrl, "api/status"), cancellationToken).ConfigureAwait(false);
        var config = LocalServicesManager.ReadConfig(ReadString(gateway, "serverUrl"));
        int stopped = 0;
        bool inspected = !cleanStale;
        if (cleanStale)
        {
            var listeners = await ReadListenersAsync(runtime, cancellationToken).ConfigureAwait(false);
            inspected = listeners != null;
            foreach (var listener in (listeners ?? Array.Empty<PortListener>()).Where(item => IsStale(item, runtime)).DistinctBy(item => item.Pid))
            {
                if (await StopStaleAsync(listener, cancellationToken).ConfigureAwait(false)) stopped++;
            }
        }
        await _services.RestartServicesAsync(config, resetIdentity, cancellationToken).ConfigureAwait(false);
        return resetIdentity ? "已重置设备 ID，并重启 Agent。" :
            !inspected ? "已重启本机远控服务。端口归属无法确认，残留进程未清理。" :
            stopped > 0 ? $"已清理 {stopped} 个 NexDesk 残留进程，并重启本机远控服务。" : "已重启本机远控服务。";
    }

    private async Task<string> SyncAgentAsync(CancellationToken cancellationToken)
    {
        var runtime = _services.Snapshot();
        var gateway = await ReadStatusAsync(new Uri(runtime.GatewayUrl, "api/status"), cancellationToken).ConfigureAwait(false);
        var config = LocalServicesManager.ReadConfig(ReadString(gateway, "serverUrl"));
        using var reply = await Loopback.PostAsJsonAsync(new Uri(runtime.AgentUrl, "reconfigure"), new
        {
            config.ServerUrl, config.OwnerToken, mode = config.OwnerToken == null ? "assist" : "owned",
        }, Json, cancellationToken).ConfigureAwait(false);
        if (!reply.IsSuccessStatusCode) throw new InvalidOperationException($"同步 Agent 失败（HTTP {(int)reply.StatusCode}）。");
        return "已同步信令地址，Agent 正在重连。";
    }

    private static bool IsManaged(PortListener listener, LocalServicesManager.RuntimeSnapshot runtime) =>
        runtime.Services.Any(child => child.Pid == listener.Pid && child.ExitCode == null);

    private static bool IsStale(PortListener listener, LocalServicesManager.RuntimeSnapshot runtime)
    {
        if (IsManaged(listener, runtime) || !string.Equals(listener.Name, "node.exe", StringComparison.OrdinalIgnoreCase) ||
            listener.Address is not ("127.0.0.1" or "0.0.0.0" or "::1" or "::") ||
            listener.Port is not (LocalServicesManager.SignalingPort or LocalServicesManager.DefaultAgentPort))
            return false;

        // Only the known absolute entry script in this runtime is eligible for termination.
        var command = Regex.Match(listener.CommandLine ?? "", @"^\s*(?:""[^""]+""|\S+)\s+(?:""(?<entry>[^""]+)""|(?<entry>\S+))(?=\s|$)");
        if (!command.Success) return false;
        string entry = command.Groups["entry"].Value;
        if (!Path.IsPathFullyQualified(entry)) return false;
        var expected = listener.Port == LocalServicesManager.SignalingPort ? runtime.Paths.Signaling : runtime.Paths.Agent;
        try { return string.Equals(Path.GetFullPath(entry), expected, StringComparison.OrdinalIgnoreCase); }
        catch (ArgumentException) { return false; }
    }

    private static async Task<bool> StopStaleAsync(PortListener listener, CancellationToken cancellationToken)
    {
        if (!long.TryParse(listener.StartTime, out long startTime)) return false;
        try
        {
            using var process = Process.GetProcessById(listener.Pid);
            // Keep a handle to this process across the creation-time check and termination.
            _ = process.Handle;
            if (!string.Equals(process.ProcessName, "node", StringComparison.OrdinalIgnoreCase) ||
                Math.Abs(process.StartTime.ToUniversalTime().ToFileTimeUtc() - startTime) >= TimeSpan.TicksPerMillisecond)
                return false;
            cancellationToken.ThrowIfCancellationRequested();
            process.Kill();
            await process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static async Task<PortListener[]?> ReadListenersAsync(LocalServicesManager.RuntimeSnapshot runtime, CancellationToken cancellationToken)
    {
        string ports = string.Join(",", new[]
        {
            LocalServicesManager.SignalingPort, LocalServicesManager.DefaultGatewayPort, LocalServicesManager.DefaultAgentPort,
            runtime.AgentUrl.Port, runtime.GatewayUrl.Port,
        }.Distinct());
        var script = "$ports = " + ports + "\n" + @"
            $listeners = @(Get-NetTCPConnection -State Listen | Where-Object { $_.LocalPort -in $ports })
            $rows = foreach ($connection in $listeners) {
                $proc = Get-CimInstance Win32_Process -Filter ('ProcessId = ' + $connection.OwningProcess)
                [PSCustomObject]@{
                    port = $connection.LocalPort; pid = $connection.OwningProcess; address = $connection.LocalAddress
                    name = $proc.Name; commandLine = $proc.CommandLine
                    startTime = if ($proc.CreationDate) { $proc.CreationDate.ToUniversalTime().ToFileTimeUtc().ToString() }
                }
            }
            ConvertTo-Json -InputObject @($rows | Where-Object { $_ }) -Compress";
        return await ReadWindowsJsonAsync<PortListener[]>(script, cancellationToken).ConfigureAwait(false);
    }

    private static Task<DefenderExclusions?> ReadDefenderAsync(CancellationToken cancellationToken) =>
        ReadWindowsJsonAsync<DefenderExclusions>(@"
            $preferences = Get-MpPreference
            @{ paths = @($preferences.ExclusionPath | Where-Object { $_ })
               processes = @($preferences.ExclusionProcess | Where-Object { $_ }) } | ConvertTo-Json -Compress",
            cancellationToken);

    private static Task<string[]?> FirewallProtocolsAsync(CancellationToken cancellationToken) =>
        ReadWindowsJsonAsync<string[]>(@"
            $rules = @(Get-NetFirewallRule -DisplayName 'NexDesk Direct*' -PolicyStore ActiveStore -ErrorAction SilentlyContinue |
                Where-Object { $_.DisplayName -in @('NexDesk Direct', 'NexDesk Direct UDP') -and
                    $_.Enabled -eq 'True' -and $_.Direction -eq 'Inbound' -and $_.Action -eq 'Allow' })
            $protocols = foreach ($rule in $rules) {
                $filter = $rule | Get-NetFirewallPortFilter
                if ($filter.LocalPort -contains '18791') { $filter.Protocol }
            }
            ConvertTo-Json -InputObject @($protocols | Where-Object { $_ }) -Compress", cancellationToken);

    private static async Task<string> AllowFirewallAsync(CancellationToken cancellationToken)
    {
        var present = await FirewallProtocolsAsync(cancellationToken).ConfigureAwait(false);
        if (present == null) throw new InvalidOperationException("无法读取现有防火墙规则。");
        foreach (string protocol in new[] { "TCP", "UDP" }.Except(present))
        {
            string ruleName = protocol == "UDP" ? FirewallRuleName + " UDP" : FirewallRuleName;
            var result = await RunCommandAsync(Path.Combine(Environment.SystemDirectory, "netsh.exe"),
                new[] { "advfirewall", "firewall", "add", "rule", "name=" + ruleName,
                    "dir=in", "action=allow", "protocol=" + protocol, "localport=18791" }, cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0) throw new InvalidOperationException($"放行 18791/{protocol} 失败（代码 {result.ExitCode}）。");
        }

        var current = await FirewallProtocolsAsync(cancellationToken).ConfigureAwait(false);
        if (current?.Contains("TCP") != true || !current.Contains("UDP"))
            throw new InvalidOperationException("未能验证 18791 TCP/UDP 规则。");
        return "已放行 18791 TCP/UDP。";
    }

    private static string OpenSettings(string uri, string message)
    {
        using var process = Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
        return message;
    }

    private static async Task<JsonElement> ReadStatusAsync(Uri url, CancellationToken cancellationToken)
    {
        try { return await Loopback.GetFromJsonAsync<JsonElement>(url, cancellationToken).ConfigureAwait(false); }
        catch (Exception error) when (error is HttpRequestException or JsonException or NotSupportedException ||
            error is OperationCanceledException && !cancellationToken.IsCancellationRequested) { return default; }
    }

    private static string? ReadString(JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString() : null;

    private static bool ReadBool(JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.True;

    private static async Task<T?> ReadWindowsJsonAsync<T>(string script, CancellationToken cancellationToken)
    {
        const string header = "$ErrorActionPreference = 'Stop'; [Console]::OutputEncoding = [Text.Encoding]::UTF8;\n";
        try
        {
            var result = await RunCommandAsync(PowerShell, new[] { "-NoProfile", "-NonInteractive", "-Command", header + script },
                cancellationToken).ConfigureAwait(false);
            return result.ExitCode == 0 ? JsonSerializer.Deserialize<T>(result.Output.TrimStart('\uFEFF'), Json) : default;
        }
        catch (Exception error) when (error is Win32Exception or JsonException or TimeoutException) { return default; }
    }

    private static async Task<(int ExitCode, string Output)> RunCommandAsync(string exe, string[] arguments,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(exe)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"无法启动 {Path.GetFileName(exe)}。");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(8), cancellationToken).ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            return (process.ExitCode, await stdout.ConfigureAwait(false));
        }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
    }

    private sealed record PortListener(int Port, int Pid, string Address, string? Name, string? CommandLine, string? StartTime);
    private sealed record DefenderExclusions(string[] Paths, string[] Processes);
}
