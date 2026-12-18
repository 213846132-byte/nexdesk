using System;
using System.Security.Cryptography;

namespace NexDesk.Stream.Core;

/// <summary>
/// Reusable per-session packet authenticator backed by pre-keyed <see cref="HMACSHA256"/> instances.
/// Keeps separate send and verify HMAC objects so concurrent sends and receives do not reset
/// <see cref="HMACSHA256.Key"/> or allocate key copies per packet. The key copy and HMAC instances
/// are released and zeroed on <see cref="Dispose"/>.
/// </summary>
public sealed class PacketAuthContext : IDisposable
{
    private readonly object _gate = new object();
    private readonly byte[] _key;
    private readonly HMACSHA256 _sendHmac;
    private readonly HMACSHA256 _verifyHmac;
    private bool _disposed;

    public PacketAuthContext(ReadOnlySpan<byte> sessionKey)
    {
        if (sessionKey.IsEmpty)
            throw new ArgumentException("Session key must not be empty.", nameof(sessionKey));
        _key = sessionKey.ToArray();
        _sendHmac = new HMACSHA256(_key);
        _verifyHmac = new HMACSHA256(_key);
    }

    /// <summary>
    /// Writes a complete authenticated packet into <paramref name="destination"/> and returns its
    /// length. Throws for programmer errors (invalid channel, oversize payload, small destination).
    /// </summary>
    public int WritePacket(Span<byte> destination, in PacketHeader header, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > PacketCodec.MaxPayloadLength)
            throw new ArgumentOutOfRangeException(nameof(payload), $"Payload length {payload.Length} exceeds {PacketCodec.MaxPayloadLength}.");
        if ((byte)header.Channel > (byte)StreamChannel.Audio)
            throw new ArgumentOutOfRangeException(nameof(header), $"Invalid channel {(byte)header.Channel}.");

        lock (_gate)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(PacketAuthContext));
            return PacketCodec.WritePacketCore(destination, in header, payload, _sendHmac);
        }
    }

    /// <summary>
    /// Parses and verifies a packet with constant-time tag comparison. Returns false for malformed,
    /// tampered, wrong-key or post-dispose input without throwing.
    /// </summary>
    public bool TryVerify(ReadOnlySpan<byte> packet, out PacketHeader header, out ReadOnlySpan<byte> payload)
    {
        payload = default;
        if (!PacketCodec.TryParseHeader(packet, out PacketHeader parsed))
        {
            header = default;
            return false;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                header = default;
                payload = default;
                return false;
            }
            return PacketCodec.TryVerifyParsedCore(packet, in parsed, _verifyHmac, out header, out payload);
        }
    }

    /// <summary>Parses and verifies a packet, discarding the payload view.</summary>
    public bool TryVerify(ReadOnlySpan<byte> packet, out PacketHeader header)
        => TryVerify(packet, out header, out _);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _sendHmac.Dispose();
            _verifyHmac.Dispose();
            CryptographicOperations.ZeroMemory(_key);
        }
    }
}
