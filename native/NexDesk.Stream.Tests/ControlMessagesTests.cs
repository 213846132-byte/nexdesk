using System;
using System.Collections.Generic;
using System.Linq;
using NexDesk.Stream.Core;
using Xunit;

namespace NexDesk.Stream.Tests;

public sealed class ControlMessagesTests
{
    private static List<ControlMessage> BuildAllMessages()
    {
        var cursorPixels = new byte[257];
        for (int i = 0; i < cursorPixels.Length; i++)
            cursorPixels[i] = (byte)(i * 13 + 5);

        return new List<ControlMessage>
        {
            new HelloMessage
            {
                ProtocolVersion = 0x1234,
                Capabilities = 0xDEADBEEF,
                Width = 3840,
                Height = 2160,
                Fps = 120,
                TargetBitrateKbps = 60000,
            },
            new HelloAckMessage
            {
                ProtocolVersion = 0x0102,
                Capabilities = 0xCAFEBABE,
                Status = 3,
                Width = 2560,
                Height = 1440,
                Fps = 144,
                TargetBitrateKbps = 25000,
            },
            new PingMessage { ClientTimestampUs = 0xFEDCBA9876543210UL },
            new PongMessage { ClientTimestampUs = 0x0123456789ABCDEFUL, ServerTimestampUs = 0xFEDCBA9876543210UL },
            new KeyframeRequestMessage { Reason = KeyframeRequestReason.PacketLoss },
            new VideoNackMessage { FrameId = 0x11223344, MissingBitmap = new byte[] { 0b0000_0101, 0b1000_0000, 0x00, 0x7F } },
            new BitrateFeedbackMessage { TargetBitrateKbps = 18500, LossPerMyriad = 375, RttUs = 12500 },
            new CursorShapeMessage
            {
                CursorHash = 0xA1B2C3D4,
                Width = 48,
                Height = 48,
                HotspotX = -7,
                HotspotY = 13,
                Format = CursorFormat.MaskedColor,
                Visible = true,
                PixelData = cursorPixels,
            },
            new CursorPosMessage { X = -1920, Y = 1080, Visible = false },
            new FragmentMessage
            {
                MessageId = 77,
                TotalLength = 5000,
                FragmentIndex = 2,
                FragmentCount = 4,
                Chunk = new byte[ControlFragmentation.MaxFragmentChunkBytes],
            },
        };
    }

    private static void AssertMessagesEqual(ControlMessage expected, ControlMessage actual)
    {
        Assert.Equal(expected.GetType(), actual.GetType());
        Assert.Equal(expected.Type, actual.Type);
        Assert.Equal(expected.EncodedSize, actual.EncodedSize);
        switch (expected)
        {
            case HelloMessage h:
            {
                var a = Assert.IsType<HelloMessage>(actual);
                Assert.Equal(h.ProtocolVersion, a.ProtocolVersion);
                Assert.Equal(h.Capabilities, a.Capabilities);
                Assert.Equal(h.Width, a.Width);
                Assert.Equal(h.Height, a.Height);
                Assert.Equal(h.Fps, a.Fps);
                Assert.Equal(h.TargetBitrateKbps, a.TargetBitrateKbps);
                break;
            }
            case HelloAckMessage h:
            {
                var a = Assert.IsType<HelloAckMessage>(actual);
                Assert.Equal(h.ProtocolVersion, a.ProtocolVersion);
                Assert.Equal(h.Capabilities, a.Capabilities);
                Assert.Equal(h.Status, a.Status);
                Assert.Equal(h.Width, a.Width);
                Assert.Equal(h.Height, a.Height);
                Assert.Equal(h.Fps, a.Fps);
                Assert.Equal(h.TargetBitrateKbps, a.TargetBitrateKbps);
                break;
            }
            case PingMessage p:
            {
                var a = Assert.IsType<PingMessage>(actual);
                Assert.Equal(p.ClientTimestampUs, a.ClientTimestampUs);
                break;
            }
            case PongMessage p:
            {
                var a = Assert.IsType<PongMessage>(actual);
                Assert.Equal(p.ClientTimestampUs, a.ClientTimestampUs);
                Assert.Equal(p.ServerTimestampUs, a.ServerTimestampUs);
                break;
            }
            case KeyframeRequestMessage k:
            {
                var a = Assert.IsType<KeyframeRequestMessage>(actual);
                Assert.Equal(k.Reason, a.Reason);
                break;
            }
            case VideoNackMessage n:
            {
                var a = Assert.IsType<VideoNackMessage>(actual);
                Assert.Equal(n.FrameId, a.FrameId);
                Assert.Equal(n.MissingBitmap, a.MissingBitmap);
                break;
            }
            case BitrateFeedbackMessage b:
            {
                var a = Assert.IsType<BitrateFeedbackMessage>(actual);
                Assert.Equal(b.TargetBitrateKbps, a.TargetBitrateKbps);
                Assert.Equal(b.LossPerMyriad, a.LossPerMyriad);
                Assert.Equal(b.RttUs, a.RttUs);
                break;
            }
            case CursorShapeMessage c:
            {
                var a = Assert.IsType<CursorShapeMessage>(actual);
                Assert.Equal(c.CursorHash, a.CursorHash);
                Assert.Equal(c.Width, a.Width);
                Assert.Equal(c.Height, a.Height);
                Assert.Equal(c.HotspotX, a.HotspotX);
                Assert.Equal(c.HotspotY, a.HotspotY);
                Assert.Equal(c.Format, a.Format);
                Assert.Equal(c.Visible, a.Visible);
                Assert.Equal(c.PixelData, a.PixelData);
                break;
            }
            case CursorPosMessage c:
            {
                var a = Assert.IsType<CursorPosMessage>(actual);
                Assert.Equal(c.X, a.X);
                Assert.Equal(c.Y, a.Y);
                Assert.Equal(c.Visible, a.Visible);
                break;
            }
            case FragmentMessage f:
            {
                var a = Assert.IsType<FragmentMessage>(actual);
                Assert.Equal(f.MessageId, a.MessageId);
                Assert.Equal(f.TotalLength, a.TotalLength);
                Assert.Equal(f.FragmentIndex, a.FragmentIndex);
                Assert.Equal(f.FragmentCount, a.FragmentCount);
                Assert.Equal(f.Chunk, a.Chunk);
                break;
            }
        }
    }

    [Fact]
    public void AllMessages_RoundTripThroughCompactBinaryCodec()
    {
        List<ControlMessage> messages = BuildAllMessages();
        foreach (ControlMessage message in messages)
        {
            byte[] serialized = ControlCodec.Serialize(message);
            Assert.Equal(message.EncodedSize, serialized.Length);
            Assert.Equal((byte)message.Type, serialized[0]);
            // Binary format, never JSON.
            Assert.NotEqual((byte)'{', serialized[0]);

            Assert.True(ControlCodec.TryDeserialize(serialized, out ControlMessage? decoded));
            Assert.NotNull(decoded);
            AssertMessagesEqual(message, decoded!);
        }
    }

    [Fact]
    public void FixedSizes_MatchProtocolLayout()
    {
        Assert.Equal(16, new HelloMessage().EncodedSize);
        Assert.Equal(17, new HelloAckMessage().EncodedSize);
        Assert.Equal(9, new PingMessage().EncodedSize);
        Assert.Equal(17, new PongMessage().EncodedSize);
        Assert.Equal(2, new KeyframeRequestMessage().EncodedSize);
        Assert.Equal(10, new CursorPosMessage().EncodedSize);
        Assert.Equal(11, new BitrateFeedbackMessage().EncodedSize);
        Assert.Equal(19, new CursorShapeMessage().EncodedSize);
        Assert.Equal(7 + 3, new VideoNackMessage { MissingBitmap = new byte[3] }.EncodedSize);
        Assert.Equal(11 + 5, new FragmentMessage { Chunk = new byte[5] }.EncodedSize);
    }

    [Fact]
    public void PingPong_CarryFull64BitTimestamps()
    {
        ulong high = 0xFFFF_FFFE_1234_5678UL;
        byte[] ping = new PingMessage { ClientTimestampUs = high }.Serialize();
        Assert.Equal(9, ping.Length);
        Assert.True(ControlCodec.TryDeserialize(ping, out ControlMessage? pingDecoded));
        Assert.Equal(high, Assert.IsType<PingMessage>(pingDecoded).ClientTimestampUs);

        ulong server = 0x8000_0000_0000_0001UL;
        byte[] pong = new PongMessage { ClientTimestampUs = high, ServerTimestampUs = server }.Serialize();
        Assert.Equal(17, pong.Length);
        Assert.True(ControlCodec.TryDeserialize(pong, out ControlMessage? pongDecoded));
        var p = Assert.IsType<PongMessage>(pongDecoded);
        Assert.Equal(high, p.ClientTimestampUs);
        Assert.Equal(server, p.ServerTimestampUs);
    }

    [Fact]
    public void CursorShape_SupportsExactly64KbPixelData_AndRejectsMore()
    {
        var pixels = new byte[CursorShapeMessage.MaxPixelBytes]; // 65536 bytes = 64 KB
        new Random(42).NextBytes(pixels);
        var shape = new CursorShapeMessage
        {
            CursorHash = 0x12345678,
            Width = 256,
            Height = 256,
            HotspotX = short.MinValue,
            HotspotY = short.MaxValue,
            Format = CursorFormat.Mono,
            Visible = false,
            PixelData = pixels,
        };

        byte[] serialized = shape.Serialize();
        Assert.Equal(19 + 65536, serialized.Length);
        Assert.True(ControlCodec.TryDeserialize(serialized, out ControlMessage? decoded));
        var actual = Assert.IsType<CursorShapeMessage>(decoded);
        Assert.Equal(pixels, actual.PixelData);
        Assert.Equal(shape.HotspotX, actual.HotspotX);
        Assert.Equal(shape.HotspotY, actual.HotspotY);

        var tooBig = new byte[CursorShapeMessage.MaxPixelBytes + 1];
        var invalid = new CursorShapeMessage { PixelData = tooBig };
        Assert.False(ControlCodec.TrySerialize(invalid, new byte[19 + tooBig.Length], out _));
        Assert.Throws<ArgumentException>(() => invalid.Serialize());
    }

    [Fact]
    public void VideoNack_BitmapHelpers_IdentifyMissingShards()
    {
        var nack = new VideoNackMessage { FrameId = 5, MissingBitmap = new byte[] { 0b0000_0101, 0b1000_0000 } };
        Assert.True(nack.IsShardMissing(0));
        Assert.False(nack.IsShardMissing(1));
        Assert.True(nack.IsShardMissing(2));
        Assert.False(nack.IsShardMissing(8));
        Assert.True(nack.IsShardMissing(15));
        Assert.False(nack.IsShardMissing(16));
        Assert.False(nack.IsShardMissing(-1));
        Assert.False(nack.IsShardMissing(6144)); // beyond the 6144-shard bitmap range
    }

    [Fact]
    public void VideoNack_SupportsLargeShardIndices_3000_5000_6000_WithUshortLengthWireLayout()
    {
        var bitmap = new byte[VideoNackMessage.MaxBitmapBytes]; // 768 bytes => 6144 shards
        int[] missing = { 3000, 5000, 6000 };
        foreach (int index in missing)
            bitmap[index >> 3] |= (byte)(1 << (index & 7));

        var nack = new VideoNackMessage { FrameId = 0xA1B2C3D4, MissingBitmap = bitmap };
        Assert.Equal(7 + 768, nack.EncodedSize);
        byte[] wire = nack.Serialize();
        Assert.Equal(7 + 768, wire.Length);
        Assert.True(wire.Length <= PacketCodec.MaxPayloadLength);
        Assert.Equal((byte)ControlMessageType.VideoNack, wire[0]);
        Assert.Equal(0xA1B2C3D4u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(wire.AsSpan(1, 4)));
        Assert.Equal((ushort)768, System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(wire.AsSpan(5, 2)));

        Assert.True(ControlCodec.TryDeserialize(wire, out ControlMessage? decoded));
        var actual = Assert.IsType<VideoNackMessage>(decoded);
        Assert.Equal(nack.FrameId, actual.FrameId);
        Assert.Equal(bitmap, actual.MissingBitmap);
        foreach (int index in missing)
            Assert.True(actual.IsShardMissing(index), $"Shard {index} should be marked missing.");
        foreach (int index in new[] { 0, 2999, 3001, 4999, 5001, 5999, 6001, 6143 })
            Assert.False(actual.IsShardMissing(index), $"Shard {index} should not be marked missing.");
        Assert.False(actual.IsShardMissing(6144)); // out of range
        Assert.False(actual.IsShardMissing(-1));

        // Length field is ushort LE: corrupting the high byte must break the exact-length check.
        byte[] badHigh = wire.ToArray();
        badHigh[6] = 0x01;
        Assert.False(ControlCodec.TryDeserialize(badHigh, out _));
        // Truncated/oversized payloads are rejected strictly.
        Assert.False(ControlCodec.TryDeserialize(wire.AsSpan(0, wire.Length - 1), out _));
        Assert.False(ControlCodec.TryDeserialize(wire.Concat(new byte[] { 0 }).ToArray(), out _));
        Assert.False(ControlCodec.TrySerialize(new VideoNackMessage { MissingBitmap = new byte[VideoNackMessage.MaxBitmapBytes + 1] }, new byte[1400], out _));
    }

    [Fact]
    public void TruncatedMessages_AreRejectedWithoutThrowing()
    {
        foreach (ControlMessage message in BuildAllMessages())
        {
            byte[] serialized = message.Serialize();
            for (int cut = 0; cut < serialized.Length; cut++)
                Assert.False(ControlCodec.TryDeserialize(serialized.AsSpan(0, cut), out _));

            // One trailing byte invalidates the strict length checks.
            byte[] withTrailing = new byte[serialized.Length + 1];
            serialized.CopyTo(withTrailing, 0);
            Assert.False(ControlCodec.TryDeserialize(withTrailing, out _));
        }
    }

    [Fact]
    public void UnknownOrInvalidFieldValues_AreRejected()
    {
        Assert.False(ControlCodec.TryDeserialize(ReadOnlySpan<byte>.Empty, out _));
        foreach (byte type in new byte[] { 0, 11, 12, 127, 255 })
            Assert.False(ControlCodec.TryDeserialize(new byte[] { type, 0, 0, 0, 0, 0, 0, 0 }, out _));

        // CursorShape: invalid format, invalid visible byte, pixel length overflow, length mismatch.
        byte[] shape = new CursorShapeMessage { PixelData = new byte[32] }.Serialize();
        byte[] badFormat = shape.ToArray();
        badFormat[13] = 3;
        Assert.False(ControlCodec.TryDeserialize(badFormat, out _));
        byte[] badVisible = shape.ToArray();
        badVisible[14] = 2;
        Assert.False(ControlCodec.TryDeserialize(badVisible, out _));
        byte[] tooLongPixels = shape.ToArray();
        BitConverter.TryWriteBytes(tooLongPixels.AsSpan(15, 4), (uint)CursorShapeMessage.MaxPixelBytes + 1);
        Assert.False(ControlCodec.TryDeserialize(tooLongPixels, out _));
        byte[] hugePixels = shape.ToArray();
        BitConverter.TryWriteBytes(hugePixels.AsSpan(15, 4), uint.MaxValue);
        Assert.False(ControlCodec.TryDeserialize(hugePixels, out _));
        byte[] shortPixels = shape.ToArray();
        BitConverter.TryWriteBytes(shortPixels.AsSpan(15, 4), 33u);
        Assert.False(ControlCodec.TryDeserialize(shortPixels, out _));
        Assert.False(ControlCodec.TrySerialize(new CursorShapeMessage { Format = (CursorFormat)3 }, new byte[64], out _));

        // CursorPos visible byte must be 0 or 1.
        byte[] cursorPos = new CursorPosMessage { X = 1, Y = 2, Visible = true }.Serialize();
        cursorPos[9] = 2;
        Assert.False(ControlCodec.TryDeserialize(cursorPos, out _));

        // VideoNack: empty bitmap, oversize bitmap (> 768 bytes), zero length field.
        Assert.False(ControlCodec.TrySerialize(new VideoNackMessage { MissingBitmap = Array.Empty<byte>() }, new byte[1024], out _));
        Assert.False(ControlCodec.TrySerialize(new VideoNackMessage { MissingBitmap = new byte[VideoNackMessage.MaxBitmapBytes + 1] }, new byte[1024], out _));
        Assert.True(ControlCodec.TrySerialize(new VideoNackMessage { MissingBitmap = new byte[VideoNackMessage.MaxBitmapBytes] }, new byte[1400], out int maxNackWritten));
        Assert.Equal(7 + VideoNackMessage.MaxBitmapBytes, maxNackWritten);
        byte[] nack = new VideoNackMessage { FrameId = 1, MissingBitmap = new byte[] { 1 } }.Serialize();
        Assert.Equal((ushort)1, System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(nack.AsSpan(5, 2)));
        byte[] nackZeroLen = nack.ToArray();
        nackZeroLen[5] = 0;
        nackZeroLen[6] = 0;
        Assert.False(ControlCodec.TryDeserialize(nackZeroLen, out _));
        byte[] nackTooMany = nack.ToArray();
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(nackTooMany.AsSpan(5, 2), (ushort)(VideoNackMessage.MaxBitmapBytes + 1));
        Assert.False(ControlCodec.TryDeserialize(nackTooMany, out _));

        // BitrateFeedback: loss per myriad beyond 10000.
        Assert.False(ControlCodec.TrySerialize(new BitrateFeedbackMessage { LossPerMyriad = 10001 }, new byte[32], out _));
        byte[] feedback = new BitrateFeedbackMessage { LossPerMyriad = 10000 }.Serialize();
        BitConverter.TryWriteBytes(feedback.AsSpan(5, 2), (ushort)10001);
        Assert.False(ControlCodec.TryDeserialize(feedback, out _));

        // Fragment: index must be below count, chunk bounded and non-empty, and serialization must
        // enforce the exact same count/chunk-length contract as deserialization.
        Assert.False(ControlCodec.TrySerialize(new FragmentMessage { MessageId = 1, TotalLength = 10, FragmentIndex = 1, FragmentCount = 1, Chunk = new byte[10] }, new byte[64], out _));
        Assert.False(ControlCodec.TrySerialize(new FragmentMessage { MessageId = 1, TotalLength = 10, FragmentIndex = 0, FragmentCount = 1, Chunk = Array.Empty<byte>() }, new byte[64], out _));
        Assert.False(ControlCodec.TrySerialize(new FragmentMessage { MessageId = 1, TotalLength = 5000, FragmentIndex = 2, FragmentCount = 4, Chunk = new byte[1388] }, new byte[1400], out _)); // non-final chunk shorter than limit
        Assert.False(ControlCodec.TrySerialize(new FragmentMessage { MessageId = 1, TotalLength = 5000, FragmentIndex = 0, FragmentCount = 3, Chunk = new byte[1389] }, new byte[1400], out _)); // wrong fragment count
        byte[] fragment = new FragmentMessage { MessageId = 1, TotalLength = 5, FragmentIndex = 0, FragmentCount = 1, Chunk = new byte[5] }.Serialize();
        fragment[9] = 1; // index == count
        Assert.False(ControlCodec.TryDeserialize(fragment, out _));
        fragment[9] = 0;
        fragment[10] = 0; // count 0
        Assert.False(ControlCodec.TryDeserialize(fragment, out _));

        // Wrong fixed lengths.
        Assert.False(ControlCodec.TryDeserialize(new HelloMessage().Serialize().Concat(new byte[] { 0 }).ToArray(), out _));
        Assert.False(ControlCodec.TryDeserialize(new byte[] { (byte)ControlMessageType.Ping, 1, 2, 3 }, out _));
    }

    [Fact]
    public void RandomGarbage_NeverThrows()
    {
        var rng = new Random(998877);
        byte[] buffer = new byte[1024];
        for (int i = 0; i < 3000; i++)
        {
            int length = rng.Next(0, 512);
            rng.NextBytes(buffer.AsSpan(0, length));
            if (length >= 1)
                buffer[0] = (byte)rng.Next(0, 13);
            bool ok = ControlCodec.TryDeserialize(buffer.AsSpan(0, length), out ControlMessage? message);
            if (ok)
                Assert.NotNull(message);
        }
    }

    [Fact]
    public void Fragmentation_RoundTripsLargeCursorShape_OutOfOrder()
    {
        var pixels = new byte[40000];
        new Random(7).NextBytes(pixels);
        var shape = new CursorShapeMessage
        {
            CursorHash = 0xCAFEBABE,
            Width = 100,
            Height = 100,
            HotspotX = 3,
            HotspotY = -4,
            Format = CursorFormat.Color,
            Visible = true,
            PixelData = pixels,
        };

        Assert.True(ControlFragmentation.RequiresFragmentation(shape));
        List<FragmentMessage> fragments = ControlFragmentation.Fragment(shape, messageId: 0x55AA55AA);
        Assert.True(fragments.Count > 1);
        Assert.Equal(fragments.Count, fragments[0].FragmentCount);
        foreach (FragmentMessage fragment in fragments)
        {
            byte[] wire = fragment.Serialize();
            Assert.True(wire.Length <= PacketCodec.MaxPayloadLength, $"Fragment wire size {wire.Length} exceeds a single packet payload.");
            Assert.Equal((byte)ControlMessageType.Fragment, wire[0]);
            Assert.True(ControlCodec.TryDeserialize(wire, out ControlMessage? decodedFragment));
            Assert.IsType<FragmentMessage>(decodedFragment);
        }

        // Deliver fragments out of order (reverse + interleaved shuffle).
        var reassembler = new ControlReassembler(maxInFlight: 2, maxAgeMs: 1000);
        var order = fragments.AsEnumerable().Reverse().ToList();
        ControlMessage? completed = null;
        for (int i = 0; i < order.Count; i++)
        {
            bool done = reassembler.TryAdd(order[i], i * 5, out ControlMessage? message);
            if (i < order.Count - 1)
            {
                Assert.False(done);
                Assert.Null(message);
            }
            else
            {
                Assert.True(done);
                completed = message;
            }
        }

        Assert.NotNull(completed);
        AssertMessagesEqual(shape, completed!);
        Assert.Equal(0, reassembler.InFlightCount);

        // Small messages do not require fragmentation; a count-1 fragment still round-trips.
        var small = new PingMessage { ClientTimestampUs = 42 };
        Assert.False(ControlFragmentation.RequiresFragmentation(small));
        List<FragmentMessage> single = ControlFragmentation.Fragment(small, 9);
        Assert.Single(single);
        Assert.True(reassembler.TryAdd(single[0], 100, out ControlMessage? ping));
        Assert.Equal(42UL, Assert.IsType<PingMessage>(ping).ClientTimestampUs);
    }

    [Fact]
    public void Fragmentation_RejectsMalformed_AndBoundsInFlightState()
    {
        var pixels = new byte[20000];
        new Random(11).NextBytes(pixels);
        var shape = new CursorShapeMessage { PixelData = pixels };
        List<FragmentMessage> fragments = ControlFragmentation.Fragment(shape, 5);
        Assert.True(fragments.Count > 3);

        var reassembler = new ControlReassembler(maxInFlight: 2, maxAgeMs: 100);
        // Malformed fragments are rejected without throwing.
        Assert.False(reassembler.TryAdd(null!, 0, out _));
        Assert.False(reassembler.TryAdd(new FragmentMessage { MessageId = 1, TotalLength = 2000, FragmentIndex = 0, FragmentCount = 1, Chunk = new byte[100] }, 0, out _));
        Assert.False(reassembler.TryAdd(new FragmentMessage { MessageId = 1, TotalLength = 1390, FragmentIndex = 0, FragmentCount = 1, Chunk = new byte[1389] }, 0, out _));

        // Duplicate fragment is ignored.
        Assert.False(reassembler.TryAdd(fragments[0], 0, out _));
        Assert.False(reassembler.TryAdd(fragments[0], 1, out _));
        Assert.Equal(1, reassembler.InFlightCount);

        // Second in-flight message with the same id but inconsistent metadata is rejected.
        var conflicting = new FragmentMessage
        {
            MessageId = fragments[0].MessageId,
            TotalLength = fragments[0].TotalLength + 10,
            FragmentIndex = 0,
            FragmentCount = fragments[0].FragmentCount,
            Chunk = fragments[0].Chunk,
        };
        Assert.False(reassembler.TryAdd(conflicting, 2, out _));

        // Stale entries are evicted by age.
        Assert.False(reassembler.TryAdd(fragments[1], 50, out _));
        Assert.Equal(1, reassembler.InFlightCount);
        Assert.False(reassembler.TryAdd(fragments[2], 151, out _)); // entry from t=0 expired (>= 100 ms)
        Assert.Equal(1, reassembler.InFlightCount);

        // Max in-flight bound: two concurrent messages, third evicts the oldest.
        List<FragmentMessage> other1 = ControlFragmentation.Fragment(shape, 6);
        List<FragmentMessage> other2 = ControlFragmentation.Fragment(shape, 7);
        var bounded = new ControlReassembler(maxInFlight: 2, maxAgeMs: 10000);
        Assert.False(bounded.TryAdd(other1[0], 0, out _));
        Assert.False(bounded.TryAdd(other2[0], 1, out _));
        Assert.Equal(2, bounded.InFlightCount);
        Assert.False(bounded.TryAdd(fragments[0], 2, out _));
        Assert.Equal(2, bounded.InFlightCount); // oldest (other1) evicted

        // Corrupted chunk data that still has valid framing decodes to nothing and yields no message.
        List<FragmentMessage> corruptList = ControlFragmentation.Fragment(shape, 77);
        byte[] badChunk = (byte[])corruptList[0].Chunk.Clone();
        badChunk[0] = 0; // invalid control message type once reassembled
        corruptList[0] = new FragmentMessage
        {
            MessageId = 77,
            TotalLength = corruptList[0].TotalLength,
            FragmentIndex = 0,
            FragmentCount = corruptList[0].FragmentCount,
            Chunk = badChunk,
        };
        var corruptReassembler = new ControlReassembler(maxInFlight: 2, maxAgeMs: 1000);
        bool completed = false;
        ControlMessage? result = null;
        for (int i = 0; i < corruptList.Count; i++)
            completed = corruptReassembler.TryAdd(corruptList[i], i, out result);
        Assert.False(completed);
        Assert.Null(result);
        Assert.Equal(0, corruptReassembler.InFlightCount);
        bounded.Clear();
        Assert.Equal(0, bounded.InFlightCount);
    }

    [Fact]
    public void ControlReassembler_EvictExpired_IsPublicAndReleasesStaleInFlightEntries()
    {
        var pixels = new byte[20000];
        new Random(13).NextBytes(pixels);
        var shape = new CursorShapeMessage { PixelData = pixels };
        List<FragmentMessage> fragments = ControlFragmentation.Fragment(shape, 0x01020304);
        var reassembler = new ControlReassembler(maxInFlight: 2, maxAgeMs: 100);

        Assert.False(reassembler.TryAdd(fragments[0], 0, out _));
        Assert.Equal(1, reassembler.InFlightCount);
        Assert.Equal(0, reassembler.EvictExpired(99));
        Assert.Equal(1, reassembler.InFlightCount);
        Assert.Equal(1, reassembler.EvictExpired(100)); // age >= maxAgeMs
        Assert.Equal(0, reassembler.InFlightCount);
        Assert.Equal(0, reassembler.EvictExpired(200)); // nothing left
        reassembler.Clear();
        Assert.Equal(0, reassembler.InFlightCount);

        // A complete message reassembles normally after the stale entry was evicted.
        ControlMessage? completed = null;
        bool done = false;
        for (int i = 0; i < fragments.Count; i++)
        {
            done = reassembler.TryAdd(fragments[i], 300 + i, out completed);
            if (i < fragments.Count - 1)
                Assert.False(done);
        }
        Assert.True(done);
        AssertMessagesEqual(shape, completed!);
        Assert.Equal(0, reassembler.InFlightCount);
    }
}
