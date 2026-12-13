using System.Text.Json;
using NexDesk.Mesh.Core;
using Xunit;

namespace NexDesk.Mesh.Tests;

public sealed class GameFirewallTests
{
    private const string Room = "selected-room";
    private const string Peer = "selected-peer";
    private const string Ip = "10.144.144.8";

    [Fact]
    public async Task FailedStartupInspectionIsVisibleButDoesNotBlockExit()
    {
        var policy = new SimulatedPolicy("TIMEOUT", "RESIDUAL", "ACCESS_DENIED", "CLEAR");
        await policy.Firewall.InspectAsync();
        Assert.True(policy.Firewall.Status.Warning);
        Assert.Null(policy.Firewall.ExitWarning);
        Assert.True(await policy.Firewall.RevokeAsync());
        Assert.Null(policy.Firewall.ExitWarning);
        await policy.Firewall.InspectAsync();
        string? existing = policy.Firewall.ExitWarning;
        Assert.NotNull(existing);
        await policy.Firewall.InspectAsync();
        Assert.Equal(existing, policy.Firewall.ExitWarning);
        await policy.Firewall.InspectAsync();
        Assert.False(policy.Firewall.Status.Warning);
        Assert.Null(policy.Firewall.ExitWarning);
    }

    [Fact]
    public async Task FailedCleanupStillWarnsEvenIfNextInspectionIsUnavailable()
    {
        var policy = new SimulatedPolicy("ERROR", "TIMEOUT", "CLEAR");
        Assert.False((await policy.Firewall.RemoveAllAsync()).Ok);
        Assert.NotNull(policy.Firewall.ExitWarning);
        await policy.Firewall.InspectAsync();
        Assert.NotNull(policy.Firewall.ExitWarning);
        Assert.True((await policy.Firewall.RemoveAllAsync()).Ok);
        Assert.Null(policy.Firewall.ExitWarning);
    }

    [Fact]
    public void PowerShellProgressIsNotPartOfTheResultAndFailedCommandsCannotReportSuccess()
    {
        // Pure fixture output. No host network policy is queried or changed.
        var success = GameNetTuner.RunPowerShell("Write-Progress -Activity fixture -Status testing; 'CLEAR'", 10000);
        Assert.Equal("CLEAR", success.Trim());
        var failure = GameNetTuner.RunPowerShell("'CLEAR'; exit 9", 10000);
        Assert.StartsWith("ERROR", failure);
    }

    [Fact]
    public async Task LegacySettingsAndStartupNeverCreateOrRemoveRules()
    {
        var oldSettings = JsonSerializer.Deserialize<MeshSettings>("{\"FirewallAllow\":true,\"Nickname\":\"old-host\"}");
        Assert.Equal("old-host", oldSettings!.Nickname);
        Assert.DoesNotContain("FirewallAllow", JsonSerializer.Serialize(oldSettings));

        var policy = new SimulatedPolicy("RESIDUAL");
        await policy.Firewall.InspectAsync();
        Assert.True(policy.Firewall.Status.Warning);
        Assert.False(policy.Firewall.Status.Granted);
        Assert.True(await policy.Firewall.RevokeAsync());
        var inspection = Assert.Single(policy.Scripts);
        Assert.Contains(GameFirewall.LegacyVlanRule, inspection);
        Assert.Contains(GameFirewall.LegacyCoreRule, inspection);
        Assert.Contains("PersistentStore", inspection);
        Assert.DoesNotContain("New-NetFirewallRule", inspection);
        Assert.DoesNotContain("Remove-NetFirewallRule", inspection);
    }

    [Theory]
    [InlineData("TCP", 25565)]
    [InlineData("UDP", 65535)]
    public async Task CreatesOnlyTheSelectedVirtualInterfaceHostPortAndProtocol(string protocol, int port)
    {
        var policy = new SimulatedPolicy("GRANTED", "CLEAR");
        Assert.True((await policy.Firewall.GrantAsync(Scope(port: port, protocol: protocol), () => true)).Ok);
        var script = Assert.Single(policy.Scripts);
        var command = Assert.Single(script.Split('\n').Where(line => line.StartsWith("New-NetFirewallRule")));
        Assert.Contains("Get-NetIPAddress -InterfaceAlias $alias -AddressFamily IPv4", script);
        Assert.Contains("$alias = 'NexDeskMesh'", script);
        Assert.Contains("-Direction Inbound -Action Allow -InterfaceAlias $alias -RemoteAddress '10.144.144.8/32'", command);
        Assert.Contains($"-Protocol {protocol} -LocalPort {port} -EdgeTraversalPolicy Block", command);
        Assert.DoesNotContain("-Program", command);
        Assert.DoesNotContain("Set-NetConnectionProfile", script);
        Assert.True(policy.Firewall.Status.Granted);

        Assert.True(await policy.Firewall.RevokeAsync());
        Assert.False(policy.Firewall.Status.Granted);
        Assert.Contains("Where-Object { $_.Name -in @('NexDesk-Mesh-Game-In-", policy.Scripts[1]);
        Assert.Contains("-Name $rule.Name -ErrorAction Stop", policy.Scripts[1]);
        Assert.True(await policy.Firewall.RevokeAsync());
        Assert.Equal(2, policy.Scripts.Count);
    }

    [Theory]
    [InlineData("Any", 25565, Ip, Peer)]
    [InlineData("", 25565, Ip, Peer)]
    [InlineData("TCP", 0, Ip, Peer)]
    [InlineData("TCP", 65536, Ip, Peer)]
    [InlineData("TCP", 25565, "10.144.144.0/24", Peer)]
    [InlineData("TCP", 25565, "10.144.144.8';", Peer)]
    [InlineData("UDP", 25565, "::ffff:10.144.144.8", Peer)]
    [InlineData("UDP", 25565, "10.144.144.008", Peer)]
    [InlineData("UDP", 25565, "255.255.255.255", Peer)]
    [InlineData("UDP", 25565, "10.144.144.1", Peer)]
    [InlineData("UDP", 25565, Ip, "different-peer")]
    public void RejectsMissingOrUntrustedScope(string protocol, int port, string ip, string peer)
    {
        Assert.Throws<ArgumentException>(() => GameFirewallScope.Resolve(Room, Snapshot(ip), peer, ip, port, protocol));
    }

    [Fact]
    public void ScopeRejectsLocalPeerDuplicateAddressChangedPeerRoomAndStaleSnapshot()
    {
        var scope = Scope();
        Assert.True(scope.IsCurrent(Room, Snapshot()));
        Assert.False(scope.IsCurrent(Room, Snapshot(cost: "Local")));
        Assert.False(scope.IsCurrent(Room, Snapshot(ip: "10.144.144.9")));
        Assert.False(scope.IsCurrent(Room, Snapshot(duplicate: true)));
        Assert.False(scope.IsCurrent(Room, Snapshot(at: DateTime.Now.AddSeconds(-9))));
        Assert.False(scope.IsCurrent("new-room", Snapshot()));
    }

    [Fact]
    public async Task ResidualRulesRequireExplicitCleanupBeforeCreatingAnotherGrant()
    {
        var policy = new SimulatedPolicy("RESIDUAL", "CLEAR", "GRANTED");
        Assert.False((await policy.Firewall.GrantAsync(Scope(), () => true)).Ok);
        Assert.True(policy.Firewall.Status.Warning);
        Assert.True((await policy.Firewall.RemoveAllAsync()).Ok);
        Assert.Contains("Where-Object { $true }", policy.Scripts[1]);
        Assert.True((await policy.Firewall.GrantAsync(Scope(), () => true)).Ok);
    }

    [Fact]
    public async Task FailedApplyKeepsOwnershipUntilCleanupIsVerified()
    {
        var policy = new SimulatedPolicy("TIMEOUT", "ERROR", "FAILED", "CLEAR");
        Assert.False((await policy.Firewall.GrantAsync(Scope(), () => true)).Ok);
        Assert.True(policy.Firewall.Status.Warning);
        Assert.False(policy.Firewall.Status.Granted);
        Assert.False((await policy.Firewall.GrantAsync(Scope(), () => true)).Ok);
        Assert.DoesNotContain("New-NetFirewallRule", policy.Scripts[2]);
        Assert.Equal(policy.Scripts[1], policy.Scripts[2]);
        Assert.True(await policy.Firewall.RevokeAsync());
        Assert.False(policy.Firewall.Status.Warning);
    }

    [Fact]
    public async Task MultipleExplicitGrantsCoexistAndOnlyStalePeerRulesAreRevoked()
    {
        const string secondIp = "10.144.144.9";
        const string secondId = "second-peer";
        var first = Scope();
        var bothPeers = Snapshot();
        bothPeers.Peers.Add(new() { Id = secondId, Ipv4 = secondIp, Cost = "p2p" });
        var second = GameFirewallScope.Resolve(Room, bothPeers, secondId, secondIp, 27015, "UDP");

        var policy = new SimulatedPolicy("GRANTED", "GRANTED", "CLEAR", "RESIDUAL");
        Assert.True((await policy.Firewall.GrantAsync(first, () => true)).Ok);
        Assert.True((await policy.Firewall.GrantAsync(first, () => true)).Ok);
        Assert.Single(policy.Scripts);
        Assert.True((await policy.Firewall.GrantAsync(second, () => true)).Ok);
        Assert.Contains("-LocalPort 27015", policy.Scripts[1]);
        Assert.Contains(Ip, policy.Firewall.Status.Message);
        Assert.Contains(secondIp, policy.Firewall.Status.Message);

        var firstRule = policy.Scripts[0].Split("-Name '")[1].Split("'")[0];
        var secondRule = policy.Scripts[1].Split("-Name '")[1].Split("'")[0];
        var onlySecond = Snapshot();
        onlySecond.Peers.RemoveAt(0);
        onlySecond.Peers.Add(bothPeers.Peers[1]);
        Assert.True(await policy.Firewall.RevokeIfStaleAsync(scope => scope.IsCurrent(Room, onlySecond)));
        Assert.Contains($"Where-Object {{ $_.Name -in @('{firstRule}') }}", policy.Scripts[2]);
        Assert.DoesNotContain($"Where-Object {{ $_.Name -in @('{secondRule}') }}", policy.Scripts[2]);
        Assert.True(policy.Firewall.Status.Granted);
        Assert.DoesNotContain(Ip, policy.Firewall.Status.Message);

        Assert.True(await policy.Firewall.RevokeAsync());
        Assert.Contains($"Where-Object {{ $_.Name -in @('{secondRule}') }}", policy.Scripts[3]);
        Assert.True(policy.Firewall.Status.Warning);
        Assert.False(policy.Firewall.Status.Granted);
    }

    [Fact]
    public async Task ExitDuringApplyWaitsForRollbackAndDoesNotRestoreConsent()
    {
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scripts = new List<string>();
        var firewall = new GameFirewall(script =>
        {
            scripts.Add(script);
            if (scripts.Count > 1) return Task.FromResult("CLEAR");
            started.SetResult(true);
            return reply.Task;
        });
        using var room = new CancellationTokenSource();
        Task<GameFirewallResult> grant = firewall.GrantAsync(Scope(), () => !room.IsCancellationRequested);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        room.Cancel();
        Task<bool> exit = firewall.RevokeAsync();
        Assert.False(exit.IsCompleted);
        reply.SetResult("GRANTED");
        Assert.False((await grant).Ok);
        Assert.True(await exit);
        Assert.False(firewall.Status.Granted);
        Assert.Equal(2, scripts.Count);
    }

    private static GameFirewallScope Scope(int port = 25565, string protocol = "TCP") =>
        GameFirewallScope.Resolve(Room, Snapshot(), Peer, Ip, port, protocol);

    private static MeshSnapshot Snapshot(string ip = Ip, string cost = "p2p", bool duplicate = false, DateTime? at = null)
    {
        var peers = new List<PeerSnapshot> { new() { Id = Peer, Ipv4 = ip, Cost = cost } };
        if (duplicate) peers.Add(new() { Id = "another", Ipv4 = ip, Cost = cost });
        return new MeshSnapshot { At = at ?? DateTime.Now, Node = new() { Ipv4Cidr = "10.144.144.1/24" }, Peers = peers };
    }

    private sealed class SimulatedPolicy
    {
        public List<string> Scripts { get; } = new();
        public GameFirewall Firewall { get; }

        public SimulatedPolicy(params string[] replies)
        {
            var queue = new Queue<string>(replies);
            Firewall = new GameFirewall(script =>
            {
                Scripts.Add(script);
                return Task.FromResult(queue.Dequeue());
            });
        }
    }
}
