using System;

namespace NexDesk.Stream.Core;

/// <summary>
/// Logical channels multiplexed inside the single UDP stream. The channel id travels
/// in byte 3 of <see cref="PacketHeader"/> and is covered by the HMAC tag.
/// </summary>
public enum StreamChannel : byte
{
    /// <summary>Ch0: session handshake, keep-alive, keyframe requests, cursor shape/position, bitrate feedback.</summary>
    Control = 0,

    /// <summary>Ch1: high-priority keyboard/mouse events with held-state snapshot for sticky-key recovery.</summary>
    Input = 1,

    /// <summary>Ch2: video shards (MTU sized) and in-group XOR FEC parity shards.</summary>
    Video = 2,

    /// <summary>Ch3: low-latency audio frames.</summary>
    Audio = 3,
}

/// <summary>
/// Unified 28-byte little-endian packet header shared by all four channels.
/// <code>
/// offset size field
/// 0      2    Magic[2]       0x4E 0x58 ("NX")
/// 2      1    Version        1
/// 3      1    Channel        0=Control 1=Input 2=Video 3=Audio
/// 4      1    Flags          bit7 = Encrypted (0x80, AES-256-GCM session; see PacketFlags.Encrypted)
/// 5      1    Reserved
/// 6      2    PayloadLength  ushort, &lt;= 1400 (encrypted: ciphertext length = plaintext + 16)
/// 8      4    SessionId      uint
/// 12     4    Sequence       uint
/// 16     4    TimestampUs    uint
/// 20     8    AuthTag        HMAC-SHA256(sessionKey, header[0..20] || payload)[0..8]
/// </code>
/// </summary>
public readonly struct PacketHeader : IEquatable<PacketHeader>
{
    /// <summary>Total header size in bytes (20-byte authenticated prefix + 8-byte truncated HMAC).</summary>
    public const int Size = 28;

    /// <summary>Number of header bytes covered by the HMAC and followed by the payload in the MAC input.</summary>
    public const int MacPrefixSize = 20;

    /// <summary>Length in bytes of the truncated HMAC-SHA256 tag.</summary>
    public const int AuthTagSize = 8;

    public byte Version { get; init; }

    public StreamChannel Channel { get; init; }

    public byte Flags { get; init; }

    public byte Reserved { get; init; }

    /// <summary>Length of the channel payload that immediately follows the header. Never exceeds 1400.</summary>
    public ushort PayloadLength { get; init; }

    public uint SessionId { get; init; }

    public uint Sequence { get; init; }

    public uint TimestampUs { get; init; }

    /// <summary>Truncated HMAC-SHA256 tag stored little-endian at offset 20.</summary>
    public ulong AuthTag { get; init; }

    public bool Equals(PacketHeader other)
        => Version == other.Version
           && Channel == other.Channel
           && Flags == other.Flags
           && Reserved == other.Reserved
           && PayloadLength == other.PayloadLength
           && SessionId == other.SessionId
           && Sequence == other.Sequence
           && TimestampUs == other.TimestampUs
           && AuthTag == other.AuthTag;

    public override bool Equals(object? obj) => obj is PacketHeader other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Version);
        hash.Add(Channel);
        hash.Add(Flags);
        hash.Add(Reserved);
        hash.Add(PayloadLength);
        hash.Add(SessionId);
        hash.Add(Sequence);
        hash.Add(TimestampUs);
        hash.Add(AuthTag);
        return hash.ToHashCode();
    }

    public static bool operator ==(PacketHeader left, PacketHeader right) => left.Equals(right);

    public static bool operator !=(PacketHeader left, PacketHeader right) => !left.Equals(right);

    public override string ToString()
        => $"v{Version} ch={(byte)Channel} flags=0x{Flags:X2} len={PayloadLength} sid=0x{SessionId:X8} seq={Sequence} ts={TimestampUs} tag=0x{AuthTag:X16}";
}
