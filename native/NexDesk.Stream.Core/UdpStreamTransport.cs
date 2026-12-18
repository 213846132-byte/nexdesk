using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;

namespace NexDesk.Stream.Core;

/// <summary>
/// Receives a verified packet. <paramref name="payload"/> aliases the pooled receive buffer and is
/// only valid for the duration of the callback. The handler runs on the transport's receive thread.
/// </summary>
public delegate void StreamPacketHandler(in PacketHeader header, ReadOnlySpan<byte> payload, IPAddress remoteAddress, int remotePort);

/// <summary>128-bit sliding anti-replay window over a 32-bit wrapping packet sequence.</summary>
internal struct ReplayWindow
{
    private bool _initialized;
    private uint _highest;
    private ulong _low;  // bits 0..63  = highest - 0 .. highest - 63
    private ulong _high; // bits 64..127 = highest - 64 .. highest - 127

    public bool TryAccept(uint sequence, out bool advanced)
    {
        if (!_initialized)
        {
            _initialized = true;
            _highest = sequence;
            _low = 1UL; // bit 0 = the current highest is already seen
            _high = 0UL;
            advanced = true;
            return true;
        }

        int delta = unchecked((int)(sequence - _highest));
        if (delta > 0)
        {
            if (delta >= 128)
            {
                _low = 1UL;
                _high = 0UL;
            }
            else
            {
                ShiftLeft(ref _low, ref _high, delta);
                _low |= 1UL;
            }
            _highest = sequence;
            advanced = true;
            return true;
        }
        if (delta == 0)
        {
            advanced = false;
            return false;
        }

        long distance = -(long)delta;
        if (distance > 127)
        {
            advanced = false;
            return false;
        }
        int bit = (int)distance;
        ulong mask = 1UL << (bit & 63);
        if (bit < 64)
        {
            if ((_low & mask) != 0)
            {
                advanced = false;
                return false;
            }
            _low |= mask;
        }
        else
        {
            if ((_high & mask) != 0)
            {
                advanced = false;
                return false;
            }
            _high |= mask;
        }
        advanced = false;
        return true;
    }

    private static void ShiftLeft(ref ulong low, ref ulong high, int shift)
    {
        if (shift >= 64)
        {
            high = low << (shift - 64);
            low = 0;
        }
        else
        {
            high = (high << shift) | (low >> (64 - shift));
            low <<= shift;
        }
    }
}

/// <summary>
/// Native low-allocation UDP transport for the NexDesk stream protocol:
/// <list type="bullet">
/// <item>IPv6 dual-mode socket with automatic IPv4 fallback when IPv6 is unavailable.</item>
/// <item>Disables Windows SIO_UDP_CONNRESET so ICMP port-unreachable never aborts the receive loop.</item>
/// <item>Receive buffer &gt;= 4 MB, send buffer &gt;= 2 MB; buffers rented from <see cref="ArrayPool{T}.Shared"/>.</item>
/// <item>Host mode: multiple sessions (<c>SessionId -&gt; per-session HMAC context</c>); the authenticated
/// peer endpoint is learned/updated only from valid packets that pass the per-session replay window,
/// and an existing peer only migrates on a strictly advancing sequence.</item>
/// <item>Client mode: fixed server endpoint, single session id/context, also replay-protected.</item>
/// <item><see cref="Dispose"/> closes the socket, joins the receive thread, zeroes and disposes session keys.</item>
/// </list>
/// </summary>
public sealed class UdpStreamTransport : IDisposable
{
    public const int ReceiveBufferBytes = 4 * 1024 * 1024;
    public const int SendBufferBytes = 2 * 1024 * 1024;

    // SIO_UDP_CONNRESET: turns off WSAECONNRESET on UDP sockets when an ICMP port-unreachable arrives.
    private const int SioUdpConnReset = -1744830452;
    private const int ReceiveTimeoutMilliseconds = 100;
    private const int ReceiveScratchBytes = 2048; // covers the 1428-byte max datagram with margin
    private const int DisposeJoinMilliseconds = 2000;

    private sealed class SessionEntry
    {
        public PacketAuthContext Auth = null!;
        public IPEndPoint? Peer; // endpoint in the socket's own address family, ready for SendTo
        public long OutgoingSequence;
        public ReplayWindow Replay;
    }

    /// <summary>
    /// Immutable IPEndPoint with a prebuilt native sockaddr buffer (and cached SocketAddress), so the
    /// send hot path can call native sendto without any per-packet SocketAddress/IPEndPoint allocation.
    /// </summary>
    private sealed class CachedIpEndPoint : IPEndPoint
    {
        private readonly SocketAddress _socketAddress;

        public CachedIpEndPoint(IPAddress address, int port)
            : base(address, port)
        {
            _socketAddress = base.Serialize();
            SockAddr = BuildSockAddr(address, port);
        }

        public byte[] SockAddr { get; }

        public override SocketAddress Serialize() => _socketAddress;

        private static byte[] BuildSockAddr(IPAddress address, int port)
        {
            byte[] bytes = address.GetAddressBytes();
            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                var sa = new byte[16];
                sa[0] = 2; // AF_INET (host byte order on Windows)
                sa[2] = (byte)(port >> 8);
                sa[3] = (byte)port;
                Buffer.BlockCopy(bytes, 0, sa, 4, 4);
                return sa;
            }
            else
            {
                var sa = new byte[28];
                sa[0] = 23; // AF_INET6
                sa[2] = (byte)(port >> 8);
                sa[3] = (byte)port;
                Buffer.BlockCopy(bytes, 0, sa, 8, 16);
                BinaryPrimitives.WriteUInt32LittleEndian(sa.AsSpan(24, 4), unchecked((uint)address.ScopeId));
                return sa;
            }
        }
    }

    /// <summary>
    /// Receive-thread-only cache of the current datagram source. Allocates a new endpoint object and
    /// mapped IPv4 address only when the source address/port actually changes; otherwise every packet
    /// reuses the cached immutable objects.
    /// </summary>
    private sealed class SourceEndpointCache
    {
        private IPAddress _rawAddress;
        private readonly byte[] _lastSockAddr = new byte[28];
        private int _lastSockAddrLen;

        public SourceEndpointCache(bool ipv6)
        {
            _rawAddress = ipv6 ? IPAddress.IPv6Any : IPAddress.Any;
            DisplayAddress = _rawAddress;
            SendTarget = new CachedIpEndPoint(_rawAddress, 0);
        }

        public IPEndPoint SendTarget { get; private set; }
        public IPAddress DisplayAddress { get; private set; }
        public int Port { get; private set; }

        public void Update(IPEndPoint remote)
        {
            IPAddress address = remote.Address;
            int port = remote.Port;
            if (port == Port && address.Equals(_rawAddress))
                return;
            _rawAddress = address;
            Port = port;
            _lastSockAddrLen = 0;
            DisplayAddress = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
            SendTarget = new CachedIpEndPoint(address, port);
        }

        public bool UpdateFromSockAddr(ReadOnlySpan<byte> sockAddr)
        {
            if (sockAddr.Length < 16)
                return false;
            ushort family = BinaryPrimitives.ReadUInt16LittleEndian(sockAddr);
            int expectedLen = family == 2 ? 16 : family == 23 ? 28 : 0;
            if (expectedLen == 0 || sockAddr.Length < expectedLen)
                return false;
            ReadOnlySpan<byte> slice = sockAddr.Slice(0, expectedLen);
            if (_lastSockAddrLen == expectedLen && slice.SequenceEqual(_lastSockAddr.AsSpan(0, expectedLen)))
                return true;

            int port = (slice[2] << 8) | slice[3];
            IPAddress address;
            if (family == 2)
            {
                address = new IPAddress(slice.Slice(4, 4));
            }
            else
            {
                long scopeId = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(24, 4));
                address = new IPAddress(slice.Slice(8, 16), scopeId);
            }

            slice.CopyTo(_lastSockAddr);
            _lastSockAddrLen = expectedLen;
            _rawAddress = address;
            Port = port;
            DisplayAddress = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
            SendTarget = new CachedIpEndPoint(address, port);
            return true;
        }
    }

    private readonly Socket _socket;
    private readonly bool _isHost;
    private readonly bool _isDualModeIPv6;
    private readonly uint _clientSessionId;
    private readonly PacketAuthContext? _clientAuth;
    private readonly IPEndPoint? _clientRemote;
    private readonly SourceEndpointCache _sourceCache;
    private readonly Dictionary<uint, SessionEntry> _sessions = new Dictionary<uint, SessionEntry>();
    private readonly object _sessionsGate = new object();
    // Serializes client sequence allocation + authenticated packet write so concurrent senders
    // (ABR feedback, ping, input, keyframe requests) cannot write GCM sequences out of order.
    private readonly object _clientSendGate = new object();
    // Tombs of every AES-256-GCM (SessionId, key fingerprint) pair ever registered on this
    // transport instance. Cleared only on Dispose. Re-registering the same key for the same session
    // would restart Sequence at 1 and reuse GCM nonces, so it is rejected outright.
    private readonly List<(uint SessionId, byte[] Fingerprint)> _usedGcmKeys = new List<(uint SessionId, byte[])>();
    private const int GcmKeyFingerprintBytes = 16;
    private readonly Thread _receiveThread;
    private readonly long _originTimestamp;

    private volatile bool _disposed;
    private int _disposeState;
    private long _clientSequence;
    private ReplayWindow _clientReplay;
    private long _acceptedPackets;
    private long _rejectedPackets;
    private long _handlerErrors;

    private UdpStreamTransport(
        Socket socket,
        bool isDualModeIPv6,
        bool isHost,
        uint clientSessionId,
        PacketAuthContext? clientAuth,
        IPEndPoint? clientRemote,
        StreamPacketHandler? handler)
    {
        _socket = socket;
        _isDualModeIPv6 = isDualModeIPv6;
        _isHost = isHost;
        _clientSessionId = clientSessionId;
        _clientAuth = clientAuth;
        _clientRemote = clientRemote;
        _sourceCache = new SourceEndpointCache(isDualModeIPv6);
        PacketHandler = handler;

        LocalEndPoint = (IPEndPoint)socket.LocalEndPoint!;
        ReceiveBufferSize = socket.ReceiveBufferSize;
        SendBufferSize = socket.SendBufferSize;
        _originTimestamp = Stopwatch.GetTimestamp();

        _receiveThread = new Thread(ReceiveLoop)
        {
            IsBackground = true,
            Name = isHost ? "NexDesk.Stream.HostRx" : "NexDesk.Stream.ClientRx",
        };
        _receiveThread.Start();
    }

    /// <summary>Creates a host transport bound to <paramref name="port"/> (0 = OS-assigned ephemeral port).</summary>
    public static UdpStreamTransport CreateHost(int port, StreamPacketHandler? handler = null)
    {
        if (port < 0 || port > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));
        Socket socket = CreateBoundSocket(port, out bool ipv6);
        try
        {
            return new UdpStreamTransport(socket, ipv6, isHost: true, 0, null, null, handler);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Creates a legacy HMAC-only client transport bound to an ephemeral local port and targeting <paramref name="remoteEndPoint"/>.</summary>
    public static UdpStreamTransport CreateClient(IPEndPoint remoteEndPoint, uint sessionId, ReadOnlySpan<byte> sessionKey, StreamPacketHandler? handler = null)
        => CreateClient(remoteEndPoint, sessionId, sessionKey, SessionSecurityMode.HmacAuthOnly, handler);

    /// <summary>Creates a client transport bound to an ephemeral local port and targeting <paramref name="remoteEndPoint"/>.</summary>
    public static UdpStreamTransport CreateClient(IPEndPoint remoteEndPoint, uint sessionId, ReadOnlySpan<byte> sessionKey, SessionSecurityMode securityMode, StreamPacketHandler? handler = null)
    {
        if (remoteEndPoint is null)
            throw new ArgumentNullException(nameof(remoteEndPoint));
        if (sessionKey.IsEmpty)
            throw new ArgumentException("Session key must not be empty.", nameof(sessionKey));
        Socket socket = CreateBoundSocket(0, out bool ipv6);
        PacketAuthContext? auth = null;
        try
        {
            IPEndPoint sendTarget = NormalizeForSocket(remoteEndPoint, ipv6);
            auth = new PacketAuthContext(sessionKey, securityMode, isHost: false);
            return new UdpStreamTransport(socket, ipv6, isHost: false, sessionId, auth, sendTarget, handler);
        }
        catch
        {
            auth?.Dispose();
            socket.Dispose();
            throw;
        }
    }

    public bool IsHost => _isHost;

    /// <summary>True when the transport runs on an IPv6 dual-mode socket (false = IPv4 fallback).</summary>
    public bool IsDualModeIPv6 => _isDualModeIPv6;

    /// <summary>Security mode used by this transport when it is a client (host sessions may mix modes).</summary>
    public SessionSecurityMode SecurityMode => _clientAuth?.SecurityMode ?? SessionSecurityMode.HmacAuthOnly;

    public IPEndPoint LocalEndPoint { get; }
    public int LocalPort => LocalEndPoint.Port;

    /// <summary>Actual OS receive buffer size (configured to at least <see cref="ReceiveBufferBytes"/>).</summary>
    public int ReceiveBufferSize { get; }

    /// <summary>Actual OS send buffer size (configured to at least <see cref="SendBufferBytes"/>).</summary>
    public int SendBufferSize { get; }

    public bool IsDisposed => _disposed;

    /// <summary>Handler invoked for every authenticated packet. May also be assigned after construction.</summary>
    public StreamPacketHandler? PacketHandler
    {
        get => _packetHandler;
        set => _packetHandler = value;
    }

    private volatile StreamPacketHandler? _packetHandler;

    public long AcceptedPackets => Interlocked.Read(ref _acceptedPackets);
    public long RejectedPackets => Interlocked.Read(ref _rejectedPackets);
    public long HandlerErrors => Interlocked.Read(ref _handlerErrors);

    // ---------------------------------------------------------------------
    // Host session registry
    // ---------------------------------------------------------------------

    /// <summary>
    /// Registers (or replaces) a host-side session key using <paramref name="securityMode"/>
    /// (default <see cref="SessionSecurityMode.HmacAuthOnly"/>). Replacing or disposing zeroes and
    /// frees the previous key's auth context. The peer endpoint and replay window start fresh per
    /// registration.
    /// </summary>
    public void RegisterSession(uint sessionId, ReadOnlySpan<byte> sessionKey, SessionSecurityMode securityMode = SessionSecurityMode.HmacAuthOnly)
    {
        if (!_isHost)
            throw new InvalidOperationException("Sessions can only be registered on a host transport.");
        if (sessionKey.IsEmpty)
            throw new ArgumentException("Session key must not be empty.", nameof(sessionKey));
        byte[]? fingerprint = securityMode == SessionSecurityMode.Aes256Gcm
            ? ComputeGcmKeyFingerprint(sessionKey)
            : null;
        var auth = new PacketAuthContext(sessionKey, securityMode, isHost: true);
        lock (_sessionsGate)
        {
            if (_disposed)
            {
                auth.Dispose();
                throw new ObjectDisposedException(nameof(UdpStreamTransport));
            }
            if (fingerprint is not null)
            {
                for (int i = 0; i < _usedGcmKeys.Count; i++)
                {
                    (uint usedSessionId, byte[] usedFingerprint) = _usedGcmKeys[i];
                    if (usedSessionId == sessionId && CryptographicOperations.FixedTimeEquals(usedFingerprint, fingerprint))
                    {
                        auth.Dispose();
                        throw new InvalidOperationException(
                            $"AES-256-GCM key for session 0x{sessionId:X8} was already registered on this transport; " +
                            "reusing it would repeat GCM nonces. Register a fresh session key.");
                    }
                }
            }
            if (_sessions.TryGetValue(sessionId, out SessionEntry? old))
                old.Auth.Dispose();
            _sessions[sessionId] = new SessionEntry { Auth = auth };
            if (fingerprint is not null)
                _usedGcmKeys.Add((sessionId, fingerprint));
        }
    }

    private static byte[] ComputeGcmKeyFingerprint(ReadOnlySpan<byte> sessionKey)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(sessionKey, hash);
        byte[] fingerprint = hash.Slice(0, GcmKeyFingerprintBytes).ToArray();
        CryptographicOperations.ZeroMemory(hash);
        return fingerprint;
    }

    // Strictly monotonic 32-bit wire sequence. In AES-256-GCM mode the sequence is part of the
    // nonce, so wrapping past uint.MaxValue must refuse to send instead of reusing nonces.
    private static bool TryNextSequence(ref long counter, bool rejectWrap, out uint sequence)
    {
        long next = Interlocked.Increment(ref counter);
        if (next > uint.MaxValue && rejectWrap)
        {
            sequence = 0;
            return false;
        }
        sequence = unchecked((uint)next);
        return true;
    }

    /// <summary>Test hook: sets the raw client outgoing counter value (the next send increments it).</summary>
    internal void SetClientOutgoingSequenceForTest(long counterValue) => Interlocked.Exchange(ref _clientSequence, counterValue);

    /// <summary>Test hook: sets the raw per-session host outgoing counter value (the next send increments it).</summary>
    internal void SetSessionOutgoingSequenceForTest(uint sessionId, long counterValue)
    {
        lock (_sessionsGate)
        {
            if (_sessions.TryGetValue(sessionId, out SessionEntry? entry))
                Interlocked.Exchange(ref entry.OutgoingSequence, counterValue);
        }
    }

    public bool UnregisterSession(uint sessionId)
    {
        if (!_isHost)
            return false;
        lock (_sessionsGate)
        {
            if (!_sessions.Remove(sessionId, out SessionEntry? entry))
                return false;
            entry.Auth.Dispose();
            return true;
        }
    }

    /// <summary>Returns a fresh snapshot of the learned peer endpoint for <paramref name="sessionId"/>.</summary>
    public bool TryGetSessionPeerEndPoint(uint sessionId, out IPEndPoint? peer)
    {
        peer = null;
        if (!_isHost)
            return false;
        lock (_sessionsGate)
        {
            if (!_sessions.TryGetValue(sessionId, out SessionEntry? entry) || entry.Peer is null)
                return false;
            // Snapshot so callers cannot mutate the internal cached endpoint object.
            peer = new IPEndPoint(entry.Peer.Address, entry.Peer.Port);
            return true;
        }
    }

    // ---------------------------------------------------------------------
    // Sending
    // ---------------------------------------------------------------------

    /// <summary>
    /// Client mode: sends a packet to the configured server endpoint. Returns false if disposed or
    /// if the socket reports a transient send error. Throws for payloads larger than 1400 bytes.
    /// </summary>
    public bool Send(StreamChannel channel, ReadOnlySpan<byte> payload, byte flags = 0)
    {
        if (_isHost)
            throw new InvalidOperationException("Host transports must use SendToSession.");
        if (_disposed)
            return false;
        if (_clientRemote is null || _clientAuth is null)
            return false;
        if (payload.Length > _clientAuth.MaxPayloadLength)
            throw new ArgumentOutOfRangeException(nameof(payload));
        lock (_clientSendGate)
        {
            if (_disposed)
                return false;
            if (!TryNextSequence(ref _clientSequence, _clientAuth.IsEncrypted, out uint sequence))
                return false;
            return SendPacketCore(_clientRemote, _clientAuth, _clientSessionId, sequence, channel, payload, flags);
        }
    }

    /// <summary>
    /// Host mode: sends a packet to the peer endpoint learned for <paramref name="sessionId"/>.
    /// Returns false when the session is unknown or no authenticated packet has been received yet.
    /// </summary>
    public bool SendToSession(uint sessionId, StreamChannel channel, ReadOnlySpan<byte> payload, byte flags = 0)
    {
        if (!_isHost)
            throw new InvalidOperationException("SendToSession requires a host transport.");
        if (_disposed)
            return false;
        if (payload.Length > PacketCodec.MaxPayloadLength)
            throw new ArgumentOutOfRangeException(nameof(payload));

        byte[] buffer = ArrayPool<byte>.Shared.Rent(PacketCodec.MaxPacketSize);
        try
        {
            IPEndPoint target;
            int length;
            lock (_sessionsGate)
            {
                if (!_sessions.TryGetValue(sessionId, out SessionEntry? entry) || entry.Peer is null)
                    return false;
                if (payload.Length > entry.Auth.MaxPayloadLength)
                    throw new ArgumentOutOfRangeException(nameof(payload));
                target = entry.Peer;
                if (!TryNextSequence(ref entry.OutgoingSequence, entry.Auth.IsEncrypted, out uint sequence))
                    return false;
                var header = new PacketHeader
                {
                    Channel = channel,
                    Flags = flags,
                    SessionId = sessionId,
                    Sequence = sequence,
                    TimestampUs = GetTimestampUs(),
                };
                // Build/HMAC under the session lock so UnregisterSession/RegisterSession can never
                // dispose the auth context while a packet is being authenticated.
                length = entry.Auth.WritePacket(buffer, in header, payload);
            }
            return SendRaw(buffer, length, target);
        }
        catch (SocketException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private bool SendPacketCore(IPEndPoint target, PacketAuthContext auth, uint sessionId, uint sequence, StreamChannel channel, ReadOnlySpan<byte> payload, byte flags)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(PacketCodec.MaxPacketSize);
        try
        {
            var header = new PacketHeader
            {
                Channel = channel,
                Flags = flags,
                SessionId = sessionId,
                Sequence = sequence,
                TimestampUs = GetTimestampUs(),
            };
            int length = auth.WritePacket(buffer, in header, payload);
            return SendRaw(buffer, length, target);
        }
        catch (SocketException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    [DllImport("ws2_32.dll", EntryPoint = "sendto", SetLastError = true)]
    private static extern unsafe int NativeSendTo(SafeSocketHandle socketHandle, byte* buffer, int length, int flags, byte* address, int addressLength);

    [DllImport("ws2_32.dll", EntryPoint = "recvfrom", SetLastError = true)]
    private static extern unsafe int NativeRecvFrom(SafeSocketHandle socketHandle, byte* buffer, int length, int flags, byte* from, ref int fromLength);

    /// <summary>
    /// Zero-allocation send: Windows native sendto with SafeSocketHandle ref-counting and a prebuilt
    /// sockaddr for cached endpoints, falling back to Socket.SendTo elsewhere.
    /// </summary>
    private unsafe bool SendRaw(byte[] buffer, int length, IPEndPoint target)
    {
        if (target is CachedIpEndPoint cached && RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            SafeSocketHandle handle = _socket.SafeHandle;
            if (handle.IsClosed || handle.IsInvalid)
                return false;
            int sent = NativeSendTo(handle, buffer, length, cached.SockAddr);
            return sent == length;
        }
        return _socket.SendTo(buffer, 0, length, SocketFlags.None, target) == length;
    }

    private static unsafe int NativeSendTo(SafeSocketHandle socketHandle, byte[] buffer, int length, byte[] address)
    {
        fixed (byte* pBuffer = buffer)
        fixed (byte* pAddress = address)
        {
            return NativeSendTo(socketHandle, pBuffer, length, 0, pAddress, address.Length);
        }
    }

    // ---------------------------------------------------------------------
    // Receiving
    // ---------------------------------------------------------------------

    private unsafe void ReceiveLoop()
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(ReceiveScratchBytes);
        bool useNativeRecv = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        EndPoint from = _isDualModeIPv6
            ? new IPEndPoint(IPAddress.IPv6Any, 0)
            : new IPEndPoint(IPAddress.Any, 0);
        Span<byte> sockAddrBuf = stackalloc byte[128];
        try
        {
            while (!_disposed)
            {
                int received;
                bool hasValidSource;
                if (useNativeRecv)
                {
                    int fromLen = sockAddrBuf.Length;
                    try
                    {
                        SafeSocketHandle handle = _socket.SafeHandle;
                        if (handle.IsClosed || handle.IsInvalid)
                            break;
                        fixed (byte* pBuf = buffer)
                        fixed (byte* pAddr = sockAddrBuf)
                        {
                            received = NativeRecvFrom(handle, pBuf, buffer.Length, 0, pAddr, ref fromLen);
                        }
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch (InvalidOperationException)
                    {
                        break;
                    }

                    if (received < 0)
                    {
                        if (_disposed)
                            break;
                        int err = Marshal.GetLastWin32Error();
                        switch ((SocketError)err)
                        {
                            case SocketError.TimedOut:
                            case SocketError.WouldBlock:
                            case SocketError.Interrupted:
                            case SocketError.ConnectionReset:
                                continue;
                            case SocketError.MessageSize:
                                Interlocked.Increment(ref _rejectedPackets);
                                continue;
                            case SocketError.NotSocket:
                            case SocketError.OperationAborted:
                                if (_disposed)
                                    return;
                                Thread.Sleep(1);
                                continue;
                            default:
                                Thread.Sleep(1);
                                continue;
                        }
                    }
                    if (received == 0 || _disposed)
                        continue;
                    hasValidSource = _sourceCache.UpdateFromSockAddr(sockAddrBuf.Slice(0, Math.Min(fromLen, sockAddrBuf.Length)));
                }
                else
                {
                    try
                    {
                        received = _socket.ReceiveFrom(buffer, 0, buffer.Length, SocketFlags.None, ref from);
                    }
                    catch (SocketException ex)
                    {
                        if (_disposed)
                            break;
                        switch (ex.SocketErrorCode)
                        {
                            case SocketError.TimedOut:
                            case SocketError.WouldBlock:
                            case SocketError.Interrupted:
                            case SocketError.ConnectionReset:
                                continue;
                            case SocketError.MessageSize:
                                Interlocked.Increment(ref _rejectedPackets);
                                continue;
                            default:
                                Thread.Sleep(1);
                                continue;
                        }
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch (InvalidOperationException)
                    {
                        break;
                    }

                    if (received <= 0 || _disposed)
                        continue;

                    if (from is IPEndPoint remoteEndPoint)
                    {
                        _sourceCache.Update(remoteEndPoint);
                        hasValidSource = true;
                    }
                    else
                    {
                        hasValidSource = false;
                    }
                }

                try
                {
                    if (hasValidSource)
                    {
                        HandleDatagram(buffer.AsSpan(0, received));
                    }
                    else
                    {
                        Interlocked.Increment(ref _rejectedPackets);
                    }
                }
                catch
                {
                    // A malformed datagram must never terminate the receive loop.
                    Interlocked.Increment(ref _rejectedPackets);
                }
                finally
                {
                    // The handler has finished with the datagram: wipe any decrypted GCM plaintext
                    // (or stale ciphertext) from the receive scratch before the next recvfrom.
                    if (received > 0)
                        buffer.AsSpan(0, received).Clear();
                }
            }
        }
        finally
        {
            Array.Clear(buffer, 0, buffer.Length);
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void HandleDatagram(Span<byte> packet)
    {
        IPAddress displayAddress = _sourceCache.DisplayAddress;
        int remotePort = _sourceCache.Port;

        if (_isHost)
        {
            if (!PacketCodec.TryParseHeader(packet, out PacketHeader parsed))
            {
                Interlocked.Increment(ref _rejectedPackets);
                return;
            }
            if (_disposed)
            {
                Interlocked.Increment(ref _rejectedPackets);
                return;
            }

            IPEndPoint sendTarget = _sourceCache.SendTarget;
            PacketHeader header;
            ReadOnlySpan<byte> payload;
            lock (_sessionsGate)
            {
                if (_disposed || !_sessions.TryGetValue(parsed.SessionId, out SessionEntry? entry))
                {
                    Interlocked.Increment(ref _rejectedPackets);
                    return;
                }
                if (!entry.Auth.TryVerify(packet, out header, out payload))
                {
                    Interlocked.Increment(ref _rejectedPackets);
                    return;
                }
                if (!entry.Replay.TryAccept(header.Sequence, out bool advanced))
                {
                    Interlocked.Increment(ref _rejectedPackets);
                    return;
                }
                // A replayed or duplicate packet never reaches here. An existing peer only migrates
                // to a different source when the accepted packet strictly advances the sequence.
                if (advanced || entry.Peer is null)
                {
                    IPEndPoint? peer = entry.Peer;
                    if (peer is null || !peer.Address.Equals(sendTarget.Address) || peer.Port != sendTarget.Port)
                        entry.Peer = sendTarget;
                }
            }

            if (_disposed)
            {
                Interlocked.Increment(ref _rejectedPackets);
                return;
            }
            Interlocked.Increment(ref _acceptedPackets);
            InvokeHandler(in header, payload, displayAddress, remotePort);
        }
        else
        {
            if (_clientAuth is null)
            {
                Interlocked.Increment(ref _rejectedPackets);
                return;
            }
            if (!_clientAuth.TryVerify(packet, out PacketHeader header, out ReadOnlySpan<byte> payload) || header.SessionId != _clientSessionId)
            {
                Interlocked.Increment(ref _rejectedPackets);
                return;
            }
            if (!_clientReplay.TryAccept(header.Sequence, out _))
            {
                Interlocked.Increment(ref _rejectedPackets);
                return;
            }
            if (_disposed)
            {
                Interlocked.Increment(ref _rejectedPackets);
                return;
            }
            Interlocked.Increment(ref _acceptedPackets);
            InvokeHandler(in header, payload, displayAddress, remotePort);
        }
    }

    private void InvokeHandler(in PacketHeader header, ReadOnlySpan<byte> payload, IPAddress address, int port)
    {
        if (_disposed)
            return;
        StreamPacketHandler? handler = PacketHandler;
        if (handler is null)
            return;
        try
        {
            handler(in header, payload, address, port);
        }
        catch
        {
            Interlocked.Increment(ref _handlerErrors);
        }
    }

    // ---------------------------------------------------------------------
    // Socket setup and disposal
    // ---------------------------------------------------------------------

    private static Socket CreateBoundSocket(int port, out bool ipv6)
    {
        if (Socket.OSSupportsIPv6)
        {
            Socket? dual = null;
            try
            {
                dual = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
                dual.DualMode = true;
                ConfigureSocket(dual);
                dual.Bind(new IPEndPoint(IPAddress.IPv6Any, port));
                ipv6 = true;
                return dual;
            }
            catch (Exception ex) when (ex is SocketException || ex is NotSupportedException || ex is PlatformNotSupportedException)
            {
                dual?.Dispose();
            }
        }

        var v4 = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            ConfigureSocket(v4);
            v4.Bind(new IPEndPoint(IPAddress.Any, port));
        }
        catch
        {
            v4.Dispose();
            throw;
        }
        ipv6 = false;
        return v4;
    }

    private static void ConfigureSocket(Socket socket)
    {
        // Windows: do not let ICMP port-unreachable abort pending/next receives with WSAECONNRESET.
        try
        {
            socket.IOControl((IOControlCode)SioUdpConnReset, new byte[4], null);
        }
        catch (SocketException)
        {
        }
        catch (NotSupportedException)
        {
        }

        socket.ReceiveBufferSize = ReceiveBufferBytes;
        socket.SendBufferSize = SendBufferBytes;
        socket.ReceiveTimeout = ReceiveTimeoutMilliseconds;
    }

    private static IPEndPoint NormalizeForSocket(IPEndPoint remote, bool ipv6Socket)
    {
        IPAddress address = remote.Address;
        if (ipv6Socket)
        {
            if (address.AddressFamily == AddressFamily.InterNetwork)
                address = address.MapToIPv6();
            return new CachedIpEndPoint(address, remote.Port);
        }

        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException("The transport is using IPv4 fallback and cannot reach an IPv6 endpoint.", nameof(remote));
        return new CachedIpEndPoint(address, remote.Port);
    }

    private uint GetTimestampUs()
    {
        long delta = Stopwatch.GetTimestamp() - _originTimestamp;
        if (delta <= 0)
            return 0;
        long frequency = Stopwatch.Frequency;
        long micros = (delta / frequency) * 1_000_000L + ((delta % frequency) * 1_000_000L) / frequency;
        return unchecked((uint)micros);
    }

    /// <summary>
    /// Closes the socket, joins the receive thread and disposes/zeroes all session auth contexts.
    /// Safe to call multiple times and from the receive thread itself.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            return;
        _disposed = true;
        try
        {
            _socket.Dispose();
        }
        catch
        {
            // Ignore socket teardown errors.
        }
        if (Thread.CurrentThread != _receiveThread && _receiveThread.IsAlive)
            _receiveThread.Join(DisposeJoinMilliseconds);
        lock (_sessionsGate)
        {
            foreach (KeyValuePair<uint, SessionEntry> pair in _sessions)
                pair.Value.Auth.Dispose();
            _sessions.Clear();
            for (int i = 0; i < _usedGcmKeys.Count; i++)
                CryptographicOperations.ZeroMemory(_usedGcmKeys[i].Fingerprint);
            _usedGcmKeys.Clear();
        }
        _clientAuth?.Dispose();
    }
}
