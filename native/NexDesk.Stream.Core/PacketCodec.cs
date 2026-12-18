using System;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace NexDesk.Stream.Core;

/// <summary>
/// Encodes, parses and authenticates the unified NexDesk stream packet
/// (<see cref="PacketHeader"/> + payload). All entry points are allocation-free on the hot path:
/// the MAC scratch is stack-allocated and per-session <see cref="PacketAuthContext"/> instances
/// (or a small per-thread keyed-HMAC cache for the span-key overloads) reuse initialized
/// <see cref="HMACSHA256"/> instances instead of copying keys or resetting HMAC.Key per packet.
/// </summary>
public static class PacketCodec
{
    public const byte Magic0 = 0x4E; // 'N'
    public const byte Magic1 = 0x58; // 'X'
    public const byte CurrentVersion = 1;

    /// <summary>Unified header size (28 bytes).</summary>
    public const int HeaderSize = PacketHeader.Size;

    /// <summary>Maximum channel payload accepted by the protocol (1400 bytes).</summary>
    public const int MaxPayloadLength = 1400;

    /// <summary>Full AES-256-GCM authentication tag length in bytes appended after the ciphertext.</summary>
    public const int GcmTagLength = 16;

    /// <summary>
    /// Maximum plaintext payload of an AES-256-GCM encrypted packet (1400 - 16 = 1384 bytes): the
    /// 16-byte trailing GCM tag shares the 1400-byte wire payload budget, so the full datagram still
    /// fits <see cref="MaxPacketSize"/> (28 + 1384 + 16 = 1428 bytes).
    /// </summary>
    public const int MaxEncryptedPayloadLength = MaxPayloadLength - GcmTagLength;

    /// <summary>Maximum full datagram size (28 + 1400 = 1428 bytes).</summary>
    public const int MaxPacketSize = HeaderSize + MaxPayloadLength;

    private const int HMACFullSize = 32;
    private const int ThreadCacheSlots = 8;

    private sealed class CachedMac
    {
        public byte[] Key = Array.Empty<byte>();
        public HMACSHA256? Mac;
    }

    [ThreadStatic] private static CachedMac?[]? t_macs;
    [ThreadStatic] private static int t_nextEvict;

    /// <summary>
    /// Writes a full packet (header + payload + auth tag) into <paramref name="destination"/> and returns
    /// the total number of bytes written. <see cref="PacketHeader.Version"/> and
    /// <see cref="PacketHeader.PayloadLength"/> are filled in from the current protocol version and
    /// <paramref name="payload"/>; the caller supplied <see cref="PacketHeader.AuthTag"/> is overwritten.
    /// Throws <see cref="ArgumentException"/> / <see cref="ArgumentOutOfRangeException"/> only for
    /// programmer errors (buffer too small, payload &gt; 1400, invalid channel, empty key).
    /// </summary>
    public static int WritePacket(Span<byte> destination, in PacketHeader header, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> sessionKey)
    {
        if (payload.Length > MaxPayloadLength)
            throw new ArgumentOutOfRangeException(nameof(payload), $"Payload length {payload.Length} exceeds {MaxPayloadLength}.");
        if ((byte)header.Channel > (byte)StreamChannel.Audio)
            throw new ArgumentOutOfRangeException(nameof(header), $"Invalid channel {(byte)header.Channel}.");
        if (sessionKey.IsEmpty)
            throw new ArgumentException("Session key must not be empty.", nameof(sessionKey));

        int total = HeaderSize + payload.Length;
        if (destination.Length < total)
            throw new ArgumentException($"Destination buffer ({destination.Length}) is smaller than the packet ({total}).", nameof(destination));

        return WritePacketCore(destination, in header, payload, GetThreadMac(sessionKey));
    }

    /// <summary>Writes a packet authenticated with a reusable per-session context.</summary>
    public static int WritePacket(Span<byte> destination, in PacketHeader header, ReadOnlySpan<byte> payload, PacketAuthContext auth)
    {
        if (auth is null)
            throw new ArgumentNullException(nameof(auth));
        return auth.WritePacket(destination, in header, payload);
    }

    /// <summary>
    /// Parses and structurally validates only the header (magic, version, channel, payload bounds and
    /// exact datagram length). Never throws and returns false for any malformed or truncated input.
    /// </summary>
    public static bool TryParseHeader(ReadOnlySpan<byte> packet, out PacketHeader header)
    {
        header = default;
        if (packet.Length < HeaderSize)
            return false;
        if (packet[0] != Magic0 || packet[1] != Magic1)
            return false;
        if (packet[2] != CurrentVersion)
            return false;

        byte channel = packet[3];
        if (channel > (byte)StreamChannel.Audio)
            return false;

        int payloadLength = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(6, 2));
        if (payloadLength > MaxPayloadLength)
            return false;
        if (packet.Length != HeaderSize + payloadLength)
            return false;

        header = new PacketHeader
        {
            Version = packet[2],
            Channel = (StreamChannel)channel,
            Flags = packet[4],
            Reserved = packet[5],
            PayloadLength = (ushort)payloadLength,
            SessionId = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(8, 4)),
            Sequence = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(12, 4)),
            TimestampUs = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(16, 4)),
            AuthTag = BinaryPrimitives.ReadUInt64LittleEndian(packet.Slice(20, 8)),
        };
        return true;
    }

    /// <summary>
    /// Parses the header and verifies the 8-byte HMAC-SHA256 tag with a constant-time comparison.
    /// Any truncated, malformed, tampered or wrong-key packet simply returns false.
    /// </summary>
    public static bool TryVerify(ReadOnlySpan<byte> packet, ReadOnlySpan<byte> sessionKey, out PacketHeader header)
    {
        if (!TryVerify(packet, sessionKey, out header, out _))
            return false;
        return true;
    }

    /// <summary>
    /// Parses, verifies and returns both the header and a slice of the authenticated payload.
    /// The returned payload span aliases <paramref name="packet"/> and is only valid while it is.
    /// </summary>
    public static bool TryVerify(ReadOnlySpan<byte> packet, ReadOnlySpan<byte> sessionKey, out PacketHeader header, out ReadOnlySpan<byte> payload)
    {
        payload = default;
        if (!TryParseHeader(packet, out PacketHeader parsed))
        {
            header = default;
            return false;
        }
        if (sessionKey.IsEmpty)
        {
            header = default;
            return false;
        }

        return TryVerifyParsedCore(packet, in parsed, GetThreadMac(sessionKey), out header, out payload);
    }

    /// <summary>Parses and verifies a packet using a reusable per-session authentication context.</summary>
    public static bool TryVerify(ReadOnlySpan<byte> packet, PacketAuthContext auth, out PacketHeader header, out ReadOnlySpan<byte> payload)
    {
        if (auth is null)
        {
            header = default;
            payload = default;
            return false;
        }
        return auth.TryVerify(packet, out header, out payload);
    }

    /// <summary>Parses and verifies a packet using a reusable per-session authentication context.</summary>
    public static bool TryVerify(ReadOnlySpan<byte> packet, PacketAuthContext auth, out PacketHeader header)
        => TryVerify(packet, auth, out header, out _);

    /// <summary>
    /// Computes the truncated HMAC-SHA256 tag over <paramref name="headerPrefix20"/> || <paramref name="payload"/>
    /// and writes the first 8 bytes into <paramref name="destination8"/>.
    /// </summary>
    public static void ComputeAuthTag(ReadOnlySpan<byte> headerPrefix20, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> sessionKey, Span<byte> destination8)
    {
        if (headerPrefix20.Length != PacketHeader.MacPrefixSize)
            throw new ArgumentException($"Header prefix must be {PacketHeader.MacPrefixSize} bytes.", nameof(headerPrefix20));
        if (payload.Length > MaxPayloadLength)
            throw new ArgumentOutOfRangeException(nameof(payload));
        if (destination8.Length < PacketHeader.AuthTagSize)
            throw new ArgumentException($"Destination must be at least {PacketHeader.AuthTagSize} bytes.", nameof(destination8));
        if (sessionKey.IsEmpty)
            throw new ArgumentException("Session key must not be empty.", nameof(sessionKey));

        ComputeTag(GetThreadMac(sessionKey), headerPrefix20, payload, destination8);
    }

    internal static int WritePacketCore(Span<byte> destination, in PacketHeader header, ReadOnlySpan<byte> payload, HMACSHA256 hmac)
    {
        if ((header.Flags & PacketFlags.Encrypted) != 0)
            throw new ArgumentException("The Encrypted flag is reserved for AES-256-GCM sessions.", nameof(header));
        int total = HeaderSize + payload.Length;
        if (destination.Length < total)
            throw new ArgumentException($"Destination buffer ({destination.Length}) is smaller than the packet ({total}).", nameof(destination));

        Span<byte> packet = destination.Slice(0, total);
        WriteHeaderPrefix(packet, in header, (ushort)payload.Length);
        payload.CopyTo(packet.Slice(HeaderSize));

        Span<byte> tag = stackalloc byte[PacketHeader.AuthTagSize];
        ComputeTag(hmac, packet.Slice(0, PacketHeader.MacPrefixSize), payload, tag);
        tag.CopyTo(packet.Slice(PacketHeader.MacPrefixSize, PacketHeader.AuthTagSize));
        return total;
    }

    internal static bool TryVerifyParsedCore(
        ReadOnlySpan<byte> packet,
        in PacketHeader parsed,
        HMACSHA256 hmac,
        out PacketHeader header,
        out ReadOnlySpan<byte> payload)
    {
        header = default;
        payload = default;
        // Bare HMAC packets must never carry the Encrypted flag (blocks forged HMAC+Encrypted hybrids
        // that would otherwise look like a GCM packet to a downgrade check).
        if ((parsed.Flags & PacketFlags.Encrypted) != 0)
            return false;

        Span<byte> computed = stackalloc byte[PacketHeader.AuthTagSize];
        ComputeTag(
            hmac,
            packet.Slice(0, PacketHeader.MacPrefixSize),
            packet.Slice(HeaderSize, parsed.PayloadLength),
            computed);

        Span<byte> received = stackalloc byte[PacketHeader.AuthTagSize];
        BinaryPrimitives.WriteUInt64LittleEndian(received, parsed.AuthTag);
        if (!CryptographicOperations.FixedTimeEquals(computed, received))
        {
            return false;
        }

        header = parsed;
        payload = packet.Slice(HeaderSize, parsed.PayloadLength);
        return true;
    }

    internal static void ComputeTag(HMACSHA256 hmac, ReadOnlySpan<byte> headerPrefix20, ReadOnlySpan<byte> payload, Span<byte> destination8)
    {
        int macLength = PacketHeader.MacPrefixSize + payload.Length;
        Span<byte> scratch = stackalloc byte[PacketHeader.MacPrefixSize + MaxPayloadLength];
        headerPrefix20.CopyTo(scratch);
        payload.CopyTo(scratch.Slice(PacketHeader.MacPrefixSize));

        Span<byte> full = stackalloc byte[HMACFullSize];
        if (!hmac.TryComputeHash(scratch.Slice(0, macLength), full, out int written) || written < PacketHeader.AuthTagSize)
            throw new CryptographicException("HMAC-SHA256 computation failed.");
        full.Slice(0, PacketHeader.AuthTagSize).CopyTo(destination8);
    }

    private static HMACSHA256 GetThreadMac(ReadOnlySpan<byte> sessionKey)
    {
        CachedMac?[] macs = t_macs ??= new CachedMac?[ThreadCacheSlots];
        for (int i = 0; i < macs.Length; i++)
        {
            CachedMac? cached = macs[i];
            if (cached is not null && cached.Key.Length == sessionKey.Length && CryptographicOperations.FixedTimeEquals(cached.Key, sessionKey))
                return cached.Mac!;
        }

        int slot = -1;
        for (int i = 0; i < macs.Length; i++)
        {
            if (macs[i] is null)
            {
                slot = i;
                break;
            }
        }
        if (slot < 0)
        {
            slot = t_nextEvict % macs.Length;
            t_nextEvict = (slot + 1) % macs.Length;
            CachedMac? evicted = macs[slot];
            if (evicted is not null)
            {
                evicted.Mac?.Dispose();
                CryptographicOperations.ZeroMemory(evicted.Key);
            }
        }

        byte[] keyCopy = sessionKey.ToArray();
        var mac = new HMACSHA256(keyCopy);
        macs[slot] = new CachedMac { Key = keyCopy, Mac = mac };
        return mac;
    }

    private static void WriteHeaderPrefix(Span<byte> packet, in PacketHeader header, ushort payloadLength)
    {
        packet[0] = Magic0;
        packet[1] = Magic1;
        packet[2] = CurrentVersion;
        packet[3] = (byte)header.Channel;
        packet[4] = header.Flags;
        packet[5] = header.Reserved;
        BinaryPrimitives.WriteUInt16LittleEndian(packet.Slice(6, 2), payloadLength);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.Slice(8, 4), header.SessionId);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.Slice(12, 4), header.Sequence);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.Slice(16, 4), header.TimestampUs);
        // AuthTag (offset 20..28) is written by WritePacket after computing the MAC.
    }
}
