using System;
using System.Buffers.Binary;

namespace NexDesk.Stream.Core;

/// <summary>Ch2 video shard flags (bit0 KeyFrame, bit1 FecParity, bit2 Hevc).</summary>
[Flags]
public enum VideoFrameFlags : byte
{
    None = 0,
    KeyFrame = 1 << 0,
    FecParity = 1 << 1,
    Hevc = 1 << 2,
}

/// <summary>
/// Ch2 video shard header, 20 bytes little-endian, located at the start of every Video channel payload:
/// <code>
/// offset size field
/// 0      4    FrameId
/// 4      1    FrameFlags (bit0 KeyFrame, bit1 FecParity, bit2 Hevc)
/// 5      2    DataShardCount (ushort, 1..4096)
/// 7      2    FecShardCount (ushort, 1..2048)
/// 9      2    ShardIndex (0..DataShardCount-1 data, DataShardCount..total-1 parity)
/// 11     1    GroupSize (2..16 data shards per XOR parity shard)
/// 12     4    CodecTimestampUs
/// 16     4    OriginalFrameBytes
/// </code>
/// </summary>
public readonly struct VideoShardHeader : IEquatable<VideoShardHeader>
{
    public const int Size = 20;

    public uint FrameId { get; init; }
    public VideoFrameFlags Flags { get; init; }
    public ushort DataShardCount { get; init; }
    public ushort FecShardCount { get; init; }
    public ushort ShardIndex { get; init; }
    public byte GroupSize { get; init; }
    public uint CodecTimestampUs { get; init; }
    public uint OriginalFrameBytes { get; init; }

    public bool IsKeyFrame => (Flags & VideoFrameFlags.KeyFrame) != 0;
    public bool IsParity => (Flags & VideoFrameFlags.FecParity) != 0;
    public bool IsHevc => (Flags & VideoFrameFlags.Hevc) != 0;

    public bool Equals(VideoShardHeader other)
        => FrameId == other.FrameId
           && Flags == other.Flags
           && DataShardCount == other.DataShardCount
           && FecShardCount == other.FecShardCount
           && ShardIndex == other.ShardIndex
           && GroupSize == other.GroupSize
           && CodecTimestampUs == other.CodecTimestampUs
           && OriginalFrameBytes == other.OriginalFrameBytes;

    public override bool Equals(object? obj) => obj is VideoShardHeader other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(FrameId);
        hash.Add(Flags);
        hash.Add(DataShardCount);
        hash.Add(FecShardCount);
        hash.Add(ShardIndex);
        hash.Add(GroupSize);
        hash.Add(CodecTimestampUs);
        hash.Add(OriginalFrameBytes);
        return hash.ToHashCode();
    }

    public static bool operator ==(VideoShardHeader left, VideoShardHeader right) => left.Equals(right);
    public static bool operator !=(VideoShardHeader left, VideoShardHeader right) => !left.Equals(right);

    public override string ToString()
        => $"frame={FrameId} flags={Flags} data={DataShardCount} fec={FecShardCount} shard={ShardIndex} group={GroupSize} ts={CodecTimestampUs} bytes={OriginalFrameBytes}";
}

/// <summary>Encoder/decoder and structural validator for Ch2 video shard payloads.</summary>
public static class VideoShardCodec
{
    public const int HeaderSize = VideoShardHeader.Size; // 20
    public const int MaxShardDataBytes = PacketCodec.MaxPayloadLength - HeaderSize; // 1380
    public const int MinGroupSize = 2;
    public const int MaxGroupSize = 16;
    public const int MinMtu = 64;

    /// <summary>Single source of truth for protocol-wide frame and shard-count limits.</summary>
    public const int MaxFrameBytes = 4 * 1024 * 1024; // 4 MB (covers 2K/4K IDR frames)
    public const int MaxDataShards = 4096;
    public const int MaxFecShards = 2048;
    public const int MaxTotalShards = 6144;

    /// <summary>Largest MTU for which Mtu data bytes + 2*MaxGroupSize length bytes still fit the shard payload.</summary>
    public const int MaxMtu = MaxShardDataBytes - 2 * MaxGroupSize; // 1348

    private const byte KnownFlagsMask = (byte)(VideoFrameFlags.KeyFrame | VideoFrameFlags.FecParity | VideoFrameFlags.Hevc);

    public static int ExpectedFecCount(int dataShardCount, int groupSize)
        => dataShardCount <= 0 ? 0 : (dataShardCount + groupSize - 1) / groupSize;

    /// <summary>Strict structural validation of a shard header plus its shard data length.</summary>
    public static bool ValidateHeader(in VideoShardHeader header, int shardDataLength)
    {
        if (((byte)header.Flags & ~KnownFlagsMask) != 0)
            return false;
        int dataCount = header.DataShardCount;
        if (dataCount < 1 || dataCount > MaxDataShards)
            return false;
        int groupSize = header.GroupSize;
        if (groupSize < MinGroupSize || groupSize > MaxGroupSize)
            return false;
        int fecCount = header.FecShardCount;
        if (fecCount < 1 || fecCount > MaxFecShards)
            return false;
        if (fecCount != ExpectedFecCount(dataCount, groupSize))
            return false;
        int totalShards = dataCount + fecCount;
        if (totalShards > MaxTotalShards)
            return false;
        if (header.ShardIndex >= totalShards)
            return false;
        if (header.IsParity != (header.ShardIndex >= dataCount))
            return false;
        long frameBytes = header.OriginalFrameBytes;
        if (frameBytes > MaxFrameBytes)
            return false;
        if (frameBytes < dataCount || frameBytes > (long)dataCount * MaxShardDataBytes)
            return false;
        if (shardDataLength < 1 || shardDataLength > MaxShardDataBytes)
            return false;
        return true;
    }

    public static bool TryRead(ReadOnlySpan<byte> payload, out VideoShardHeader header, out ReadOnlySpan<byte> shardData)
    {
        header = default;
        shardData = default;
        if (payload.Length < HeaderSize)
            return false;

        var parsed = new VideoShardHeader
        {
            FrameId = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4)),
            Flags = (VideoFrameFlags)payload[4],
            DataShardCount = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(5, 2)),
            FecShardCount = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(7, 2)),
            ShardIndex = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(9, 2)),
            GroupSize = payload[11],
            CodecTimestampUs = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(12, 4)),
            OriginalFrameBytes = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(16, 4)),
        };
        ReadOnlySpan<byte> data = payload.Slice(HeaderSize);
        if (!ValidateHeader(in parsed, data.Length))
            return false;

        header = parsed;
        shardData = data;
        return true;
    }

    /// <summary>Writes the 20-byte shard header (no validation; used for already validated headers).</summary>
    public static void WriteHeader(Span<byte> destination, in VideoShardHeader header)
    {
        if (destination.Length < HeaderSize)
            throw new ArgumentException($"Destination must be at least {HeaderSize} bytes.", nameof(destination));
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(0, 4), header.FrameId);
        destination[4] = (byte)header.Flags;
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(5, 2), header.DataShardCount);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(7, 2), header.FecShardCount);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(9, 2), header.ShardIndex);
        destination[11] = header.GroupSize;
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(12, 4), header.CodecTimestampUs);
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(16, 4), header.OriginalFrameBytes);
    }

    /// <summary>
    /// Writes header + shard data into a Ch2 payload buffer and returns its total length.
    /// Throws <see cref="ArgumentException"/> when the header/data combination is structurally invalid.
    /// </summary>
    public static int WritePacketPayload(Span<byte> destination, in VideoShardHeader header, ReadOnlySpan<byte> shardData)
    {
        if (!ValidateHeader(in header, shardData.Length))
            throw new ArgumentException("Invalid video shard header or shard data length.", nameof(header));
        int total = HeaderSize + shardData.Length;
        if (destination.Length < total)
            throw new ArgumentException($"Destination buffer ({destination.Length}) is smaller than the shard payload ({total}).", nameof(destination));
        WriteHeader(destination, in header);
        shardData.CopyTo(destination.Slice(HeaderSize));
        return total;
    }
}
