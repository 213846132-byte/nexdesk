using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace NexDesk.Mesh.Core;

internal sealed record GameFirewallScope
{
    private GameFirewallScope(string roomId, string peerId, string peerIpv4, string localIpv4, int port, string protocol)
    {
        RoomId = roomId;
        PeerId = peerId;
        PeerIpv4 = peerIpv4;
        LocalIpv4 = localIpv4;
        Port = port;
        Protocol = protocol;
    }

    private string RoomId { get; }
    private string PeerId { get; }
    public string PeerIpv4 { get; }
    public string LocalIpv4 { get; }
    public int Port { get; }
    public string Protocol { get; }

    public static GameFirewallScope Resolve(string roomId, MeshSnapshot snapshot, string peerId, string peerIpv4, int port, string protocol)
    {
        if (port is < 1 or > 65535 || protocol is not ("TCP" or "UDP"))
            throw new ArgumentException("请选择 TCP 或 UDP，并填写 1 到 65535 之间的本机游戏端口。");
        string? localIpv4 = snapshot.Node?.Ipv4;
        if (!IsHostIpv4(localIpv4) || !IsHostIpv4(peerIpv4) || peerIpv4 == localIpv4)
            throw new ArgumentException("请选择有独立虚拟 IPv4 地址的队友，并等待本机虚拟网卡就绪。");

        var scope = new GameFirewallScope(roomId, peerId, peerIpv4, localIpv4!, port, protocol);
        if (!scope.IsCurrent(roomId, snapshot))
            throw new ArgumentException("房间或队友的虚拟地址已变化，请重新选择。");
        return scope;
    }

    public bool IsCurrent(string? roomId, MeshSnapshot snapshot)
    {
        if (string.IsNullOrEmpty(roomId) || roomId != RoomId || string.IsNullOrEmpty(PeerId) ||
            DateTime.Now - snapshot.At >= TimeSpan.FromSeconds(8) || snapshot.Node?.Ipv4 != LocalIpv4)
            return false;
        var matching = snapshot.Peers.Where(peer => peer.Id == PeerId || peer.Ipv4 == PeerIpv4).Take(2).ToArray();
        return matching.Length == 1 && !matching[0].IsLocal && matching[0].Id == PeerId && matching[0].Ipv4 == PeerIpv4;
    }

    private static bool IsHostIpv4(string? value)
    {
        if (!IPAddress.TryParse(value, out var address) || address.AddressFamily != AddressFamily.InterNetwork ||
            address.ToString() != value) return false;
        var bytes = address.GetAddressBytes();
        return bytes[0] is not (0 or 127 or >= 224);
    }
}

internal sealed record GameFirewallStatus(string Message, bool Warning = false, bool Granted = false);
internal sealed record GameFirewallResult(bool Ok, string Message);

/// <summary>Explicit peer and port grants for the running room. Rules are never loaded as consent.</summary>
internal sealed class GameFirewall
{
    internal const string LegacyVlanRule = "NexDesk-Mesh-VLAN-In";
    internal const string LegacyCoreRule = "NexDesk-Mesh-Core-In";
    internal const string RulePrefix = "NexDesk-Mesh-Game-In-";
    private const string Disabled = "游戏入站默认关闭。每次进房后可按队友、端口和协议临时放行。";
    private const string Residual = "发现 NexDesk 联机遗留防火墙规则，可能仍在放行流量。请使用「清理 NexDesk 联机规则」。";
    private const string InspectionUnavailable = "暂时无法检查以前的联机入站规则。请稍后重试，当前未确认规则状态。";
    private const string Unverified = "无法确认 NexDesk 联机防火墙规则是否清理干净，规则可能仍有效。请重试清理，或在 Windows 防火墙核对 NexDesk-Mesh 开头的规则。";
    private const string FindOwnedRules =
        "function Get-NexDeskGameRules {\n" +
        "  Get-NetFirewallRule -PolicyStore PersistentStore -ErrorAction Stop | Where-Object { " +
        $"$_.Name -eq '{LegacyVlanRule}' -or $_.Name -eq '{LegacyCoreRule}' -or $_.Name -match '^{RulePrefix}[0-9a-f]{{32}}$' }}\n" +
        "}\n";

    private readonly SemaphoreSlim _gate = new(1);
    private readonly Func<string, Task<string>> _run;
    private readonly Dictionary<Guid, Grant> _grants = new();
    private volatile GameFirewallStatus _status = new("正在检查是否有 NexDesk 联机遗留防火墙规则…");
    private sealed record Grant(GameFirewallScope Scope, bool Verified = false);

    public GameFirewall() : this(script => Task.Run(() => RunWithPolicyLock(script))) { }
    internal GameFirewall(Func<string, Task<string>> run) => _run = run;

    public GameFirewallStatus Status => _status;
    // Keep an inconclusive read-only check visible in diagnostics. Only confirmed
    // residuals or an unverified cleanup justify a blocking warning at exit.
    public string? ExitWarning => _exitWarning;
    private volatile string? _exitWarning;

    public async Task InspectAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_grants.Count != 0) return;
            string output = await RunAsync("if (@(Get-NexDeskGameRules).Count -gt 0) { 'RESIDUAL' } else { 'CLEAR' }").ConfigureAwait(false);
            if (output is not ("CLEAR" or "RESIDUAL"))
            {
                _status = new(_exitWarning ?? InspectionUnavailable, Warning: true);
                return;
            }
            UpdateStatus(output);
        }
        finally { _gate.Release(); }
    }

    public async Task<GameFirewallResult> GrantAsync(GameFirewallScope scope, Func<bool> isCurrent)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            const string stale = "房间或队友的虚拟地址已变化，请重新选择。";
            if (!isCurrent()) return new(false, stale);
            var uncertain = _grants.Where(item => !item.Value.Verified).Select(item => item.Key).ToArray();
            if (!await RevokeOwnedAsync(uncertain).ConfigureAwait(false)) return new(false, Status.Message);
            if (!isCurrent()) return new(false, stale);
            if (_grants.Values.Any(item => item.Scope == scope))
                return new(true, "这个队友、端口与协议已临时放行。");

            var id = Guid.NewGuid();
            var existing = _grants.Keys.ToArray();
            _grants.Add(id, new(scope));
            string output = await RunAsync(BuildGrantScript(scope, id, existing)).ConfigureAwait(false);
            if (output == "RESIDUAL" || output == "NOADAPTER")
            {
                _grants.Remove(id);
                if (output == "RESIDUAL") UpdateStatus("RESIDUAL");
                return new(false, output == "RESIDUAL" ? Residual : "本机虚拟网卡或 IPv4 尚未就绪。");
            }
            if (output != "GRANTED" || !isCurrent())
            {
                bool clean = await RevokeOwnedAsync(new[] { id }).ConfigureAwait(false);
                return new(false, !clean ? Unverified : output == "GRANTED"
                    ? "房间或队友已变化，本次规则已撤销。"
                    : "未能添加游戏入站规则，已确认本次规则未遗留。请检查管理员权限与 Windows 防火墙。");
            }

            _grants[id] = new(scope, Verified: true);
            UpdateStatus("CLEAR");
            return new(true, $"已添加临时规则：{Describe(scope)}。");
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> RevokeIfStaleAsync(Func<GameFirewallScope, bool> isCurrent)
    {
        if (!await _gate.WaitAsync(0).ConfigureAwait(false)) return true;
        try
        {
            var stale = _grants.Where(item => !isCurrent(item.Value.Scope)).Select(item => item.Key).ToArray();
            return await RevokeOwnedAsync(stale).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> RevokeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { return await RevokeOwnedAsync(_grants.Keys.ToArray()).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    public async Task<GameFirewallResult> RemoveAllAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            string output = await RemoveAsync("$true", Array.Empty<Guid>()).ConfigureAwait(false);
            if (output != "CLEAR")
            {
                foreach (var id in _grants.Keys.ToArray()) _grants[id] = _grants[id] with { Verified = false };
                UpdateStatus("FAILED");
                return new(false, Status.Message);
            }
            _grants.Clear();
            UpdateStatus("CLEAR");
            return new(true, "已确认没有遗留的 NexDesk 联机防火墙规则。");
        }
        finally { _gate.Release(); }
    }

    private async Task<bool> RevokeOwnedAsync(Guid[] ids)
    {
        if (ids.Length == 0) return true;
        var remaining = _grants.Keys.Except(ids);
        string output = await RemoveAsync($"$_.Name -in {RuleNames(ids)}", remaining).ConfigureAwait(false);
        if (output is not ("CLEAR" or "RESIDUAL"))
        {
            foreach (var id in ids) _grants[id] = _grants[id] with { Verified = false };
            UpdateStatus("FAILED");
            return false;
        }
        foreach (var id in ids) _grants.Remove(id);
        UpdateStatus(output);
        return true;
    }

    private Task<string> RemoveAsync(string filter, IEnumerable<Guid> remaining) =>
        RunAsync(
            $"foreach ($rule in @(Get-NexDeskGameRules | Where-Object {{ {filter} }})) {{\n" +
            "  Remove-NetFirewallRule -PolicyStore PersistentStore -Name $rule.Name -ErrorAction Stop\n" +
            "}\n" +
            "$remaining = @(Get-NexDeskGameRules)\n" +
            $"if (@($remaining | Where-Object {{ {filter} }}).Count -gt 0) {{ 'FAILED' }}\n" +
            $"elseif (@($remaining | Where-Object {{ $_.Name -notin {RuleNames(remaining)} }}).Count -gt 0) {{ 'RESIDUAL' }} else {{ 'CLEAR' }}");

    private static string RuleNames(IEnumerable<Guid> ids) =>
        "@(" + string.Join(", ", ids.Select(id => $"'{RulePrefix}{id:N}'")) + ")";

    private static string Describe(GameFirewallScope scope) =>
        $"{scope.PeerIpv4} → 本机 {scope.Protocol} {scope.Port}（NexDeskMesh）";

    private void UpdateStatus(string outcome)
    {
        if (_grants.Values.Any(item => !item.Verified)) outcome = "FAILED";
        var descriptions = _grants.Values.Where(item => item.Verified).Select(item => Describe(item.Scope)).ToArray();
        string message = outcome switch
        {
            "RESIDUAL" => Residual,
            "CLEAR" when descriptions.Length == 0 => Disabled,
            "CLEAR" => "本房间临时规则：" + string.Join("，", descriptions) + "。",
            _ => Unverified,
        };
        _exitWarning = outcome == "CLEAR" ? null : message;
        _status = new(message, Warning: outcome != "CLEAR", Granted: descriptions.Length != 0);
    }

    private async Task<string> RunAsync(string commands) =>
        (await _run("$ErrorActionPreference = 'Stop'\n" + FindOwnedRules + commands).ConfigureAwait(false)).Trim();

    private static string RunWithPolicyLock(string script)
    {
        // Both clients use the same adapter and policy store. Serialize the check and mutation across them.
        try
        {
            using var mutex = new Mutex(false, @"Global\NexDesk.Mesh.GameFirewall");
            try
            {
                if (!mutex.WaitOne(TimeSpan.FromSeconds(5))) return "BUSY";
            }
            catch (AbandonedMutexException) { /* The previous client exited while holding the lock. */ }

            try { return GameNetTuner.RunPowerShell(script, 12000); }
            finally { mutex.ReleaseMutex(); }
        }
        catch (UnauthorizedAccessException) { return "ACCESS_DENIED"; }
        catch (WaitHandleCannotBeOpenedException) { return "LOCK_UNAVAILABLE"; }
    }

    private static string BuildGrantScript(GameFirewallScope scope, Guid id, IEnumerable<Guid> existing) =>
        $"if (@(Get-NexDeskGameRules | Where-Object {{ $_.Name -notin {RuleNames(existing)} }}).Count -gt 0) {{ 'RESIDUAL'; exit }}\n" +
        $"$alias = '{EasyTierEngine.DeviceName}'\n" +
        $"if (-not (Get-NetIPAddress -InterfaceAlias $alias -AddressFamily IPv4 | Where-Object IPAddress -eq '{scope.LocalIpv4}')) {{ 'NOADAPTER'; exit }}\n" +
        $"New-NetFirewallRule -PolicyStore PersistentStore -Name '{RulePrefix}{id:N}' -DisplayName 'NexDesk Mesh - Game inbound' " +
        $"-Direction Inbound -Action Allow -InterfaceAlias $alias -RemoteAddress '{scope.PeerIpv4}/32' " +
        $"-Protocol {scope.Protocol} -LocalPort {scope.Port.ToString(CultureInfo.InvariantCulture)} -EdgeTraversalPolicy Block | Out-Null\n" +
        "'GRANTED'";
}
