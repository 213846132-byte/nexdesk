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
using System.Threading;
using System.Threading.Tasks;

namespace NexDesk.App.Services;

internal sealed record RemoteDiagnosticCheck(
    string Id, string Label, string Status, string Detail,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Guide = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FixId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FixLabel = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FixPayload = null);

internal sealed record RemoteDiagnosticsResult(RemoteDiagnosticCheck[] Checks, RedactedDiagnosticReport Report)
{
    public string[] TrustPaths => Array.Empty<string>();
}

internal sealed class RemoteDiagnostics
{
    private const string FirewallRuleName = "NexDesk Direct";
    private const string NativeStreamFirewallRuleName = "NexDesk Native Stream Host UDP";
    private const string RestartLabel = "重启本机服务";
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

    public async Task<RemoteDiagnosticsResult> RunAsync(CancellationToken cancellationToken)
    {
        var runtime = _services.Snapshot();
        var agentTask = ReadStatusAsync(new Uri(runtime.AgentUrl, "status"), cancellationToken);
        var gatewayTask = ReadStatusAsync(new Uri(runtime.GatewayUrl, "api/status"), cancellationToken);
        var portsTask = ReadListenersAsync(runtime, cancellationToken);
        var firewallTask = FirewallProtocolsAsync(cancellationToken);
        var streamFirewallTask = NativeStreamFirewallStateAsync(runtime.Paths, cancellationToken);

        var gateway = await gatewayTask.ConfigureAwait(false);
        var agent = await agentTask.ConfigureAwait(false);
        var signalingTask = CheckSignalingAsync(ReadString(gateway, "serverUrl") ??
            ReadString(agent, "serverUrl") ?? runtime.ServerUrl, cancellationToken);

        var checks = new[]
        {
            CheckFiles(runtime.Paths),
            CheckSecurity(),
            CheckPorts(runtime, await portsTask.ConfigureAwait(false)),
            CheckGateway(gateway, runtime),
            AddRecovery(CheckAgent(agent, gateway), runtime, LocalServicesManager.AgentService),
            await signalingTask.ConfigureAwait(false),
            CheckFirewall(await firewallTask.ConfigureAwait(false)),
            CheckNativeStreamFirewall(await streamFirewallTask.ConfigureAwait(false)),
        };
        return new(checks, RedactedDiagnosticReport.Create(checks, runtime.Recovery));
    }

    private static RemoteDiagnosticCheck CheckFiles(LocalServicesManager.RuntimeLayout paths)
    {
        var missing = new[] { paths.Node, paths.Bridge, paths.Agent, paths.Gateway }.Where(path => !File.Exists(path)).ToArray();
        return missing.Length == 0
            ? new("runtime_files", "远控运行文件", "ok", "Node.js、WinBridge、Agent 与 Gateway 文件齐全。")
            : new("runtime_files", "远控运行文件", "fail",
                "缺少 " + string.Join("、", missing.Select(Path.GetFileName)),
                "请核对安全软件的拦截或隔离记录，并从可信安装包恢复缺失文件。");
    }

    private static RemoteDiagnosticCheck CheckSecurity()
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

        string detail = active.Length == 0 ? "未发现已识别的第三方安全软件进程。"
            : "发现安全软件进程 " + string.Join("、", active) + "。";
        return new("av_guard", "安全软件线索", "info", detail,
            "请结合安全软件的保护历史、隔离记录和故障时间判断。");
    }

    private static RemoteDiagnosticCheck CheckGateway(JsonElement gateway, LocalServicesManager.RuntimeSnapshot runtime)
    {
        const string label = "本机 Gateway";
        var check = !HasBoolean(gateway, "connectedToSignaling")
            ? new RemoteDiagnosticCheck("gateway_local", label, "fail", "Gateway 管理接口无响应。",
                FixId: "restart_services", FixLabel: RestartLabel)
            : ReadBool(gateway, "connectedToSignaling")
                ? new RemoteDiagnosticCheck("gateway_local", label, "ok", "Gateway 已连接信令中心。")
                : new RemoteDiagnosticCheck("gateway_local", label, "warn", "Gateway 正在运行，等待信令连接。");
        return AddRecovery(check, runtime, LocalServicesManager.GatewayService);
    }

    private static RemoteDiagnosticCheck AddRecovery(RemoteDiagnosticCheck check, LocalServicesManager.RuntimeSnapshot runtime,
        string name)
    {
        if (!runtime.Recovery.TryGetValue(name, out var state) || state.Attempts == 0 && !state.RetryAt.HasValue)
            return check;
        if (state.HealthySince.HasValue) return check with { Detail = check.Detail + " 本机接口复检通过。" };
        string detail = state.Attempts >= RecoveryStatus.MaxAttempts && state.UnhealthyProbes >= 2
            ? "自动恢复次数已用完，可手动重试。"
            : $"已自动尝试 {state.Attempts}/{RecoveryStatus.MaxAttempts} 次，继续检查本机接口。";
        return check with { Detail = check.Detail + " " + detail };
    }

    private static RemoteDiagnosticCheck CheckPorts(LocalServicesManager.RuntimeSnapshot runtime, PortListener[]? listeners)
    {
        var failed = runtime.Services.Where(service => service.StartFailed || service.ExitCode.HasValue).ToArray();
        var details = failed.Select(service =>
            (service.StartFailed ? $"{service.Name}启动失败" : $"{service.Name}已退出（代码 {service.ExitCode}）") +
            (service.Stderr.LastOrDefault() is { } stderr ? $" · {stderr}" : "")).ToList();
        if (details.Count > 0)
            return new("ports_and_stale", "端口与服务进程", "fail", string.Join("；", details),
                FixId: "restart_services", FixLabel: RestartLabel);

        if (listeners == null) return new("ports_and_stale", "端口与服务进程", "info", "无法读取端口监听进程。");
        var occupied = listeners.Where(item => !IsManaged(item, runtime))
            .Select(item => $"{item.Port}（{item.Name ?? "PID"} {item.Pid}）").Distinct().ToArray();
        if (occupied.Length > 0)
            return new("ports_and_stale", "端口与服务进程", "warn", "其他监听进程占用 " + string.Join("、", occupied));
        return new("ports_and_stale", "端口与服务进程", "ok", "18790、18792、18794 无外部占用。");
    }

    internal static RemoteDiagnosticCheck CheckAgent(JsonElement agent, JsonElement gateway)
    {
        const string label = "本机 Agent";
        string? agentUrl = ReadString(agent, "serverUrl");
        string? gatewayUrl = ReadString(gateway, "serverUrl");
        if (agentUrl == null || !agent.TryGetProperty("online", out var onlineField) ||
            onlineField.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return new("agent_online", label, "fail", "Agent 管理接口无响应。",
                FixId: "restart_services", FixLabel: RestartLabel);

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

        if (gatewayUrl != null && !DesktopSignalingConfig.SameServer(agentUrl, gatewayUrl))
            return new("agent_online", label, "warn", $"Agent {agentUrl ?? "地址未知"} → Gateway {gatewayUrl}" +
                (!online && history.Length > 0 ? $" · {history}" : ""),
                FixId: "sync_agent_server", FixLabel: "立即同步重连");

        if (!online)
            return new("agent_online", label, "fail", history.Length == 0 ? "Agent 尚未注册到信令中心。" : "Agent 离线 · " + history,
                FixId: "restart_services", FixLabel: "重启本机服务");
        if (gatewayUrl == null)
            return new("agent_online", label, "warn", $"Agent 已上线 · {agentUrl} · Gateway 状态不可用。");
        switch (ReadString(agent, "assistState"))
        {
            case "disabled":
                return new("agent_online", label, "ok", "本机已上线，未开启临时协助。");
            case "busy":
                return new("agent_online", label, "ok", "本机已有控制会话，暂不提供新的协助码。");
            case "locked":
                return new("agent_online", label, "warn", "验证码连续输错，原识别码已锁定。",
                    "请核实请求人后再到本机设备卡手动刷新。");
            case "waiting":
                return new("agent_online", label, "warn", "本机已注册，但尚未收到有效的识别码。",
                    "请等待自动续期，或点击本机设备卡上的刷新。");
        }
        if (string.IsNullOrWhiteSpace(ReadString(agent, "assistCode")) || string.IsNullOrWhiteSpace(ReadString(agent, "pin")) ||
            (agent.TryGetProperty("expiresAt", out var expiry) && expiry.ValueKind == JsonValueKind.Number &&
             expiry.TryGetInt64(out var expiresAt) && expiresAt <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
            return new("agent_online", label, "warn", "本机已注册，协助码缺失或过期。", "请在本机设备卡刷新识别码。");
        return new("agent_online", label, "ok", "本机已注册，识别码有效。");
    }

    private static async Task<RemoteDiagnosticCheck> CheckSignalingAsync(string? serverUrl, CancellationToken cancellationToken)
    {
        const string label = "信令中心";
        const string guide = "无法连接信令中心，请检查网络、代理规则或信令地址是否正确";
        if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("ws" or "wss") || uri.UserInfo.Length > 0)
            return new("signaling_health", label, "fail", "Gateway 未提供有效的信令地址。", guide,
                "restart_services", "重启本机服务");

        string prefix = uri.AbsolutePath.TrimEnd('/');
        if (prefix.EndsWith("/ws", StringComparison.Ordinal)) prefix = prefix[..^3];
        var healthUrl = new UriBuilder(uri.Scheme == "wss" ? "https" : "http", uri.Host, uri.Port, prefix + "/health").Uri;
        string failure;
        try
        {
            using var response = await Health.GetAsync(healthUrl, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "application/json")
                return new("signaling_health", label, "ok", $"{healthUrl} · HTTP {(int)response.StatusCode}");
            failure = response.IsSuccessStatusCode ? "响应格式异常" : $"HTTP {(int)response.StatusCode}";
        }
        catch (HttpRequestException) { failure = "网络请求失败"; }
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

    internal static string ResolveNativeStreamHostPath(LocalServicesManager.RuntimeLayout paths)
    {
        string packaged = Path.Combine(paths.Root, "NexDesk.Stream.Host.exe");
        if (File.Exists(packaged)) return Path.GetFullPath(packaged);
        string? configured = Environment.GetEnvironmentVariable("NEXDESK_STREAM_HOST_PATH")?.Trim();
        if (!string.IsNullOrEmpty(configured) && File.Exists(configured)) return Path.GetFullPath(configured);
        string development = Path.Combine(paths.Root, "native", "NexDesk.Stream.Host", "bin", "Release", "net6.0-windows",
            "NexDesk.Stream.Host.exe");
        return File.Exists(development) ? Path.GetFullPath(development) : Path.GetFullPath(packaged);
    }

    internal static RemoteDiagnosticCheck CheckNativeStreamFirewall(string? state)
    {
        const string label = "原生串流防火墙";
        if (state == "ok")
            return new("firewall_native_stream", label, "ok", "NexDesk.Stream.Host.exe 的 UDP 入站规则已启用。");
        if (state == null)
            return new("firewall_native_stream", label, "info", "无法读取 Windows 防火墙规则。");
        string detail = state == "mismatch"
            ? "规则 " + NativeStreamFirewallRuleName + " 未指向当前 NexDesk.Stream.Host.exe。"
            : "缺少原生串流 UDP 入站放行规则（" + NativeStreamFirewallRuleName + "）。";
        return new("firewall_native_stream", label, "warn", detail,
            FixId: "allow_firewall_native_stream", FixLabel: "一键放行原生串流 UDP");
    }

    private static async Task<string?> NativeStreamFirewallStateAsync(LocalServicesManager.RuntimeLayout paths,
        CancellationToken cancellationToken)
    {
        string program = ResolveNativeStreamHostPath(paths).Replace("'", "''");
        string script = @"
            $name = '" + NativeStreamFirewallRuleName + @"'
            $program = '" + program + @"'
            $rules = @(Get-NetFirewallRule -DisplayName $name -PolicyStore ActiveStore -ErrorAction SilentlyContinue |
                Where-Object { $_.DisplayName -eq $name -and $_.Enabled -eq 'True' -and $_.Direction -eq 'Inbound' -and $_.Action -eq 'Allow' })
            $udp = @($rules | Where-Object { ($_ | Get-NetFirewallPortFilter).Protocol -eq 'UDP' })
            $match = @($udp | Where-Object { $p = ($_ | Get-NetFirewallApplicationFilter).Program; $p -and ($p -ieq $program) })
            $state = if ($match.Count -gt 0) { 'ok' } elseif ($rules.Count -gt 0) { 'mismatch' } else { 'missing' }
            ConvertTo-Json -InputObject ([PSCustomObject]@{ state = $state }) -Compress";
        NativeStreamFirewallInfo? info = await ReadWindowsJsonAsync<NativeStreamFirewallInfo>(script, cancellationToken)
            .ConfigureAwait(false);
        return info?.State;
    }

    private async Task<string> AllowNativeStreamFirewallAsync(CancellationToken cancellationToken)
    {
        var runtime = _services.Snapshot();
        string program = ResolveNativeStreamHostPath(runtime.Paths);
        if (!File.Exists(program))
            throw new InvalidOperationException("未找到 NexDesk.Stream.Host.exe，无法添加原生串流 UDP 放行规则。");
        string netsh = Path.Combine(Environment.SystemDirectory, "netsh.exe");
        // Remove stale/duplicate rules with the same name first so the fix converges to one rule.
        await RunCommandAsync(netsh,
            new[] { "advfirewall", "firewall", "delete", "rule", "name=" + NativeStreamFirewallRuleName }, cancellationToken)
            .ConfigureAwait(false);
        var added = await RunCommandAsync(netsh,
            new[]
            {
                "advfirewall", "firewall", "add", "rule", "name=" + NativeStreamFirewallRuleName,
                "dir=in", "action=allow", "protocol=UDP", "program=" + program, "profile=private,domain", "enable=yes",
            }, cancellationToken).ConfigureAwait(false);
        if (added.ExitCode != 0)
            throw new InvalidOperationException($"放行原生串流 UDP 失败（代码 {added.ExitCode}）。");
        string? state = await NativeStreamFirewallStateAsync(runtime.Paths, cancellationToken).ConfigureAwait(false);
        if (state != "ok")
            throw new InvalidOperationException("未能验证 NexDesk Native Stream Host UDP 防火墙规则。");
        return "已放行原生串流 UDP 入站（" + NativeStreamFirewallRuleName + "）。";
    }

    public async Task<RemoteFixResult> FixAsync(string fixId, string payload, CancellationToken cancellationToken)
    {
        await _fixGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string[] targets = fixId switch
            {
                "restart_services" or "clean_restart_services" => new[] { "gateway_local", "agent_online" },
                "reset_device_identity" or "sync_agent_server" => new[] { "agent_online" },
                "allow_firewall_18791" => new[] { "firewall_direct" },
                "allow_firewall_native_stream" => new[] { "firewall_native_stream" },
                "open_win_proxy_settings" => Array.Empty<string>(),
                _ => throw new ArgumentException("未知修复操作。"),
            };
            bool completed = true;
            string message;
            try
            {
                message = fixId switch
                {
                    "reset_device_identity" => await RestartAsync(resetIdentity: true, cancellationToken).ConfigureAwait(false),
                    "sync_agent_server" => await SyncAgentAsync(cancellationToken).ConfigureAwait(false),
                    "allow_firewall_18791" => await AllowFirewallAsync(cancellationToken).ConfigureAwait(false),
                    "allow_firewall_native_stream" => await AllowNativeStreamFirewallAsync(cancellationToken).ConfigureAwait(false),
                    "open_win_proxy_settings" => OpenSettings("ms-settings:network-proxy", "已打开 Windows 代理设置。"),
                    _ => await RestartAsync(resetIdentity: false, cancellationToken).ConfigureAwait(false),
                };
            }
            catch (Exception error) when (error is InvalidOperationException or IOException or TimeoutException or
                HttpRequestException or Win32Exception or UnauthorizedAccessException)
            {
                completed = false;
                message = "修复操作未完成。" + error.Message;
            }
            if (completed && targets.Contains("agent_online"))
                await WaitForRegistrationAsync(targets.Contains("gateway_local"), cancellationToken).ConfigureAwait(false);
            var result = await RunAsync(cancellationToken).ConfigureAwait(false);
            var pending = result.Checks.Where(check => targets.Contains(check.Id) && check.Status != "ok").ToArray();
            return new RemoteFixResult(completed && pending.Length == 0, pending.Length == 0 ? message :
                message + " 复检仍有异常：" + string.Join("、", pending.Select(check => check.Label)) + "。", result.Checks, result.Report);
        }
        finally { _fixGate.Release(); }
    }

    private async Task WaitForRegistrationAsync(bool checkGateway, CancellationToken cancellationToken)
    {
        var runtime = _services.Snapshot();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            while (true)
            {
                var agent = ReadStatusAsync(new Uri(runtime.AgentUrl, "status"), deadline.Token);
                var gateway = checkGateway ? ReadStatusAsync(new Uri(runtime.GatewayUrl, "api/status"), deadline.Token) :
                    Task.FromResult(default(JsonElement));
                var status = await Task.WhenAll(agent, gateway).ConfigureAwait(false);
                if (ReadBool(status[0], "online") && (!checkGateway || ReadBool(status[1], "connectedToSignaling"))) return;
                await Task.Delay(400, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
    }

    private async Task<string> RestartAsync(bool resetIdentity, CancellationToken cancellationToken)
    {
        var runtime = _services.Snapshot();
        var gateway = await ReadStatusAsync(new Uri(runtime.GatewayUrl, "api/status"), cancellationToken).ConfigureAwait(false);
        var config = _services.CurrentConfig(ReadString(gateway, "serverUrl"));
        await _services.RestartServicesAsync(config, resetIdentity, cancellationToken).ConfigureAwait(false);
        return resetIdentity ? "已重置设备 ID，并重启 Agent。" : "已执行本机服务恢复。";
    }

    private async Task<string> SyncAgentAsync(CancellationToken cancellationToken)
    {
        var runtime = _services.Snapshot();
        var gateway = await ReadStatusAsync(new Uri(runtime.GatewayUrl, "api/status"), cancellationToken).ConfigureAwait(false);
        var server = ReadString(gateway, "serverUrl") ?? throw new InvalidOperationException("Gateway 状态不可用，请先恢复本机服务。");
        var config = _services.CurrentConfig(server);
        using var reply = await Loopback.PostAsJsonAsync(new Uri(runtime.AgentUrl, "reconfigure"), new
        {
            config.ServerUrl, config.OwnerToken, mode = config.OwnerToken == null ? "assist" : "owned",
        }, Json, cancellationToken).ConfigureAwait(false);
        if (!reply.IsSuccessStatusCode) throw new InvalidOperationException($"同步 Agent 失败（HTTP {(int)reply.StatusCode}）。");
        return "已同步信令地址，Agent 正在重连。";
    }

    private static bool IsManaged(PortListener listener, LocalServicesManager.RuntimeSnapshot runtime) =>
        runtime.Services.Any(child => child.Pid == listener.Pid && child.ExitCode == null);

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
                    port = $connection.LocalPort; pid = $connection.OwningProcess; name = $proc.Name
                }
            }
            ConvertTo-Json -InputObject @($rows | Where-Object { $_ }) -Compress";
        return await ReadWindowsJsonAsync<PortListener[]>(script, cancellationToken).ConfigureAwait(false);
    }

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

    private static bool HasBoolean(JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var field) &&
        field.ValueKind is JsonValueKind.True or JsonValueKind.False;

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

    private sealed record PortListener(int Port, int Pid, string? Name);

    private sealed record NativeStreamFirewallInfo(string? State);
}

internal sealed record RemoteFixResult(bool Ok, string Message, RemoteDiagnosticCheck[] Checks, RedactedDiagnosticReport Report);
