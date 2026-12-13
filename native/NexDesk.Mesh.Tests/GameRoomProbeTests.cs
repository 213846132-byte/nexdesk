using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using NexDesk.Mesh.Core;
using Xunit;

namespace NexDesk.Mesh.Tests;

public sealed class GameRoomProbeTests
{
    private static readonly GameRoomProbeOptions Vanilla = new("Test Game", "1.0", "", false);
    private static readonly int LoopbackIndex = NetworkInterface.GetAllNetworkInterfaces()
        .Single(adapter => adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
        .GetIPProperties().GetIPv4Properties().Index;

    [Fact]
    public async Task ActivatedPeersExchangeRealUdpAndReleaseBothPorts()
    {
        var (first, second) = TwoLocalEndpoints();
        string code = GameRoomProbe.NewCode();
        var left = Start(first, second, Vanilla with { AllowBroadcast = true }, code, offer: true);
        GameRoomProbe? right = null;
        try
        {
            right = Start(second, first, Vanilla with { Version = "1.1", Mods = "A 1.0" }, code, offer: false);
            await Until(() => left.Result.PeerConfirmed && right.Result.PeerConfirmed);

            foreach (var probe in new[] { left, right })
            {
                Assert.False(probe.Result.VersionMatches);
                Assert.False(probe.Result.ModsMatch);
                Assert.False(probe.Result.BroadcastAllowed);
                Assert.False(probe.Result.BroadcastReceived);
                Assert.False(probe.Result.BroadcastDelivered);
            }
        }
        finally
        {
            await left.StopAsync();
            if (right != null) await right.StopAsync();
        }

        Assert.True(left.Result.SocketReleased);
        Assert.True(right!.Result.SocketReleased);
        using var firstReopened = GameRoomProbe.OpenSocket(first, LoopbackIndex, false);
        using var secondReopened = GameRoomProbe.OpenSocket(second, LoopbackIndex, false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WrongPairingCodeOrRoomCannotAuthorizePeer(bool wrongRoom)
    {
        var (first, second) = TwoLocalEndpoints();
        string code = GameRoomProbe.NewCode();
        var left = Start(first, second, Vanilla, code, offer: true);
        var right = Start(second, first, Vanilla, wrongRoom ? code : GameRoomProbe.NewCode(),
            offer: false, room: wrongRoom ? "different-room" : "loopback-room");
        try
        {
            await Task.Delay(1100);
            Assert.False(left.Result.PeerConfirmed);
            Assert.False(right.Result.PeerConfirmed);
            Assert.Null(left.Result.VersionMatches);
            Assert.Null(right.Result.ModsMatch);
        }
        finally
        {
            await Task.WhenAll(left.StopAsync(), right.StopAsync());
        }
    }

    [Fact]
    public async Task BothOptedInPeersSendAndReceiveDirectedBroadcast()
    {
        var (first, second) = TwoLocalEndpoints();
        string code = GameRoomProbe.NewCode();
        var options = Vanilla with { AllowBroadcast = true };
        var left = Start(first, second, options, code, offer: true);
        var right = Start(second, first, options, code, offer: false);
        try
        {
            await Until(() => left.Result.BroadcastDelivered && left.Result.BroadcastReceived &&
                right.Result.BroadcastDelivered && right.Result.BroadcastReceived);
            Assert.True(left.Result.PeerConfirmed);
            Assert.True(right.Result.PeerConfirmed);
            Assert.True(left.Result.ModsMatch);
            Assert.True(right.Result.ModsMatch);
            await Until(() => left.Result.SocketReleased && right.Result.SocketReleased);
            Assert.Equal("finished", left.Result.State);
            Assert.Equal("finished", right.Result.State);
        }
        finally { await Task.WhenAll(left.StopAsync(), right.StopAsync()); }
    }

    [Fact]
    public void AThirdVirtualMemberOrChangedAddressInvalidatesTheScope()
    {
        var local = IPAddress.Parse("10.144.144.11");
        var other = new IPEndPoint(IPAddress.Parse("10.144.144.12"), 24642);
        var target = new GameRoomProbeTarget("peer", local, other, IPAddress.Parse("10.144.144.255"), 1);
        var snapshot = new MeshSnapshot
        {
            Node = new NodeSnapshot { Ipv4Cidr = "10.144.144.11/24" },
            Peers = new() { new PeerSnapshot { Id = "peer", Ipv4 = "10.144.144.12" } },
        };
        Assert.True(target.IsCurrent(snapshot));
        snapshot.Peers.Add(new PeerSnapshot { Id = "third", Ipv4 = "10.144.144.13" });
        Assert.False(target.IsCurrent(snapshot));
        snapshot.Peers.Clear();
        snapshot.Peers.Add(new PeerSnapshot { Id = "peer", Ipv4 = "10.144.144.14" });
        Assert.False(target.IsCurrent(snapshot));
    }

    [Fact]
    public async Task LeavingScopeRetiresTheSocketWithoutAnotherApiCall()
    {
        var (first, second) = TwoLocalEndpoints();
        using var roomLifetime = new CancellationTokenSource();
        var check = Start(first, second, Vanilla, GameRoomProbe.NewCode(), offer: true, lifetime: roomLifetime.Token);
        try
        {
            Assert.Throws<SocketException>(() => GameRoomProbe.OpenSocket(first, LoopbackIndex, false));
            roomLifetime.Cancel();
            await Until(() => check.Result.SocketReleased);
            Assert.Equal("stopped", check.Result.State);
            using var reopened = GameRoomProbe.OpenSocket(first, LoopbackIndex, false);
        }
        finally { await check.StopAsync(); }
    }

    [Fact]
    public async Task BothPeersMustMatchTheGameProfileIncludingModOrder()
    {
        var (first, second) = TwoLocalEndpoints();
        string code = GameRoomProbe.NewCode();
        var left = Start(first, second, Vanilla with { Mods = "A 1.0\nB 2.0" }, code, offer: true);
        var right = Start(second, first, Vanilla with { Mods = "B 2.0\nA 1.0" }, code, offer: false);
        try
        {
            await Until(() => left.Result.PeerConfirmed && right.Result.PeerConfirmed);
            Assert.True(left.Result.VersionMatches);
            Assert.True(right.Result.VersionMatches);
            Assert.False(left.Result.ModsMatch);
            Assert.False(right.Result.ModsMatch);
        }
        finally { await Task.WhenAll(left.StopAsync(), right.StopAsync()); }
    }

    private static GameRoomProbe Start(IPEndPoint local, IPEndPoint peer, GameRoomProbeOptions options, string code,
        bool offer, string room = "loopback-room", CancellationToken lifetime = default)
    {
        var target = new GameRoomProbeTarget("test-peer", IPAddress.Loopback, peer,
            IPAddress.Parse("127.255.255.255"), LoopbackIndex);
        var bind = options.AllowBroadcast ? new IPEndPoint(IPAddress.Any, local.Port) : local;
        return new GameRoomProbe("local-room-id", room, target, options, code, offer, () => true, lifetime, bind);
    }

    private static (IPEndPoint, IPEndPoint) TwoLocalEndpoints()
    {
        using var first = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var second = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)first.Client.LocalEndPoint!, (IPEndPoint)second.Client.LocalEndPoint!);
    }

    private static async Task Until(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!predicate()) await Task.Delay(25, timeout.Token);
    }
}
