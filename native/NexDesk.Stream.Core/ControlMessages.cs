using System;
using System.Buffers.Binary;

namespace NexDesk.Stream.Core;

/// <summary>Ch0 control message type identifiers (first byte of every control payload).</summary>
public enum ControlMessageType : byte
{
    Hello = 1,
    HelloAck = 2,
    Ping = 3,
    Pong = 4,
    KeyframeRequest = 5,
    VideoNack = 6,
    BitrateFeedback = 7,
    CursorShape = 8,
    CursorPos = 9,
    Fragment = 10,
}

/// <summary>Reason carried by <see cref="KeyframeRequestMessage"/>.</summary>
public enum KeyframeRequestReason : byte
{
    ClientRequest = 0,
    PacketLoss = 1,
    DecoderReset = 2,
    ResolutionChange = 3,
    InitialFrame = 4,
    QualityChange = 5,
}

/// <summary>Wire format of the cursor bitmap carried by <see cref="CursorShapeMessage"/>.</summary>
public enum CursorFormat : byte
{
    Mono = 0,
    Color = 1,
    MaskedColor = 2,
}

/// <summary>Base type for all compact binary Ch0 control messages.</summary>
public abstract class ControlMessage
{
    public abstract ControlMessageType Type { get; }

    /// <summary>Encoded size in bytes including the 1-byte type prefix.</summary>
    public abstract int EncodedSize { get; }

    /// <summary>Serializes the message into a freshly allocated exact-size buffer.</summary>
    public byte[] Serialize() => ControlCodec.Serialize(this);
}

/// <summary>Client/server capability handshake request. Encoded size: 16 bytes.</summary>
public sealed class HelloMessage : ControlMessage
{
    public override ControlMessageType Type => ControlMessageType.Hello;
    public ushort ProtocolVersion { get; init; } = 1;
    public uint Capabilities { get; init; }
    public ushort Width { get; init; }
    public ushort Height { get; init; }
    public byte Fps { get; init; }
    public uint TargetBitrateKbps { get; init; }
    public override int EncodedSize => 16;
}

/// <summary>Server handshake response. <see cref="Status"/> 0 = accepted. Encoded size: 17 bytes.</summary>
public sealed class HelloAckMessage : ControlMessage
{
    public override ControlMessageType Type => ControlMessageType.HelloAck;
    public ushort ProtocolVersion { get; init; } = 1;
    public uint Capabilities { get; init; }
    public byte Status { get; init; }
    public ushort Width { get; init; }
    public ushort Height { get; init; }
    public byte Fps { get; init; }
    public uint TargetBitrateKbps { get; init; }
    public override int EncodedSize => 17;
}

/// <summary>Round-trip probe carrying the 64-bit client clock in microseconds. Encoded size: 9 bytes.</summary>
public sealed class PingMessage : ControlMessage
{
    public override ControlMessageType Type => ControlMessageType.Ping;
    public ulong ClientTimestampUs { get; init; }
    public override int EncodedSize => 9;
}

/// <summary>Echo reply carrying both client and server 64-bit microsecond timestamps. Encoded size: 17 bytes.</summary>
public sealed class PongMessage : ControlMessage
{
    public override ControlMessageType Type => ControlMessageType.Pong;
    public ulong ClientTimestampUs { get; init; }
    public ulong ServerTimestampUs { get; init; }
    public override int EncodedSize => 17;
}

/// <summary>Requests an IDR/keyframe from the encoder. Encoded size: 2 bytes.</summary>
public sealed class KeyframeRequestMessage : ControlMessage
{
    public override ControlMessageType Type => ControlMessageType.KeyframeRequest;
    public KeyframeRequestReason Reason { get; init; }
    public override int EncodedSize => 2;
}

/// <summary>
/// Reports missing video data shards for one frame. Wire layout (little-endian):
/// <code>
/// 0  byte   Type (VideoNack)
/// 1  uint   FrameId
/// 5  ushort BitmapLength (1..768)
/// 7  bytes  MissingBitmap
/// </code>
/// The bitmap is 1..768 bytes (covers 6144 shards, 7+768 = 775 &lt;= 1400 payload budget),
/// bit N of byte B (LSB-first) marks shard index B*8+N as missing. Encoded size: 7 + bitmap length.
/// </summary>
public sealed class VideoNackMessage : ControlMessage
{
    public const int MaxBitmapBytes = 768; // 6144 shards, covers the full VideoShardCodec.MaxTotalShards space.

    public override ControlMessageType Type => ControlMessageType.VideoNack;
    public uint FrameId { get; init; }
    public byte[] MissingBitmap { get; init; } = Array.Empty<byte>();
    public override int EncodedSize => 7 + (MissingBitmap?.Length ?? 0);

    public bool IsShardMissing(int shardIndex)
    {
        if (shardIndex < 0 || MissingBitmap is null)
            return false;
        if (shardIndex >= MaxBitmapBytes * 8)
            return false;
        if (MissingBitmap.Length > MaxBitmapBytes)
            return false;
        int byteIndex = shardIndex >> 3;
        if (byteIndex >= MissingBitmap.Length)
            return false;
        return (MissingBitmap[byteIndex] & (1 << (shardIndex & 7))) != 0;
    }
}

/// <summary>Receiver feedback used by adaptive bitrate control. Encoded size: 11 bytes.</summary>
public sealed class BitrateFeedbackMessage : ControlMessage
{
    public const int MaxLossPerMyriad = 10000;

    public override ControlMessageType Type => ControlMessageType.BitrateFeedback;
    public uint TargetBitrateKbps { get; init; }
    public ushort LossPerMyriad { get; init; }
    public uint RttUs { get; init; }
    public override int EncodedSize => 11;
}

/// <summary>
/// Hardware/color cursor shape update. Pixel data is capped at 64 KB; payloads above the unified
/// 1400-byte packet payload limit must be fragmented with <see cref="ControlFragmentation"/>.
/// Encoded size: 19 + pixel data length.
/// </summary>
public sealed class CursorShapeMessage : ControlMessage
{
    public const int MaxPixelBytes = 64 * 1024;

    public override ControlMessageType Type => ControlMessageType.CursorShape;
    public uint CursorHash { get; init; }
    public ushort Width { get; init; }
    public ushort Height { get; init; }
    public short HotspotX { get; init; }
    public short HotspotY { get; init; }
    public CursorFormat Format { get; init; }
    public bool Visible { get; init; }
    public byte[] PixelData { get; init; } = Array.Empty<byte>();
    public override int EncodedSize => 19 + (PixelData?.Length ?? 0);
}

/// <summary>Cursor position and visibility update. Encoded size: 10 bytes.</summary>
public sealed class CursorPosMessage : ControlMessage
{
    public override ControlMessageType Type => ControlMessageType.CursorPos;
    public int X { get; init; }
    public int Y { get; init; }
    public bool Visible { get; init; }
    public override int EncodedSize => 10;
}

/// <summary>
/// Compact binary encoder/decoder for all Ch0 messages. Never uses JSON. Deserialization is strict:
/// wrong lengths, unknown types, out-of-range fields and trailing bytes all return false without throwing.
/// </summary>
public static class ControlCodec
{
    public static byte[] Serialize(ControlMessage message)
    {
        if (message is null)
            throw new ArgumentNullException(nameof(message));
        int size = message.EncodedSize;
        var buffer = new byte[size];
        if (!TrySerialize(message, buffer, out int written) || written != size)
            throw new ArgumentException($"Control message {message.GetType().Name} is invalid and could not be serialized.", nameof(message));
        return buffer;
    }

    public static bool TrySerialize(ControlMessage message, Span<byte> destination, out int bytesWritten)
    {
        bytesWritten = 0;
        if (message is null || destination.Length < message.EncodedSize)
            return false;

        switch (message)
        {
            case HelloMessage m:
            {
                destination[0] = (byte)ControlMessageType.Hello;
                BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(1, 2), m.ProtocolVersion);
                BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(3, 4), m.Capabilities);
                BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(7, 2), m.Width);
                BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(9, 2), m.Height);
                destination[11] = m.Fps;
                BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(12, 4), m.TargetBitrateKbps);
                bytesWritten = 16;
                return true;
            }
            case HelloAckMessage m:
            {
                destination[0] = (byte)ControlMessageType.HelloAck;
                BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(1, 2), m.ProtocolVersion);
                BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(3, 4), m.Capabilities);
                destination[7] = m.Status;
                BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(8, 2), m.Width);
                BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(10, 2), m.Height);
                destination[12] = m.Fps;
                BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(13, 4), m.TargetBitrateKbps);
                bytesWritten = 17;
                return true;
            }
            case PingMessage m:
            {
                destination[0] = (byte)ControlMessageType.Ping;
                BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(1, 8), m.ClientTimestampUs);
                bytesWritten = 9;
                return true;
            }
            case PongMessage m:
            {
                destination[0] = (byte)ControlMessageType.Pong;
                BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(1, 8), m.ClientTimestampUs);
                BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(9, 8), m.ServerTimestampUs);
                bytesWritten = 17;
                return true;
            }
            case KeyframeRequestMessage m:
            {
                destination[0] = (byte)ControlMessageType.KeyframeRequest;
                destination[1] = (byte)m.Reason;
                bytesWritten = 2;
                return true;
            }
            case VideoNackMessage m:
            {
                byte[]? bitmap = m.MissingBitmap;
                if (bitmap is null || bitmap.Length < 1 || bitmap.Length > VideoNackMessage.MaxBitmapBytes)
                    return false;
                destination[0] = (byte)ControlMessageType.VideoNack;
                BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(1, 4), m.FrameId);
                BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(5, 2), (ushort)bitmap.Length);
                bitmap.CopyTo(destination.Slice(7));
                bytesWritten = 7 + bitmap.Length;
                return true;
            }
            case BitrateFeedbackMessage m:
            {
                if (m.LossPerMyriad > BitrateFeedbackMessage.MaxLossPerMyriad)
                    return false;
                destination[0] = (byte)ControlMessageType.BitrateFeedback;
                BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(1, 4), m.TargetBitrateKbps);
                BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(5, 2), m.LossPerMyriad);
                BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(7, 4), m.RttUs);
                bytesWritten = 11;
                return true;
            }
            case CursorShapeMessage m:
            {
                byte[]? pixels = m.PixelData;
                if (pixels is null || pixels.Length > CursorShapeMessage.MaxPixelBytes)
                    return false;
                if ((byte)m.Format > (byte)CursorFormat.MaskedColor)
                    return false;
                destination[0] = (byte)ControlMessageType.CursorShape;
                BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(1, 4), m.CursorHash);
                BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(5, 2), m.Width);
                BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(7, 2), m.Height);
                BinaryPrimitives.WriteInt16LittleEndian(destination.Slice(9, 2), m.HotspotX);
                BinaryPrimitives.WriteInt16LittleEndian(destination.Slice(11, 2), m.HotspotY);
                destination[13] = (byte)m.Format;
                destination[14] = m.Visible ? (byte)1 : (byte)0;
                BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(15, 4), (uint)pixels.Length);
                pixels.CopyTo(destination.Slice(19));
                bytesWritten = 19 + pixels.Length;
                return true;
            }
            case CursorPosMessage m:
            {
                destination[0] = (byte)ControlMessageType.CursorPos;
                BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(1, 4), m.X);
                BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(5, 4), m.Y);
                destination[9] = m.Visible ? (byte)1 : (byte)0;
                bytesWritten = 10;
                return true;
            }
            case FragmentMessage m:
            {
                byte[]? chunk = m.Chunk;
                if (chunk is null || chunk.Length < 1 || chunk.Length > ControlFragmentation.MaxFragmentChunkBytes)
                    return false;
                if (m.FragmentCount < 1 || m.FragmentIndex >= m.FragmentCount)
                    return false;
                if (m.TotalLength < 1 || m.TotalLength > ControlFragmentation.MaxFragmentTotalBytes)
                    return false;
                // Enforce the exact same sender-side layout contract as TryDeserialize: count must equal
                // ceil(total/chunkLimit) and every non-final chunk must be full-sized.
                long expectedCount = ((long)m.TotalLength + ControlFragmentation.MaxFragmentChunkBytes - 1) / ControlFragmentation.MaxFragmentChunkBytes;
                if (expectedCount != m.FragmentCount)
                    return false;
                int expectedChunkLength = m.FragmentIndex == m.FragmentCount - 1
                    ? (int)(m.TotalLength - (long)(m.FragmentCount - 1) * ControlFragmentation.MaxFragmentChunkBytes)
                    : ControlFragmentation.MaxFragmentChunkBytes;
                if (chunk.Length != expectedChunkLength)
                    return false;
                destination[0] = (byte)ControlMessageType.Fragment;
                BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(1, 4), m.MessageId);
                BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(5, 4), m.TotalLength);
                destination[9] = m.FragmentIndex;
                destination[10] = m.FragmentCount;
                chunk.CopyTo(destination.Slice(11));
                bytesWritten = 11 + chunk.Length;
                return true;
            }
            default:
                return false;
        }
    }

    public static bool TryDeserialize(ReadOnlySpan<byte> payload, out ControlMessage? message)
    {
        message = null;
        if (payload.Length < 1)
            return false;

        var type = (ControlMessageType)payload[0];
        switch (type)
        {
            case ControlMessageType.Hello:
            {
                if (payload.Length != 16)
                    return false;
                message = new HelloMessage
                {
                    ProtocolVersion = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(1, 2)),
                    Capabilities = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(3, 4)),
                    Width = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(7, 2)),
                    Height = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(9, 2)),
                    Fps = payload[11],
                    TargetBitrateKbps = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(12, 4)),
                };
                return true;
            }
            case ControlMessageType.HelloAck:
            {
                if (payload.Length != 17)
                    return false;
                message = new HelloAckMessage
                {
                    ProtocolVersion = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(1, 2)),
                    Capabilities = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(3, 4)),
                    Status = payload[7],
                    Width = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(8, 2)),
                    Height = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(10, 2)),
                    Fps = payload[12],
                    TargetBitrateKbps = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(13, 4)),
                };
                return true;
            }
            case ControlMessageType.Ping:
            {
                if (payload.Length != 9)
                    return false;
                message = new PingMessage
                {
                    ClientTimestampUs = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(1, 8)),
                };
                return true;
            }
            case ControlMessageType.Pong:
            {
                if (payload.Length != 17)
                    return false;
                message = new PongMessage
                {
                    ClientTimestampUs = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(1, 8)),
                    ServerTimestampUs = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(9, 8)),
                };
                return true;
            }
            case ControlMessageType.KeyframeRequest:
            {
                if (payload.Length != 2)
                    return false;
                message = new KeyframeRequestMessage
                {
                    Reason = (KeyframeRequestReason)payload[1],
                };
                return true;
            }
            case ControlMessageType.VideoNack:
            {
                if (payload.Length < 8)
                    return false;
                int bitmapLength = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(5, 2));
                if (bitmapLength < 1 || bitmapLength > VideoNackMessage.MaxBitmapBytes)
                    return false;
                if (payload.Length != 7 + bitmapLength)
                    return false;
                message = new VideoNackMessage
                {
                    FrameId = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(1, 4)),
                    MissingBitmap = payload.Slice(7, bitmapLength).ToArray(),
                };
                return true;
            }
            case ControlMessageType.BitrateFeedback:
            {
                if (payload.Length != 11)
                    return false;
                ushort loss = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(5, 2));
                if (loss > BitrateFeedbackMessage.MaxLossPerMyriad)
                    return false;
                message = new BitrateFeedbackMessage
                {
                    TargetBitrateKbps = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(1, 4)),
                    LossPerMyriad = loss,
                    RttUs = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(7, 4)),
                };
                return true;
            }
            case ControlMessageType.CursorShape:
            {
                if (payload.Length < 19)
                    return false;
                uint pixelLength = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(15, 4));
                if (pixelLength > CursorShapeMessage.MaxPixelBytes)
                    return false;
                if (payload.Length != 19 + (int)pixelLength)
                    return false;
                byte format = payload[13];
                if (format > (byte)CursorFormat.MaskedColor)
                    return false;
                byte visible = payload[14];
                if (visible > 1)
                    return false;
                message = new CursorShapeMessage
                {
                    CursorHash = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(1, 4)),
                    Width = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(5, 2)),
                    Height = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(7, 2)),
                    HotspotX = BinaryPrimitives.ReadInt16LittleEndian(payload.Slice(9, 2)),
                    HotspotY = BinaryPrimitives.ReadInt16LittleEndian(payload.Slice(11, 2)),
                    Format = (CursorFormat)format,
                    Visible = visible == 1,
                    PixelData = payload.Slice(19, (int)pixelLength).ToArray(),
                };
                return true;
            }
            case ControlMessageType.CursorPos:
            {
                if (payload.Length != 10)
                    return false;
                byte visible = payload[9];
                if (visible > 1)
                    return false;
                message = new CursorPosMessage
                {
                    X = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(1, 4)),
                    Y = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(5, 4)),
                    Visible = visible == 1,
                };
                return true;
            }
            case ControlMessageType.Fragment:
            {
                if (payload.Length < 12)
                    return false;
                byte fragmentIndex = payload[9];
                byte fragmentCount = payload[10];
                if (fragmentCount < 1 || fragmentIndex >= fragmentCount)
                    return false;
                uint totalLength = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(5, 4));
                if (totalLength < 1 || totalLength > ControlFragmentation.MaxFragmentTotalBytes)
                    return false;
                int chunkLength = payload.Length - 11;
                if (chunkLength > ControlFragmentation.MaxFragmentChunkBytes)
                    return false;
                // Enforce the sender-side fragmentation contract: count = ceil(total / chunkLimit)
                // and every non-final chunk is exactly chunkLimit bytes.
                long expectedCount = ((long)totalLength + ControlFragmentation.MaxFragmentChunkBytes - 1) / ControlFragmentation.MaxFragmentChunkBytes;
                if (expectedCount != fragmentCount)
                    return false;
                int expectedChunkLength = fragmentIndex == fragmentCount - 1
                    ? (int)(totalLength - (long)(fragmentCount - 1) * ControlFragmentation.MaxFragmentChunkBytes)
                    : ControlFragmentation.MaxFragmentChunkBytes;
                if (chunkLength != expectedChunkLength)
                    return false;
                message = new FragmentMessage
                {
                    MessageId = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(1, 4)),
                    TotalLength = totalLength,
                    FragmentIndex = fragmentIndex,
                    FragmentCount = fragmentCount,
                    Chunk = payload.Slice(11, chunkLength).ToArray(),
                };
                return true;
            }
            default:
                return false;
        }
    }
}
