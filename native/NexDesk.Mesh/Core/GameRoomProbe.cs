using System;
using System.Buffers.Binary;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace NexDesk.Mesh.Core;

internal sealed record GameRoomProbeTarget(string PeerId, IPAddress Local, IPEndPoint Peer, IPAddress? Broadcast, int InterfaceIndex)
{
    public static GameRoomProbeTarget Resolve(MeshSnapshot snapshot, string peerId, int port, bool allowBroadcast)
    {
        if (string.IsNullOrEmpty(peerId)) throw new ArgumentException("请选择当前房间内的队友。");
        var local = RoomAddress(snapshot.Node?.Ipv4);
        var peer = RoomPeer(snapshot, peerId);
        var adapter = GameNetTuner.FindAdapter();
        if (local == null || peer == null || adapter?.OperationalStatus != OperationalStatus.Up)
            throw new InvalidOperationException("请等待虚拟网卡就绪；实测仅支持当前房间内恰好两台有虚拟 IPv4 的设备。");

        var properties = adapter.GetIPProperties();
        var address = properties.UnicastAddresses.SingleOrDefault(item => item.Address.Equals(local));
        var ipv4 = properties.GetIPv4Properties();
        if (address == null || ipv4 == null || peer.Equals(local))
            throw new InvalidOperationException("两台设备必须拥有不同且有效的虚拟 IPv4。");
        var endpoint = new IPEndPoint(peer, port);
        if (!allowBroadcast) return new GameRoomProbeTarget(peerId, local, endpoint, null, ipv4.Index);
        if (address.PrefixLength is < 1 or > 30)
            throw new InvalidOperationException("当前虚拟网卡没有可用的 IPv4 广播网段。");

        uint localBits = Bits(local);
        uint peerBits = Bits(peer);
        uint mask = uint.MaxValue << (32 - address.PrefixLength);
        uint network = localBits & mask;
        uint broadcast = network | ~mask;
        if ((peerBits & mask) != network || peerBits == network || peerBits == broadcast ||
            localBits == network || localBits == broadcast)
            throw new InvalidOperationException("两台设备必须使用同一虚拟网段内不同的主机地址。");

        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, broadcast);
        return new GameRoomProbeTarget(peerId, local, endpoint, new IPAddress(bytes), ipv4.Index);
    }

    public bool IsCurrent(MeshSnapshot snapshot) =>
        Local.Equals(RoomAddress(snapshot.Node?.Ipv4)) && Peer.Address.Equals(RoomPeer(snapshot, PeerId));

    public static bool HasRoomAddress(IPAddress address) =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(adapter => string.Equals(adapter.Name, EasyTierEngine.DeviceName, StringComparison.OrdinalIgnoreCase))
            .Any(adapter => adapter.GetIPProperties().UnicastAddresses.Any(item => item.Address.Equals(address)));

    private static uint Bits(IPAddress address) => BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());

    private static IPAddress? RoomPeer(MeshSnapshot snapshot, string peerId)
    {
        var peers = snapshot.Peers.Where(peer => !peer.IsLocal && RoomAddress(peer.Ipv4) != null).Take(2).ToArray();
        return peers.Length == 1 && peers[0].Id == peerId ? RoomAddress(peers[0].Ipv4) : null;
    }

    private static IPAddress? RoomAddress(string? text)
    {
        if (!IPAddress.TryParse(text, out var address) || address.AddressFamily != AddressFamily.InterNetwork)
            return null;
        byte first = address.GetAddressBytes()[0];
        return first is 0 or 127 or >= 224 ? null : address;
    }
}

internal sealed record GameRoomProbeOptions(string Game, string Version, string Mods, bool AllowBroadcast)
{
    public byte[] Fingerprints(byte[] key)
    {
        var mods = Mods.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim()).Where(line => line.Length > 0).ToArray();
        // Preserve declaration order. Some games require identical mod load order.
        return HMACSHA256.HashData(key, JsonSerializer.SerializeToUtf8Bytes(new[] { "version", Game, Version }))
            .Concat(HMACSHA256.HashData(key, JsonSerializer.SerializeToUtf8Bytes(new { mods }))).ToArray();
    }
}

internal sealed record GameRoomProbeResult(
    string Id, string RoomId, string PeerId, string PeerIpv4, int Port, DateTimeOffset ExpiresAt, string State,
    bool PeerConfirmed = false, bool? VersionMatches = null, bool? ModsMatch = null,
    bool BroadcastAllowed = false, bool BroadcastReceived = false, bool BroadcastDelivered = false,
    bool SocketReleased = false, string? Detail = null);

internal sealed class GameRoomProbe
{
    // Winsock restricts this otherwise wildcard-bound broadcast socket to the named virtual interface.
    private const SocketOptionName IpIfList = (SocketOptionName)28;
    private const SocketOptionName IpAddIfList = (SocketOptionName)29;
    private const SocketOptionName IpUnicastIf = (SocketOptionName)31;
    private const int NonceSize = 16;
    private const int TagSize = 32;
    private const int ProfileOffset = 2 + 2 * NonceSize;
    private const int SignedSize = ProfileOffset + 2 * TagSize;
    private const int PacketSize = SignedSize + TagSize;
    private const byte Hello = 1, Ready = 2, Broadcast = 3, Receipt = 4;
    private static readonly byte[] EmptyNonce = new byte[NonceSize];
    private static readonly TimeSpan RoundLength = TimeSpan.FromMilliseconds(450);
    private readonly GameRoomProbeTarget _target;
    private readonly GameRoomProbeOptions _options;
    private readonly byte[] _key;
    private readonly byte[] _profile;
    private readonly byte[] _nonce = RandomNumberGenerator.GetBytes(NonceSize);
    private readonly bool _offer;
    private volatile GameRoomProbeResult _result;
    private readonly CancellationTokenSource _lifetime;
    private readonly Task _run;
    private byte[]? _peerNonce;

    public GameRoomProbeResult Result => _result;
    public IPAddress LocalAddress => _target.Local;

    public static string NewCode() => Convert.ToHexString(RandomNumberGenerator.GetBytes(NonceSize));

    public GameRoomProbe(string roomId, string networkName, GameRoomProbeTarget target, GameRoomProbeOptions options,
        string code, bool offer, Func<bool> inScope, CancellationToken roomLifetime)
        : this(roomId, networkName, target, options, code, offer, inScope, roomLifetime,
            new IPEndPoint(options.AllowBroadcast ? IPAddress.Any : target.Local, target.Peer.Port))
    {
    }

    internal GameRoomProbe(string roomId, string networkName, GameRoomProbeTarget target, GameRoomProbeOptions options,
        string code, bool offer, Func<bool> inScope, CancellationToken roomLifetime, IPEndPoint bind)
    {
        _target = target;
        _options = options;
        _offer = offer;
        var endpoints = new[] { new IPEndPoint(target.Local, bind.Port).ToString(), target.Peer.ToString() };
        Array.Sort(endpoints, StringComparer.Ordinal);
        var scope = JsonSerializer.SerializeToUtf8Bytes(new { Protocol = "NexDesk Room Check 1", networkName, endpoints });
        byte[] pairingKey = Convert.FromHexString(code);
        if (pairingKey.Length != NonceSize) throw new ArgumentException("配对码必须为 32 位十六进制字符。");
        _key = HMACSHA256.HashData(pairingKey, scope);
        CryptographicOperations.ZeroMemory(pairingKey);
        _profile = options.Fingerprints(_key);
        _result = new GameRoomProbeResult(Guid.NewGuid().ToString("N"), roomId, target.PeerId, target.Peer.Address.ToString(),
            target.Peer.Port, DateTimeOffset.UtcNow.AddSeconds(90), "waiting");
        Socket socket = OpenSocket(bind, target.InterfaceIndex, options.AllowBroadcast);
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(roomLifetime);
        var cancellationToken = _lifetime.Token;
        _run = Task.Run(() => RunAsync(socket, inScope, cancellationToken));
    }

    internal static Socket OpenSocket(IPEndPoint bind, int interfaceIndex, bool allowBroadcast)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.ExclusiveAddressUse = true;
            socket.EnableBroadcast = allowBroadcast;
            socket.Ttl = 1;
            socket.SetSocketOption(SocketOptionLevel.IP, IpIfList, true);
            socket.SetSocketOption(SocketOptionLevel.IP, IpAddIfList, interfaceIndex);
            socket.SetSocketOption(SocketOptionLevel.IP, IpUnicastIf, IPAddress.HostToNetworkOrder(interfaceIndex));
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
            socket.Bind(bind);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public async Task StopAsync()
    {
        // Use the same task for each stop. The socket has closed before this returns.
        lock (_lifetime)
        {
            if (!_result.SocketReleased) _lifetime.Cancel();
        }
        await _run.ConfigureAwait(false);
    }

    private async Task RunAsync(Socket socket, Func<bool> inScope, CancellationToken cancellationToken)
    {
        string end = "expired";
        string? detail = null;
        var buffer = new byte[PacketSize + 1];
        try
        {
            using var lease = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lease.CancelAfter(TimeSpan.FromSeconds(90));
            DateTimeOffset? settleAt = null;
            while (!lease.IsCancellationRequested && inScope())
            {
                if (_result.PeerConfirmed)
                {
                    // Keep sending briefly after success so the peer can receive its final receipt.
                    bool done = !_result.BroadcastAllowed || (_result.BroadcastReceived && _result.BroadcastDelivered);
                    settleAt ??= DateTimeOffset.UtcNow.AddSeconds(12);
                    if (done && settleAt > DateTimeOffset.UtcNow.AddSeconds(3))
                        settleAt = DateTimeOffset.UtcNow.AddSeconds(3);
                    if (DateTimeOffset.UtcNow >= settleAt)
                    {
                        end = "finished";
                        break;
                    }
                }

                if (_peerNonce != null) await SendAsync(socket, Ready, _target.Peer, lease.Token).ConfigureAwait(false);
                else if (!_offer) await SendAsync(socket, Hello, _target.Peer, lease.Token).ConfigureAwait(false);

                if (_result.BroadcastAllowed && _target.Broadcast is { } broadcast && inScope())
                {
                    if (!_result.BroadcastDelivered)
                        await SendAsync(socket, Broadcast, new IPEndPoint(broadcast, _target.Peer.Port), lease.Token)
                            .ConfigureAwait(false);
                    if (_result.BroadcastReceived)
                        await SendAsync(socket, Receipt, _target.Peer, lease.Token).ConfigureAwait(false);
                }

                using var round = CancellationTokenSource.CreateLinkedTokenSource(lease.Token);
                round.CancelAfter(RoundLength);
                while (!round.IsCancellationRequested)
                {
                    try
                    {
                        var packet = await socket.ReceiveMessageFromAsync(buffer.AsMemory(), SocketFlags.None,
                            new IPEndPoint(IPAddress.Any, 0), round.Token).ConfigureAwait(false);
                        if (inScope()) Accept(packet, buffer);
                    }
                    catch (OperationCanceledException) when (round.IsCancellationRequested) { break; }
                    catch (SocketException error) when (error.SocketErrorCode is SocketError.MessageSize or SocketError.ConnectionReset) { }
                }
            }
            if (!inScope()) end = "stopped";
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is SocketException or NetworkInformationException)
        {
            end = "failed";
            detail = "虚拟网卡上的 UDP 收发失败，请检查网卡与游戏端口占用。";
        }
        finally
        {
            socket.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            CryptographicOperations.ZeroMemory(_profile);
            lock (_lifetime)
            {
                _result = _result with { State = cancellationToken.IsCancellationRequested ? "stopped" : end,
                    SocketReleased = true, Detail = detail };
                _lifetime.Dispose();
            }
        }
    }

    private async Task SendAsync(Socket socket, byte kind, IPEndPoint destination, CancellationToken cancellationToken)
    {
        var packet = new byte[PacketSize];
        packet[0] = kind;
        _nonce.CopyTo(packet, 2);
        (_peerNonce ?? EmptyNonce).CopyTo(packet, 2 + NonceSize);
        if (kind == Ready)
        {
            packet[1] = _options.AllowBroadcast ? (byte)1 : (byte)0;
            _profile.CopyTo(packet, ProfileOffset);
        }
        HMACSHA256.HashData(_key, packet.AsSpan(0, SignedSize)).CopyTo(packet, SignedSize);
        await socket.SendToAsync(packet.AsMemory(), SocketFlags.None, destination, cancellationToken).ConfigureAwait(false);
    }

    private void Accept(SocketReceiveMessageFromResult packet, byte[] bytes)
    {
        if (packet.ReceivedBytes != PacketSize || !_target.Peer.Equals(packet.RemoteEndPoint) ||
            packet.PacketInformation.Interface != _target.InterfaceIndex)
            return;
        byte kind = bytes[0];
        var destination = packet.PacketInformation.Address;
        if (!destination.Equals(kind == Broadcast ? _target.Broadcast : _target.Local)) return;
        if (!CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(_key, bytes.AsSpan(0, SignedSize)),
            bytes.AsSpan(SignedSize, TagSize))) return;

        var nonce = bytes.AsSpan(2, NonceSize);
        var recipient = bytes.AsSpan(2 + NonceSize, NonceSize);
        if (kind == Hello && _offer && !_result.PeerConfirmed && recipient.SequenceEqual(EmptyNonce))
        {
            _peerNonce = nonce.ToArray();
            return;
        }
        if (!recipient.SequenceEqual(_nonce) || (_peerNonce != null && !nonce.SequenceEqual(_peerNonce))) return;
        if (kind == Ready && (!_offer || _peerNonce != null) && !_result.PeerConfirmed)
        {
            _peerNonce = nonce.ToArray();
            _result = _result with
            {
                State = "testing",
                PeerConfirmed = true,
                VersionMatches = bytes.AsSpan(ProfileOffset, TagSize).SequenceEqual(_profile.AsSpan(0, TagSize)),
                ModsMatch = bytes.AsSpan(ProfileOffset + TagSize, TagSize).SequenceEqual(_profile.AsSpan(TagSize, TagSize)),
                BroadcastAllowed = _options.AllowBroadcast && bytes[1] == 1,
            };
        }
        if (!_result.BroadcastAllowed) return;
        if (kind == Broadcast) _result = _result with { BroadcastReceived = true };
        if (kind == Receipt) _result = _result with { BroadcastDelivered = true };
    }
}
