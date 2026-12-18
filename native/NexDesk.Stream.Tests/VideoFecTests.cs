using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using NexDesk.Stream.Core;
using Xunit;
using Xunit.Abstractions;

namespace NexDesk.Stream.Tests;

public sealed class VideoFecTests
{
    private readonly ITestOutputHelper _output;

    public VideoFecTests(ITestOutputHelper output) => _output = output;

    private sealed class CapturedShard
    {
        public VideoShardHeader Header;
        public byte[] Data = Array.Empty<byte>();
    }

    private sealed class Receiver
    {
        public VideoFrameReassembler Reassembler { get; }
        public List<(uint FrameId, byte[] Data, VideoFrameFlags Flags, uint TimestampUs, int Length)> Frames { get; } = new();
        public List<(uint FrameId, bool NeedsKeyframe)> Drops { get; } = new();

        public Receiver(int maxActiveFrames = VideoFrameReassembler.DefaultMaxActiveFrames, double maxAgeMs = VideoFrameReassembler.DefaultFrameMaxAgeMs, int maxFrameBytes = VideoFrameReassembler.DefaultMaxFrameBytes)
        {
            Reassembler = new VideoFrameReassembler(maxActiveFrames, maxAgeMs, maxFrameBytes);
            Reassembler.OnFrameCompleted = f => Frames.Add((f.FrameId, f.ToArray(), f.Flags, f.CodecTimestampUs, f.Length));
            Reassembler.OnFrameDropped = (id, needsKey) => Drops.Add((id, needsKey));
        }

        public bool Feed(CapturedShard shard, long nowMs) => Reassembler.AddShard(in shard.Header, shard.Data, nowMs);
    }

    private static byte[] MakeFrame(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static List<CapturedShard> Packetize(VideoFecPacketizer packetizer, uint frameId, VideoFrameFlags flags, uint timestampUs, byte[] frame)
    {
        var shards = new List<CapturedShard>();
        packetizer.EmitShards(frameId, flags, timestampUs, frame, (in VideoShardHeader header, ReadOnlySpan<byte> data) =>
        {
            shards.Add(new CapturedShard { Header = header, Data = data.ToArray() });
        });
        return shards;
    }

    private static void AssertFrameContent(byte[] actual, uint frameId, byte[] baseFrame)
    {
        Assert.Equal(baseFrame.Length, actual.Length);
        Assert.Equal(frameId, BinaryPrimitives.ReadUInt32LittleEndian(actual.AsSpan(0, 4)));
        Assert.True(actual.AsSpan(4).SequenceEqual(baseFrame.AsSpan(4)), $"Frame {frameId} content mismatch.");
    }

    // ------------------------------------------------------------------
    // Shard header codec
    // ------------------------------------------------------------------

    [Fact]
    public void ShardHeader_HasLittleEndianLayout_AndRoundTrips()
    {
        var header = new VideoShardHeader
        {
            FrameId = 0x11223344,
            Flags = VideoFrameFlags.KeyFrame | VideoFrameFlags.Hevc,
            DataShardCount = 3,
            FecShardCount = 2,
            ShardIndex = 1,
            GroupSize = 2,
            CodecTimestampUs = 0xAABBCCDD,
            OriginalFrameBytes = 3000,
        };
        byte[] data = MakeFrame(1000, 1);
        byte[] payload = new byte[1400];
        int length = VideoShardCodec.WritePacketPayload(payload, in header, data);
        Assert.Equal(20 + 1000, length);

        Assert.Equal(0x11223344u, BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(0, 4)));
        Assert.Equal(0x05, payload[4]);
        Assert.Equal((ushort)3, BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(5, 2)));
        Assert.Equal((ushort)2, BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(7, 2)));
        Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(9, 2)));
        Assert.Equal(2, payload[11]);
        Assert.Equal(0xAABBCCDDu, BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(12, 4)));
        Assert.Equal(3000u, BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(16, 4)));
        Assert.Equal(data, payload.AsSpan(20, 1000).ToArray());

        Assert.True(VideoShardCodec.TryRead(payload.AsSpan(0, length), out VideoShardHeader parsed, out ReadOnlySpan<byte> parsedData));
        Assert.Equal(header, parsed);
        Assert.True(parsed.IsKeyFrame);
        Assert.True(parsed.IsHevc);
        Assert.False(parsed.IsParity);
        Assert.Equal(data, parsedData.ToArray());

        // Parity shard header: FecParity bit set and ShardIndex >= DataShardCount.
        var parityHeader = header with { Flags = header.Flags | VideoFrameFlags.FecParity, ShardIndex = 4 };
        Assert.True(VideoShardCodec.ValidateHeader(in parityHeader, 1000));
        Assert.True(parityHeader.IsParity);

        // Truncated header (19 bytes < 20-byte header).
        Assert.False(VideoShardCodec.TryRead(payload.AsSpan(0, 19), out _, out _));
    }

    [Fact]
    public void ShardHeader_ValidationRejectsMalformedCombinations()
    {
        var valid = new VideoShardHeader
        {
            FrameId = 1,
            Flags = VideoFrameFlags.KeyFrame,
            DataShardCount = 4,
            FecShardCount = 1,
            ShardIndex = 0,
            GroupSize = 4,
            CodecTimestampUs = 0,
            OriginalFrameBytes = 4000,
        };
        Assert.True(VideoShardCodec.ValidateHeader(in valid, 1000));

        Assert.False(VideoShardCodec.ValidateHeader(valid with { Flags = (VideoFrameFlags)0x08 }, 1000));
        Assert.False(VideoShardCodec.ValidateHeader(valid with { DataShardCount = 0 }, 1000));
        Assert.False(VideoShardCodec.ValidateHeader(valid with { GroupSize = 1 }, 1000));
        Assert.False(VideoShardCodec.ValidateHeader(valid with { GroupSize = 17 }, 1000));
        Assert.False(VideoShardCodec.ValidateHeader(valid with { FecShardCount = 2 }, 1000));
        Assert.False(VideoShardCodec.ValidateHeader(valid with { FecShardCount = 0 }, 1000));
        Assert.False(VideoShardCodec.ValidateHeader(valid with { ShardIndex = 5 }, 1000));
        Assert.False(VideoShardCodec.ValidateHeader(valid with { ShardIndex = 4 }, 1000)); // parity index without FecParity flag
        Assert.False(VideoShardCodec.ValidateHeader(valid with { Flags = VideoFrameFlags.FecParity }, 1000)); // data index with parity flag
        Assert.False(VideoShardCodec.ValidateHeader(valid with { ShardIndex = 5, Flags = VideoFrameFlags.FecParity }, 1000)); // index beyond n + fec
        Assert.False(VideoShardCodec.ValidateHeader(valid with { OriginalFrameBytes = 3 }, 1000)); // fewer bytes than data shards
        Assert.False(VideoShardCodec.ValidateHeader(valid with { OriginalFrameBytes = 4u * VideoShardCodec.MaxShardDataBytes + 1 }, 1000));
        Assert.False(VideoShardCodec.ValidateHeader(valid, 0));
        Assert.False(VideoShardCodec.ValidateHeader(valid, VideoShardCodec.MaxShardDataBytes + 1));

        // Valid parity shard in range.
        var parity = valid with { ShardIndex = 4, Flags = VideoFrameFlags.FecParity };
        Assert.True(VideoShardCodec.ValidateHeader(in parity, 10));

        // Writer rejects invalid header/data.
        byte[] buffer = new byte[1400];
        Assert.Throws<ArgumentException>(() => VideoShardCodec.WritePacketPayload(buffer, valid with { OriginalFrameBytes = 3 }, new byte[10]));
        Assert.Throws<ArgumentException>(() => VideoShardCodec.WritePacketPayload(buffer, valid, new byte[0]));

        // Fuzzed payloads never throw.
        var rng = new Random(777);
        byte[] fuzz = new byte[400];
        for (int i = 0; i < 3000; i++)
        {
            int len = rng.Next(0, 200);
            rng.NextBytes(fuzz.AsSpan(0, len));
            if (len >= VideoShardCodec.HeaderSize && (i & 1) == 0)
            {
                buffer.AsSpan(0, VideoShardCodec.HeaderSize).CopyTo(fuzz); // valid-looking header with random tail lengths
            }
            VideoShardCodec.TryRead(fuzz.AsSpan(0, len), out _, out _);
        }
    }

    // ------------------------------------------------------------------
    // Packetizer
    // ------------------------------------------------------------------

    [Fact]
    public void Packetizer_64KbFrame_SplitsInto1200ByteDataShardsAndGroupParity()
    {
        const int frameSize = 65536;
        byte[] frame = MakeFrame(frameSize, 1234);
        var packetizer = new VideoFecPacketizer();
        const uint frameId = 0x0BADF00D;
        const uint ts = 0x12345678;
        const VideoFrameFlags flags = VideoFrameFlags.KeyFrame | VideoFrameFlags.Hevc;

        List<CapturedShard> shards = Packetize(packetizer, frameId, flags, ts, frame);

        const int dataCount = 55; // ceil(65536 / 1200)
        const int fecCount = 14;  // ceil(55 / 4)
        Assert.Equal(dataCount, packetizer.GetDataShardCount(frameSize));
        Assert.Equal(fecCount, packetizer.GetFecShardCount(frameSize));
        Assert.Equal(dataCount + fecCount, shards.Count);
        Assert.Equal(shards.Count, packetizer.EmitShards(frameId, flags, ts, frame, (in VideoShardHeader _, ReadOnlySpan<byte> _) => { }));

        byte[] payloadBuffer = new byte[PacketCodec.MaxPayloadLength];
        for (int i = 0; i < shards.Count; i++)
        {
            CapturedShard shard = shards[i];
            VideoShardHeader h = shard.Header;
            Assert.Equal(frameId, h.FrameId);
            Assert.Equal(dataCount, h.DataShardCount);
            Assert.Equal(fecCount, h.FecShardCount);
            Assert.Equal(4, h.GroupSize);
            Assert.Equal(ts, h.CodecTimestampUs);
            Assert.Equal((uint)frameSize, h.OriginalFrameBytes);
            Assert.Equal(i, h.ShardIndex);
            Assert.True(h.IsKeyFrame);
            Assert.True(h.IsHevc);
            Assert.Equal(i >= dataCount, h.IsParity);

            int wireLength = VideoShardCodec.WritePacketPayload(payloadBuffer, in h, shard.Data);
            Assert.True(wireLength <= PacketCodec.MaxPayloadLength, $"Shard {i} exceeds unified payload limit ({wireLength}).");
            Assert.True(VideoShardCodec.TryRead(payloadBuffer.AsSpan(0, wireLength), out VideoShardHeader parsed, out ReadOnlySpan<byte> parsedData));
            Assert.Equal(h, parsed);
            Assert.Equal(shard.Data, parsedData.ToArray());

            if (i < dataCount)
            {
                int expectedLength = i == dataCount - 1 ? frameSize - (dataCount - 1) * 1200 : 1200;
                Assert.Equal(expectedLength, shard.Data.Length);
                Assert.Equal(frame.AsSpan(i * 1200, expectedLength).ToArray(), shard.Data);
            }
            else
            {
                int g = i - dataCount;
                int start = g * 4;
                int k = Math.Min(4, dataCount - start);
                Assert.Equal(1200 + 2 * k, shard.Data.Length);
            }
        }

        // Verify group 0 parity bytes: XOR of payloads (padded) followed by real shard lengths.
        byte[] parity0 = shards[dataCount].Data;
        var expected = new byte[1208];
        for (int j = 0; j < 4; j++)
        {
            for (int b = 0; b < 1200; b++)
                expected[b] ^= frame[j * 1200 + b];
            BinaryPrimitives.WriteUInt16LittleEndian(expected.AsSpan(1200 + 2 * j, 2), 1200);
        }
        Assert.Equal(expected, parity0);

        // Last parity shard covers the partial final group (shards 52, 53, 54 where 54 is 736 bytes).
        byte[] parityLast = shards[dataCount + 13].Data;
        Assert.Equal(1200 + 2 * 3, parityLast.Length);
        Assert.Equal(736, BinaryPrimitives.ReadUInt16LittleEndian(parityLast.AsSpan(1200 + 4, 2)));
        Assert.Equal(1200, BinaryPrimitives.ReadUInt16LittleEndian(parityLast.AsSpan(1200, 2)));
    }

    [Fact]
    public void Packetizer_RejectsInvalidArguments()
    {
        var packetizer = new VideoFecPacketizer();
        Assert.Throws<ArgumentOutOfRangeException>(() => new VideoFecPacketizer(10));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VideoFecPacketizer(1400));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VideoFecPacketizer(1200, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VideoFecPacketizer(1200, 17));
        byte[] frame = new byte[10];
        Assert.Throws<ArgumentNullException>(() => packetizer.EmitShards(1, VideoFrameFlags.None, 0, frame, null!));
        Assert.Throws<ArgumentException>(() => packetizer.EmitShards(1, VideoFrameFlags.None, 0, ReadOnlySpan<byte>.Empty, (in VideoShardHeader _, ReadOnlySpan<byte> _) => { }));
        Assert.Throws<ArgumentException>(() => packetizer.EmitShards(1, VideoFrameFlags.FecParity, 0, frame, (in VideoShardHeader _, ReadOnlySpan<byte> _) => { }));
        Assert.Throws<ArgumentException>(() => packetizer.EmitShards(1, (VideoFrameFlags)0x08, 0, frame, (in VideoShardHeader _, ReadOnlySpan<byte> _) => { }));
        byte[] oversize = new byte[packetizer.MaxFrameBytes + 1];
        Assert.Throws<ArgumentException>(() => packetizer.EmitShards(1, VideoFrameFlags.None, 0, oversize, (in VideoShardHeader _, ReadOnlySpan<byte> _) => { }));
    }

    // ------------------------------------------------------------------
    // Reassembler + FEC
    // ------------------------------------------------------------------

    [Fact]
    public void Reassembler_RecoversEverySingleMissingDataShard_AndAnySingleMissingParity()
    {
        const int frameSize = 65536;
        byte[] frame = MakeFrame(frameSize, 77);
        var packetizer = new VideoFecPacketizer();
        List<CapturedShard> shards = Packetize(packetizer, 42, VideoFrameFlags.KeyFrame, 98765, frame);
        int dataCount = packetizer.GetDataShardCount(frameSize);
        int fecCount = packetizer.GetFecShardCount(frameSize);

        // Drop each individual data shard: every one must be reconstructed exactly from its group parity.
        for (int drop = 0; drop < dataCount; drop++)
        {
            var receiver = new Receiver();
            for (int i = 0; i < shards.Count; i++)
            {
                if (i == drop)
                    continue;
                Assert.True(receiver.Feed(shards[i], 0));
            }

            Assert.Single(receiver.Frames);
            Assert.Equal(42u, receiver.Frames[0].FrameId);
            Assert.Equal(VideoFrameFlags.KeyFrame, receiver.Frames[0].Flags);
            Assert.Equal(98765u, receiver.Frames[0].TimestampUs);
            Assert.Equal(frameSize, receiver.Frames[0].Length);
            Assert.Equal(frame, receiver.Frames[0].Data);
            Assert.Equal(1, receiver.Reassembler.RecoveredShards);
            Assert.Empty(receiver.Drops);
            Assert.Equal(0, receiver.Reassembler.ActiveFrames);
            Assert.Equal(1, receiver.Reassembler.CompletedFrames);
            Assert.Equal(0, receiver.Reassembler.DroppedFrames);
        }

        // Drop each individual parity shard: all data shards arrive, frame still completes without recovery.
        for (int drop = dataCount; drop < dataCount + fecCount; drop++)
        {
            var receiver = new Receiver();
            for (int i = 0; i < shards.Count; i++)
            {
                if (i == drop)
                    continue;
                Assert.True(receiver.Feed(shards[i], 0));
            }
            Assert.Single(receiver.Frames);
            Assert.Equal(frame, receiver.Frames[0].Data);
            Assert.Equal(0, receiver.Reassembler.RecoveredShards);
            Assert.Equal(0, receiver.Reassembler.ActiveFrames);
        }

        // Reversed delivery order + one lost data shard: exercises pending-last staging and out-of-order parity.
        for (int drop = 0; drop < dataCount; drop += 7)
        {
            var receiver = new Receiver();
            for (int i = shards.Count - 1; i >= 0; i--)
            {
                if (i == drop)
                    continue;
                Assert.True(receiver.Feed(shards[i], 0));
            }
            Assert.Single(receiver.Frames);
            Assert.Equal(frame, receiver.Frames[0].Data);
            // Reversed order: as soon as only one shard of each group is still absent, parity reconstructs it
            // immediately (one recovery per group); the late original copies are then ignored as duplicates.
            Assert.Equal(fecCount, receiver.Reassembler.RecoveredShards);
        }

        // Reversed order with the final (short) shard missing: parity alone supplies the final 736 bytes.
        {
            var receiver = new Receiver();
            for (int i = shards.Count - 1; i >= 0; i--)
            {
                if (i == dataCount - 1)
                    continue;
                Assert.True(receiver.Feed(shards[i], 0));
            }
            Assert.Single(receiver.Frames);
            Assert.Equal(frame, receiver.Frames[0].Data);
            Assert.Equal(fecCount, receiver.Reassembler.RecoveredShards);
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(16)]
    public void Reassembler_RecoversOneLostShardPerGroup_ForEveryGroupSize(int groupSize)
    {
        const int frameSize = 5003;
        byte[] frame = MakeFrame(frameSize, 300 + groupSize);
        var packetizer = new VideoFecPacketizer(mtu: 1200, groupSize: groupSize);
        List<CapturedShard> shards = Packetize(packetizer, 7, VideoFrameFlags.None, 111, frame);
        int dataCount = packetizer.GetDataShardCount(frameSize);
        int fecCount = packetizer.GetFecShardCount(frameSize);

        var dropped = new HashSet<int>();
        for (int g = 0; g < fecCount; g++)
        {
            int start = g * groupSize;
            int k = Math.Min(groupSize, dataCount - start);
            dropped.Add(start + (k - 1)); // drop one data shard in every group, including the partial final group
        }

        var receiver = new Receiver();
        for (int i = 0; i < shards.Count; i++)
        {
            if (dropped.Contains(i))
                continue;
            Assert.True(receiver.Feed(shards[i], 0));
        }

        Assert.Single(receiver.Frames);
        Assert.Equal(frame, receiver.Frames[0].Data);
        Assert.Equal(dropped.Count, receiver.Reassembler.RecoveredShards);
        Assert.Equal(0, receiver.Reassembler.ActiveFrames);
        Assert.Empty(receiver.Drops);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(63)]
    [InlineData(100)]
    [InlineData(1199)]
    [InlineData(1200)]
    [InlineData(1201)]
    [InlineData(2400)]
    [InlineData(2401)]
    public void Reassembler_HandlesTinyFramesAndSingleShardGroups(int frameSize)
    {
        byte[] frame = MakeFrame(frameSize, frameSize + 5);
        var packetizer = new VideoFecPacketizer();
        List<CapturedShard> shards = Packetize(packetizer, 99, VideoFrameFlags.KeyFrame, 1, frame);
        int dataCount = packetizer.GetDataShardCount(frameSize);
        int fecCount = packetizer.GetFecShardCount(frameSize);

        for (int drop = 0; drop < dataCount; drop++)
        {
            var receiver = new Receiver();
            for (int i = 0; i < shards.Count; i++)
            {
                if (i == drop)
                    continue;
                Assert.True(receiver.Feed(shards[i], 0));
            }
            Assert.Single(receiver.Frames);
            Assert.Equal(frame, receiver.Frames[0].Data);
            Assert.Equal(1, receiver.Reassembler.RecoveredShards);
        }

        // Parity only, no data at all: still recovers a single-shard frame (deriving MTU from parity).
        if (dataCount == 1)
        {
            var receiver = new Receiver();
            Assert.True(receiver.Feed(shards[dataCount], 0)); // shard index 1 is the single parity shard
            Assert.Single(receiver.Frames);
            Assert.Equal(frame, receiver.Frames[0].Data);
            Assert.Equal(1, receiver.Reassembler.RecoveredShards);
            Assert.Equal(1, fecCount);
        }
    }

    [Fact]
    public void FivePercentPacketLoss_FecRecoversEveryRecoverableFrame_AtHighRate()
    {
        const int frameCount = 150;
        const int frameSize = 65536;
        const double lossRate = 0.05;
        byte[] baseFrame = MakeFrame(frameSize, 4242);
        var packetizer = new VideoFecPacketizer();
        var receiver = new Receiver();
        var rng = new Random(20261218);

        var recoverable = new bool[frameCount + 1];
        int recoverableFrames = 0;
        int dataCompleteFrames = 0;
        long totalShards = 0;
        long lostPackets = 0;

        var frame = new byte[frameSize];
        for (int i = 0; i < frameCount; i++)
        {
            uint frameId = (uint)(i + 1);
            Buffer.BlockCopy(baseFrame, 0, frame, 0, frameSize);
            BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0, 4), frameId);
            VideoFrameFlags flags = i % 10 == 0 ? VideoFrameFlags.KeyFrame : VideoFrameFlags.None;
            List<CapturedShard> shards = Packetize(packetizer, frameId, flags, (uint)(i * 16667), frame);
            int dataCount = packetizer.GetDataShardCount(frameSize);
            int fecCount = packetizer.GetFecShardCount(frameSize);
            const int groupSize = 4;

            var lost = new bool[shards.Count];
            for (int s = 0; s < shards.Count; s++)
            {
                if (rng.NextDouble() < lossRate)
                {
                    lost[s] = true;
                    lostPackets++;
                }
            }
            totalShards += shards.Count;

            bool dataComplete = true;
            for (int s = 0; s < dataCount; s++)
            {
                if (lost[s])
                {
                    dataComplete = false;
                    break;
                }
            }

            bool canRecover = true;
            for (int g = 0; g < fecCount; g++)
            {
                int start = g * groupSize;
                int k = Math.Min(groupSize, dataCount - start);
                int lostData = 0;
                for (int j = 0; j < k; j++)
                {
                    if (lost[start + j])
                        lostData++;
                }
                bool parityLost = lost[dataCount + g];
                if (!(lostData == 0 || (lostData == 1 && !parityLost)))
                {
                    canRecover = false;
                    break;
                }
            }
            recoverable[frameId] = canRecover;
            if (canRecover)
                recoverableFrames++;
            if (dataComplete)
                dataCompleteFrames++;

            long nowMs = i * 16L;
            for (int s = 0; s < shards.Count; s++)
            {
                if (!lost[s])
                    Assert.True(receiver.Feed(shards[s], nowMs));
            }
        }

        int completed = receiver.Frames.Count;
        int nonRecoverable = frameCount - recoverableFrames;
        double completionRate = completed / (double)frameCount;
        double baselineRate = dataCompleteFrames / (double)frameCount;
        double actualLossRate = lostPackets / (double)totalShards;

        // Every frame whose loss pattern is FEC-recoverable must complete with byte-exact content.
        Assert.Equal(recoverableFrames, completed);
        foreach (var f in receiver.Frames)
        {
            Assert.True(recoverable[f.FrameId], $"Unrecoverable frame {f.FrameId} unexpectedly completed.");
            var expected = (byte[])baseFrame.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(expected.AsSpan(0, 4), f.FrameId);
            Assert.Equal(expected, f.Data);
        }

        // Non-recoverable frames are never emitted; almost all are later abandoned by the window/age rules.
        Assert.All(receiver.Drops, d => Assert.False(recoverable[d.FrameId], $"Recoverable frame {d.FrameId} was dropped."));
        Assert.True(receiver.Drops.Count >= nonRecoverable - receiver.Reassembler.MaxActiveFrames,
            $"Expected most of {nonRecoverable} unrecoverable frames to be dropped eventually, got {receiver.Drops.Count}.");
        Assert.True(receiver.Reassembler.ActiveFrames <= receiver.Reassembler.MaxActiveFrames);

        // FEC must turn the ~5% loss pattern into a high frame-completion rate, far above no-FEC delivery
        // (~5% baseline at 64 KB frames). Default 25% parity (group 4) yields ~70% frame completion at 5% total loss.
        Assert.True(completionRate >= 0.65, $"Frame recovery rate {completionRate:P1} below 65%.");
        Assert.True(completionRate > baselineRate, $"FEC completion {completionRate:P1} should beat no-FEC {baselineRate:P1}.");
        Assert.True(receiver.Reassembler.RecoveredShards > 0);
        Assert.InRange(actualLossRate, 0.03, 0.07);

        string summary = $"frames={frameCount} frameBytes={frameSize} totalShards={totalShards} lostPackets={lostPackets} actualLoss={actualLossRate:P2} " +
                         $"recoverableFrames={recoverableFrames}/{frameCount} completed={completed} completionRate={completionRate:P2} " +
                         $"noFecDataCompleteRate={baselineRate:P2} fecRecoveredShards={receiver.Reassembler.RecoveredShards} droppedIncomplete={receiver.Drops.Count}";
        _output.WriteLine("5% loss: " + summary);
        Metrics.Record("video.fec5pct", summary);
        Metrics.Record("video.fec5pct.completionRate", $"{completionRate:P2}");
        Metrics.Record("video.fec5pct.recoverableFrames", $"{recoverableFrames}/{frameCount}");
        Metrics.Record("video.fec5pct.recoveredShards", receiver.Reassembler.RecoveredShards.ToString());
        Metrics.Record("video.fec5pct.actualLossRate", $"{actualLossRate:P2}");
    }

    // ------------------------------------------------------------------
    // Bounded window, aging, keyframe semantics
    // ------------------------------------------------------------------

    [Fact]
    public void Window_SlidesOutOldestIncompleteFrame_AndNeverExceedsMaxActive()
    {
        byte[] frame = MakeFrame(65536, 5);
        var packetizer = new VideoFecPacketizer();
        var receiver = new Receiver(maxActiveFrames: 3, maxAgeMs: 25.0);

        var shardsByFrame = new Dictionary<uint, List<CapturedShard>>();
        for (uint id = 100; id <= 103; id++)
            shardsByFrame[id] = Packetize(packetizer, id, VideoFrameFlags.None, id, frame);

        // Only the first shard of each frame arrives: frames stay incomplete in the window.
        Assert.True(receiver.Feed(shardsByFrame[100][0], 0));
        Assert.Equal(1, receiver.Reassembler.ActiveFrames);
        Assert.True(receiver.Feed(shardsByFrame[101][0], 1));
        Assert.True(receiver.Feed(shardsByFrame[102][0], 2));
        Assert.Equal(3, receiver.Reassembler.ActiveFrames);
        Assert.Empty(receiver.Drops);

        // Fourth frame slides the 3-frame window: the oldest incomplete frame (100) is abandoned immediately.
        Assert.True(receiver.Feed(shardsByFrame[103][0], 3));
        Assert.Equal(3, receiver.Reassembler.ActiveFrames);
        Assert.Single(receiver.Drops);
        Assert.Equal(100u, receiver.Drops[0].FrameId);
        Assert.True(receiver.Drops[0].NeedsKeyframe);
        Assert.Equal(1, receiver.Reassembler.DroppedFrames);
        Assert.Empty(receiver.Frames);

        // Remaining shards of the three newer frames arrive; they complete in order with no further drops.
        foreach (uint id in new uint[] { 101, 102, 103 })
        {
            for (int s = 1; s < shardsByFrame[id].Count; s++)
                Assert.True(receiver.Feed(shardsByFrame[id][s], 4));
        }
        Assert.Equal(new uint[] { 101, 102, 103 }, receiver.Frames.Select(f => f.FrameId).ToArray());
        Assert.Single(receiver.Drops);
        Assert.Equal(0, receiver.Reassembler.ActiveFrames);
        Assert.All(receiver.Frames, f => Assert.Equal(frame, f.Data));
    }

    [Fact]
    public void AgeRule_AbandonsIncompleteFrameOnlyAfter25ms()
    {
        byte[] frame = MakeFrame(65536, 6);
        var packetizer = new VideoFecPacketizer();
        var receiver = new Receiver(maxActiveFrames: 3, maxAgeMs: 25.0);
        List<CapturedShard> f200 = Packetize(packetizer, 200, VideoFrameFlags.None, 1, frame);
        List<CapturedShard> f201 = Packetize(packetizer, 201, VideoFrameFlags.None, 2, frame);
        List<CapturedShard> f202 = Packetize(packetizer, 202, VideoFrameFlags.None, 3, frame);

        Assert.True(receiver.Feed(f200[0], 0));
        // 24 ms later the old frame is still within the 25 ms age budget.
        Assert.True(receiver.Feed(f201[0], 24));
        Assert.Equal(2, receiver.Reassembler.ActiveFrames);
        Assert.Empty(receiver.Drops);

        // At 25 ms the 200 frame is over-age and is abandoned as soon as the newer frame 202 arrives.
        Assert.True(receiver.Feed(f202[0], 25));
        Assert.Single(receiver.Drops);
        Assert.Equal(200u, receiver.Drops[0].FrameId);
        Assert.True(receiver.Drops[0].NeedsKeyframe);
        Assert.Equal(2, receiver.Reassembler.ActiveFrames); // 201 and 202 remain (201 is only 1 ms old)

        // Frame 202 completes; 201 is older and incomplete, so it is abandoned when 202 completes.
        for (int s = 1; s < f202.Count; s++)
            Assert.True(receiver.Feed(f202[s], 30));
        Assert.Single(receiver.Frames);
        Assert.Equal(202u, receiver.Frames[0].FrameId);
        Assert.Equal(new uint[] { 200, 201 }, receiver.Drops.Select(d => d.FrameId).ToArray());
        Assert.All(receiver.Drops, d => Assert.True(d.NeedsKeyframe));
        Assert.Equal(0, receiver.Reassembler.ActiveFrames);
    }

    [Fact]
    public void MaxActiveFrames2_AndConstructorGuards()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new VideoFrameReassembler(1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VideoFrameReassembler(4));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VideoFrameReassembler(2, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VideoFrameReassembler(2, double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VideoFrameReassembler(2, 25, 100));

        byte[] frame = MakeFrame(4000, 8);
        var packetizer = new VideoFecPacketizer();
        var receiver = new Receiver(maxActiveFrames: 2);
        List<CapturedShard> f1 = Packetize(packetizer, 1, VideoFrameFlags.None, 0, frame);
        List<CapturedShard> f2 = Packetize(packetizer, 2, VideoFrameFlags.None, 0, frame);
        List<CapturedShard> f3 = Packetize(packetizer, 3, VideoFrameFlags.None, 0, frame);

        Assert.True(receiver.Feed(f1[0], 0));
        Assert.True(receiver.Feed(f2[0], 1));
        Assert.Equal(2, receiver.Reassembler.ActiveFrames);
        Assert.True(receiver.Feed(f3[0], 2));
        Assert.Equal(2, receiver.Reassembler.ActiveFrames);
        Assert.Single(receiver.Drops);
        Assert.Equal(1u, receiver.Drops[0].FrameId);
    }

    [Fact]
    public void OversizedFrame_IsRejectedByConfiguredLimit()
    {
        byte[] frame = MakeFrame(2000, 9);
        var packetizer = new VideoFecPacketizer();
        List<CapturedShard> shards = Packetize(packetizer, 1, VideoFrameFlags.None, 0, frame);
        var receiver = new Receiver(maxActiveFrames: 3, maxAgeMs: 25, maxFrameBytes: 1500);
        Assert.False(receiver.Feed(shards[0], 0));
        Assert.Equal(1, receiver.Reassembler.RejectedShards);
        Assert.Equal(0, receiver.Reassembler.ActiveFrames);
        Assert.Empty(receiver.Frames);
    }

    [Fact]
    public void CompletingFrame_AbandonsOlderIncomplete_AndSetsNeedsKeyframeCorrectly()
    {
        byte[] frame = MakeFrame(5000, 10);
        var packetizer = new VideoFecPacketizer();
        var receiver = new Receiver(maxActiveFrames: 3, maxAgeMs: 25);

        List<CapturedShard> f300 = Packetize(packetizer, 300, VideoFrameFlags.None, 300, frame);
        List<CapturedShard> f301 = Packetize(packetizer, 301, VideoFrameFlags.KeyFrame, 301, frame);
        Assert.True(receiver.Feed(f300[0], 10));
        foreach (CapturedShard shard in f301)
            Assert.True(receiver.Feed(shard, 12));

        Assert.Equal(new uint[] { 301 }, receiver.Frames.Select(f => f.FrameId).ToArray());
        // 301 is a keyframe that completed, so dropping the older P frame 300 does not need another IDR.
        Assert.Single(receiver.Drops);
        Assert.Equal(300u, receiver.Drops[0].FrameId);
        Assert.False(receiver.Drops[0].NeedsKeyframe);

        // A later delta frame dropped while the latest completed keyframe is older requires an IDR.
        List<CapturedShard> f302 = Packetize(packetizer, 302, VideoFrameFlags.None, 302, frame);
        List<CapturedShard> f303 = Packetize(packetizer, 303, VideoFrameFlags.None, 303, frame);
        Assert.True(receiver.Feed(f302[0], 20));
        foreach (CapturedShard shard in f303)
            Assert.True(receiver.Feed(shard, 22));

        Assert.Equal(new uint[] { 301, 303 }, receiver.Frames.Select(f => f.FrameId).ToArray());
        Assert.Equal(2, receiver.Drops.Count);
        Assert.Equal(302u, receiver.Drops[1].FrameId);
        Assert.True(receiver.Drops[1].NeedsKeyframe);

        // A newer keyframe completes while an older incomplete frame is still buffered: no IDR needed.
        List<CapturedShard> f304 = Packetize(packetizer, 304, VideoFrameFlags.KeyFrame, 304, frame);
        List<CapturedShard> f305 = Packetize(packetizer, 305, VideoFrameFlags.KeyFrame, 305, frame);
        Assert.True(receiver.Feed(f304[0], 30));
        foreach (CapturedShard shard in f305)
            Assert.True(receiver.Feed(shard, 32));
        Assert.Equal(new uint[] { 301, 303, 305 }, receiver.Frames.Select(f => f.FrameId).ToArray());
        Assert.Equal(3, receiver.Drops.Count);
        Assert.Equal(304u, receiver.Drops[2].FrameId);
        Assert.False(receiver.Drops[2].NeedsKeyframe);
        Assert.Equal(0, receiver.Reassembler.ActiveFrames);
    }

    [Fact]
    public void FrameId_WrapsAroundAcrossUintMaxValue()
    {
        byte[] frame = MakeFrame(2600, 12);
        var packetizer = new VideoFecPacketizer();
        var receiver = new Receiver();
        uint[] ids = { uint.MaxValue - 2, uint.MaxValue - 1, uint.MaxValue, 0, 1, 2 };
        foreach (uint id in ids)
        {
            foreach (CapturedShard shard in Packetize(packetizer, id, VideoFrameFlags.None, id, frame))
                Assert.True(receiver.Feed(shard, 0));
        }
        Assert.Equal(ids, receiver.Frames.Select(f => f.FrameId).ToArray());
        Assert.Empty(receiver.Drops);

        // A late shard from an already wrapped-out (completed) frame id is benignly ignored, while the next id is accepted.
        List<CapturedShard> stale = Packetize(packetizer, uint.MaxValue, VideoFrameFlags.None, 0, frame);
        Assert.True(receiver.Reassembler.AddShard(in stale[0].Header, stale[0].Data, 0));
        Assert.Equal(0, receiver.Reassembler.RejectedShards);
        foreach (CapturedShard shard in Packetize(packetizer, 3, VideoFrameFlags.None, 3, frame))
            Assert.True(receiver.Feed(shard, 0));
        Assert.Equal(3u, receiver.Frames[^1].FrameId);
        Assert.Empty(receiver.Drops);
    }

    // ------------------------------------------------------------------
    // Duplicates, inconsistency, malformed data, no backlog
    // ------------------------------------------------------------------

    [Fact]
    public void DuplicateShards_AreIgnored_AndFrameCompletesOnce()
    {
        byte[] frame = MakeFrame(5000, 20);
        var packetizer = new VideoFecPacketizer();
        List<CapturedShard> shards = Packetize(packetizer, 400, VideoFrameFlags.None, 0, frame);
        var receiver = new Receiver();
        foreach (CapturedShard shard in shards)
        {
            Assert.True(receiver.Feed(shard, 0));
            Assert.True(receiver.Feed(shard, 0)); // duplicate
        }
        Assert.Single(receiver.Frames);
        Assert.Equal(frame, receiver.Frames[0].Data);
        Assert.Equal(1, receiver.Reassembler.CompletedFrames);
        Assert.Equal(0, receiver.Reassembler.RecoveredShards);
    }

    [Fact]
    public void InconsistentShardMetadata_NonUniformLengths_CorruptParity_AndLateShards_AreRejected()
    {
        byte[] frame = MakeFrame(5000, 21);
        var packetizer = new VideoFecPacketizer();
        List<CapturedShard> shards = Packetize(packetizer, 400, VideoFrameFlags.None, 5, frame); // 5 data + 2 parity

        // 1) Metadata mismatches against an open slot are rejected.
        {
            var receiver = new Receiver();
            Assert.True(receiver.Feed(shards[0], 0));
            var wrongFrameBytes = new CapturedShard { Header = shards[1].Header with { OriginalFrameBytes = 5001 }, Data = shards[1].Data };
            var wrongFlags = new CapturedShard { Header = shards[1].Header with { Flags = VideoFrameFlags.KeyFrame }, Data = shards[1].Data };
            var wrongGroup = new CapturedShard { Header = shards[1].Header with { GroupSize = 3 }, Data = shards[1].Data }; // 5 data / group 3 => fec 2 still valid
            var wrongTimestamp = new CapturedShard { Header = shards[1].Header with { CodecTimestampUs = 6 }, Data = shards[1].Data };
            Assert.False(receiver.Feed(wrongFrameBytes, 0));
            Assert.False(receiver.Feed(wrongFlags, 0));
            Assert.False(receiver.Feed(wrongGroup, 0));
            Assert.False(receiver.Feed(wrongTimestamp, 0));
            Assert.Equal(1, receiver.Reassembler.ActiveFrames);
            Assert.Equal(4, receiver.Reassembler.RejectedShards);

            // Valid shards still complete the frame.
            for (int i = 1; i < shards.Count; i++)
                Assert.True(receiver.Feed(shards[i], 0));
            Assert.Single(receiver.Frames);
            Assert.Equal(frame, receiver.Frames[0].Data);
        }

        // 2) Non-uniform shard lengths (second shard shorter than the MTU) are rejected; the valid shard still completes later.
        {
            var receiver = new Receiver();
            Assert.True(receiver.Feed(shards[0], 0));
            var shortSecond = new CapturedShard { Header = shards[1].Header, Data = shards[1].Data.AsSpan(0, 1100).ToArray() };
            Assert.False(receiver.Feed(shortSecond, 0));
            Assert.Equal(1, receiver.Reassembler.RejectedShards);
            for (int i = 1; i < shards.Count; i++)
                Assert.True(receiver.Feed(shards[i], 0));
            Assert.Single(receiver.Frames);
            Assert.Equal(frame, receiver.Frames[0].Data);
        }

        // 3) Corrupt parity length table is rejected; a subsequent valid parity shard still recovers the lost data shard.
        {
            var receiver = new Receiver();
            for (int i = 0; i < shards.Count; i++)
            {
                if (i == 2) // lose data shard 2 (group 0)
                    continue;
                if (i == 5) // parity group 0 (dataCount=5)
                {
                    byte[] corrupt = (byte[])shards[i].Data.Clone();
                    // Keep the length within 1..maxLen (so structural checks pass) but contradict the uniform MTU layout.
                    BinaryPrimitives.WriteUInt16LittleEndian(corrupt.AsSpan(corrupt.Length - 8, 2), 1000);
                    var badParity = new CapturedShard { Header = shards[i].Header, Data = corrupt };
                    Assert.False(receiver.Feed(badParity, 0));
                    Assert.Equal(1, receiver.Reassembler.RejectedShards);
                }
                Assert.True(receiver.Feed(shards[i], 0));
            }
            Assert.Single(receiver.Frames);
            Assert.Equal(frame, receiver.Frames[0].Data);
            Assert.Equal(1, receiver.Reassembler.RecoveredShards);
        }

        // 4) Late shards for already completed frames are benignly ignored (e.g. trailing parity after the last data shard).
        {
            var receiver = new Receiver();
            foreach (CapturedShard shard in shards)
                Assert.True(receiver.Feed(shard, 0));
            Assert.Single(receiver.Frames);
            Assert.Equal(0, receiver.Reassembler.RejectedShards);
            Assert.True(receiver.Feed(shards[0], 1));          // late data shard
            Assert.True(receiver.Feed(shards[^1], 1));        // late parity shard
            Assert.Equal(0, receiver.Reassembler.RejectedShards);
            Assert.Single(receiver.Frames);
            Assert.Equal(0, receiver.Reassembler.ActiveFrames);
        }

        // 5) Batch-level rejection: parity arriving with two missing data shards is stored but cannot recover;
        //    when one of the two arrives, the remaining one is recovered immediately.
        {
            var receiver = new Receiver();
            // Drop data shards 0 and 1 (both in group 0). Parity group 0 arrives, then shard 0 arrives: shard 1 recoverable.
            Assert.True(receiver.Feed(shards[5], 0)); // parity group 0 while 0 & 1 missing
            Assert.True(receiver.Feed(shards[2], 0));
            Assert.True(receiver.Feed(shards[3], 0));
            Assert.True(receiver.Feed(shards[4], 0));
            Assert.Equal(0, receiver.Reassembler.RecoveredShards); // still missing 0 and 1
            Assert.True(receiver.Feed(shards[0], 0)); // now only shard 1 is missing -> recovered immediately
            Assert.Equal(1, receiver.Reassembler.RecoveredShards);
            foreach (CapturedShard shard in shards.Skip(6))
                Assert.True(receiver.Feed(shard, 0));
            Assert.Single(receiver.Frames);
            Assert.Equal(frame, receiver.Frames[0].Data);
            Assert.Equal(1, receiver.Reassembler.RecoveredShards);
        }
    }

    [Fact]
    public void InvalidHeaders_AndFuzzedShards_NeverThrowOrExceedWindow()
    {
        var receiver = new Receiver();
        byte[] data = MakeFrame(1200, 1);
        Assert.False(receiver.Reassembler.AddShard(default, data, 0));
        Assert.Equal(1, receiver.Reassembler.RejectedShards);

        var rng = new Random(314159);
        byte[] fuzzData = new byte[VideoShardCodec.MaxShardDataBytes];
        for (int i = 0; i < 2000; i++)
        {
            var header = new VideoShardHeader
            {
                FrameId = (uint)rng.Next(0, 50),
                Flags = (VideoFrameFlags)rng.Next(0, 32),
                DataShardCount = (byte)rng.Next(0, 20),
                FecShardCount = (byte)rng.Next(0, 20),
                ShardIndex = (byte)rng.Next(0, 40),
                GroupSize = (byte)rng.Next(0, 20),
                CodecTimestampUs = (uint)rng.Next(),
                OriginalFrameBytes = (uint)rng.Next(0, 30000),
            };
            int dataLength = rng.Next(0, 1300);
            rng.NextBytes(fuzzData.AsSpan(0, dataLength));
            try
            {
                receiver.Reassembler.AddShard(in header, fuzzData.AsSpan(0, dataLength), i);
            }
            catch (Exception ex)
            {
                Assert.Fail($"AddShard threw on fuzzed input: {ex}");
            }
            Assert.InRange(receiver.Reassembler.ActiveFrames, 0, receiver.Reassembler.MaxActiveFrames);
        }
    }

    [Fact]
    public void ReentrantAddShardFromCallback_IsRejected()
    {
        byte[] frame = MakeFrame(3000, 30);
        var packetizer = new VideoFecPacketizer();
        List<CapturedShard> shards = Packetize(packetizer, 1, VideoFrameFlags.KeyFrame, 0, frame);
        var reassembler = new VideoFrameReassembler();
        bool reentrantResult = true;
        int completed = 0;
        reassembler.OnFrameCompleted = f =>
        {
            completed++;
            Assert.Equal(frame, f.ToArray());
            // Any shard (here the next frame) attempted from inside the completion callback must be rejected.
            var nextHeader = shards[0].Header with { FrameId = 2 };
            reentrantResult = reassembler.AddShard(in nextHeader, shards[0].Data, 0);
        };
        foreach (CapturedShard shard in shards)
            Assert.True(reassembler.AddShard(in shard.Header, shard.Data, 0));
        Assert.Equal(1, completed);
        Assert.False(reentrantResult);
        Assert.Equal(1, reassembler.RejectedShards);
        Assert.Equal(0, reassembler.ActiveFrames);
    }

    [Fact]
    public void SteadyState_ManyFramesWithOneLossEach_NoBacklogAndNoSlotLeak()
    {
        const int frameCount = 300;
        byte[] frame = MakeFrame(4096, 40); // 4 data shards (1200,1200,1200,496) + 1 parity shard
        var packetizer = new VideoFecPacketizer();
        var receiver = new Receiver();
        for (uint id = 1; id <= frameCount; id++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0, 4), id);
            List<CapturedShard> shards = Packetize(packetizer, id, id % 15 == 0 ? VideoFrameFlags.KeyFrame : VideoFrameFlags.None, id * 10, frame);
            int drop = (int)(id % 4); // rotate the lost data shard
            for (int i = 0; i < shards.Count; i++)
            {
                if (i == drop)
                    continue;
                Assert.True(receiver.Feed(shards[i], id));
            }
            Assert.Equal(0, receiver.Reassembler.ActiveFrames);
        }
        Assert.Equal(frameCount, receiver.Frames.Count);
        Assert.Equal(frameCount, receiver.Reassembler.CompletedFrames);
        Assert.Equal(frameCount, receiver.Reassembler.RecoveredShards);
        Assert.Equal(0, receiver.Reassembler.DroppedFrames);
        Assert.Empty(receiver.Drops);
        for (int i = 0; i < frameCount; i++)
        {
            Assert.Equal((uint)(i + 1), receiver.Frames[i].FrameId);
            Assert.Equal((uint)(i + 1), BinaryPrimitives.ReadUInt32LittleEndian(receiver.Frames[i].Data.AsSpan(0, 4)));
            Assert.Equal(frame.Length, receiver.Frames[i].Length);
        }
    }

    // ------------------------------------------------------------------
    // WP-01-FIX: 20-byte header / 16-bit shard counters / 4 MB frames
    // ------------------------------------------------------------------

    [Fact]
    public void ProtocolLimits_AreSingleSourceOfTruth_AndHeaderValidationEnforces16BitBounds()
    {
        Assert.Equal(20, VideoShardHeader.Size);
        Assert.Equal(20, VideoShardCodec.HeaderSize);
        Assert.Equal(1380, VideoShardCodec.MaxShardDataBytes);
        Assert.Equal(1348, VideoShardCodec.MaxMtu);
        Assert.Equal(4 * 1024 * 1024, VideoShardCodec.MaxFrameBytes);
        Assert.Equal(4096, VideoShardCodec.MaxDataShards);
        Assert.Equal(2048, VideoShardCodec.MaxFecShards);
        Assert.Equal(6144, VideoShardCodec.MaxTotalShards);
        Assert.Equal(1200, new VideoFecPacketizer().Mtu);
        Assert.Equal(4 * 1024 * 1024, new VideoFecPacketizer().MaxFrameBytes);

        // A small-MTU packetizer reports its real shard-capacity limit rather than the old byte*Mtu bound.
        var small = new VideoFecPacketizer(mtu: 64, groupSize: 2);
        Assert.Equal(4096 * 64, small.MaxFrameBytes);
        Assert.True(small.MaxFrameBytes < VideoShardCodec.MaxFrameBytes);
        Assert.True(new VideoFecPacketizer(mtu: VideoShardCodec.MaxMtu, groupSize: 16).MaxFrameBytes == VideoShardCodec.MaxFrameBytes);

        // Valid maximum-size header (data=4096, fec=2048 at group 2, total=6144) with a 4 MB frame.
        var maxValid = new VideoShardHeader
        {
            FrameId = 1,
            Flags = VideoFrameFlags.KeyFrame,
            DataShardCount = 4096,
            FecShardCount = 2048,
            ShardIndex = 6143,
            GroupSize = 2,
            CodecTimestampUs = 42,
            OriginalFrameBytes = VideoShardCodec.MaxFrameBytes,
        };
        Assert.True(VideoShardCodec.ValidateHeader(maxValid with { Flags = maxValid.Flags | VideoFrameFlags.FecParity, ShardIndex = 5000 }, 100));
        Assert.True(VideoShardCodec.ValidateHeader(maxValid with { Flags = maxValid.Flags | VideoFrameFlags.FecParity }, 100));
        Assert.False(VideoShardCodec.ValidateHeader(maxValid with { ShardIndex = 6144 }, 100)); // ShardIndex beyond n+fec
        Assert.False(VideoShardCodec.ValidateHeader(maxValid with { ShardIndex = 6144, Flags = VideoFrameFlags.FecParity }, 100));
        Assert.False(VideoShardCodec.ValidateHeader(maxValid with { DataShardCount = 4097, FecShardCount = 2049, ShardIndex = 0 }, 100)); // data > MaxDataShards
        Assert.False(VideoShardCodec.ValidateHeader(maxValid with { DataShardCount = 4096, FecShardCount = 2049, ShardIndex = 0, GroupSize = 2 }, 100)); // fec > MaxFecShards
        Assert.False(VideoShardCodec.ValidateHeader(maxValid with { OriginalFrameBytes = VideoShardCodec.MaxFrameBytes + 1 }, 100)); // frame > 4 MB
        // 16-bit counters are required to express large-frame shard indices (> 255).
        var bigIndex = new VideoShardHeader
        {
            FrameId = 1,
            DataShardCount = 3496,
            FecShardCount = 874,
            ShardIndex = 3495,
            GroupSize = 4,
            OriginalFrameBytes = VideoShardCodec.MaxFrameBytes,
        };
        Assert.True(VideoShardCodec.ValidateHeader(in bigIndex, 1200));
        Assert.True(bigIndex.ShardIndex > byte.MaxValue);

        // Over-limit frame is rejected through ValidateHeader and the reassembler as well.
        byte[] over = new byte[4000];
        var reassembler = new VideoFrameReassembler();
        var overHeader = new VideoShardHeader
        {
            FrameId = 9,
            Flags = VideoFrameFlags.KeyFrame,
            DataShardCount = 3496,
            FecShardCount = 874,
            ShardIndex = 0,
            GroupSize = 4,
            CodecTimestampUs = 0,
            OriginalFrameBytes = VideoShardCodec.MaxFrameBytes + 1,
        };
        Assert.False(VideoShardCodec.ValidateHeader(in overHeader, 1200));
        Assert.False(reassembler.AddShard(in overHeader, new byte[1200], 0));
        Assert.Equal(1, reassembler.RejectedShards);
        Assert.Equal(0, reassembler.ActiveFrames);
        reassembler.Dispose();
    }

    [Fact]
    public void Packetizer_LargeFrames_UpTo4MB_AllHeadersValidWithoutIndexWrap_AndOverLimitRejected()
    {
        int[] sizes = { 244_800, 244_801, 350 * 1024, 1 * 1024 * 1024, 4 * 1024 * 1024 };
        var packetizer = new VideoFecPacketizer();
        byte[] wireBuffer = new byte[PacketCodec.MaxPayloadLength];
        var summary = new System.Text.StringBuilder();

        foreach (int size in sizes)
        {
            var frame = new byte[size];
            for (int i = 0; i < size; i += 4096)
                frame[i] = (byte)(i * 17 + 3);
            BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0, 4), (uint)size);

            int expectedData = packetizer.GetDataShardCount(size);
            int expectedFec = packetizer.GetFecShardCount(size);
            int expectedTotal = expectedData + expectedFec;
            Assert.True(expectedData <= VideoShardCodec.MaxDataShards);
            Assert.True(expectedFec <= VideoShardCodec.MaxFecShards);
            Assert.True(expectedTotal <= VideoShardCodec.MaxTotalShards);

            int emitted = 0;
            ushort maxShardIndex = 0;
            int lastDataIndex = -1;
            int lastParityIndex = -1;
            packetizer.EmitShards((uint)size, VideoFrameFlags.KeyFrame, 0x01020304, frame, (in VideoShardHeader h, ReadOnlySpan<byte> data) =>
            {
                // Every emitted header must validate structurally and fit the unified payload budget.
                Assert.True(VideoShardCodec.ValidateHeader(in h, data.Length), $"Invalid header at shard {emitted} for frame {size}.");
                Assert.Equal((ushort)expectedData, h.DataShardCount);
                Assert.Equal((ushort)expectedFec, h.FecShardCount);
                Assert.Equal((ushort)emitted, h.ShardIndex);
                Assert.Equal((uint)size, h.OriginalFrameBytes);
                Assert.Equal((byte)4, h.GroupSize);
                Assert.Equal(emitted >= expectedData, h.IsParity);
                Assert.InRange(data.Length, 1, h.IsParity ? VideoShardCodec.MaxShardDataBytes : packetizer.Mtu);
                int wireLength = VideoShardCodec.WritePacketPayload(wireBuffer, in h, data);
                Assert.True(wireLength <= PacketCodec.MaxPayloadLength);
                Assert.True(VideoShardCodec.TryRead(wireBuffer.AsSpan(0, wireLength), out VideoShardHeader parsed, out _));
                Assert.Equal(h, parsed);
                if (h.IsParity) lastParityIndex = h.ShardIndex; else lastDataIndex = h.ShardIndex;
                maxShardIndex = h.ShardIndex;
                emitted++;
            });

            Assert.Equal(expectedTotal, emitted);
            Assert.Equal((ushort)(expectedTotal - 1), maxShardIndex);
            Assert.Equal(expectedData - 1, lastDataIndex);
            Assert.Equal(expectedTotal - 1, lastParityIndex);
            if (expectedTotal - 1 > byte.MaxValue)
            {
                // Would wrap with the old byte ShardIndex field.
                Assert.True(maxShardIndex > byte.MaxValue, $"Frame {size} did not exercise >255 shard indices.");
            }
            summary.Append($"{size}B:data={expectedData},fec={expectedFec},total={expectedTotal};");
        }

        _output.WriteLine("Large-frame shardization: " + summary);
        Metrics.Record("video.largeFrame.shards", summary.ToString());

        // Over protocol limit (+1 byte) must be rejected by the packetizer.
        Assert.Equal(VideoShardCodec.MaxFrameBytes, packetizer.MaxFrameBytes);
        byte[] overLimit = new byte[packetizer.MaxFrameBytes + 1];
        var ex = Assert.Throws<ArgumentException>(() => packetizer.EmitShards(1, VideoFrameFlags.KeyFrame, 0, overLimit, (in VideoShardHeader _, ReadOnlySpan<byte> _) => { }));
        Assert.Contains("exceeds", ex.Message);
    }

    [Fact]
    public void Reassembler_1_5MBFrame_DropOneShardPerGroup_RecoversEveryByteExactly()
    {
        const int frameSize = 1536 * 1024; // 1.5 MB
        byte[] frame = MakeFrame(frameSize, 5150);
        var packetizer = new VideoFecPacketizer();
        int dataCount = packetizer.GetDataShardCount(frameSize);
        int fecCount = packetizer.GetFecShardCount(frameSize);
        Assert.True(dataCount > 1000);
        Assert.True(fecCount > 300);
        List<CapturedShard> shards = Packetize(packetizer, 0xC0FFEE, VideoFrameFlags.KeyFrame, 777, frame);
        Assert.Equal(dataCount + fecCount, shards.Count);

        var dropped = new HashSet<int>();
        for (int g = 0; g < fecCount; g++)
        {
            int start = g * 4;
            int k = Math.Min(4, dataCount - start);
            dropped.Add(start + (k - 1)); // one missing data shard in every group
        }

        var receiver = new Receiver();
        foreach (CapturedShard shard in shards)
        {
            Assert.True(VideoShardCodec.ValidateHeader(in shard.Header, shard.Data.Length));
            if (dropped.Contains(shard.Header.ShardIndex))
                continue;
            Assert.True(receiver.Feed(shard, 0));
        }

        Assert.Single(receiver.Frames);
        Assert.Equal(0xC0FFEEu, receiver.Frames[0].FrameId);
        Assert.Equal(frameSize, receiver.Frames[0].Length);
        Assert.Equal(frame, receiver.Frames[0].Data); // byte-exact
        Assert.Equal(dropped.Count, receiver.Reassembler.RecoveredShards);
        Assert.Equal(0, receiver.Reassembler.ActiveFrames);
        Assert.Equal(1, receiver.Reassembler.CompletedFrames);
        Assert.Equal(0, receiver.Reassembler.DroppedFrames);
        Assert.Empty(receiver.Drops);

        string summary = $"frameBytes={frameSize} dataShards={dataCount} fecShards={fecCount} droppedDataShards={dropped.Count} recoveredShards={receiver.Reassembler.RecoveredShards} lossRate={dropped.Count * 100.0 / (dataCount + fecCount):F2}% byteExact=true";
        _output.WriteLine("1.5 MB FEC recovery: " + summary);
        Metrics.Record("video.fec1_5mb", summary);
    }

    [Fact]
    public void CompleteAndEmit_WhenOnFrameDroppedThrows_ReleasesSlotBufferCountsOnce_AndNeverDoubleDropsOrLeaks()
    {
        byte[] frame = MakeFrame(5000, 99);
        var packetizer = new VideoFecPacketizer();
        List<CapturedShard> f300 = Packetize(packetizer, 300, VideoFrameFlags.None, 300, frame);
        List<CapturedShard> f301 = Packetize(packetizer, 301, VideoFrameFlags.KeyFrame, 301, frame);
        var reassembler = new VideoFrameReassembler(maxActiveFrames: 3, frameMaxAgeMs: 25.0);
        var drops = new List<(uint FrameId, bool NeedsKeyframe)>();
        int completed = 0;
        reassembler.OnFrameDropped = (id, needsKeyframe) =>
        {
            drops.Add((id, needsKeyframe));
            throw new InvalidOperationException("drop callback boom");
        };
        reassembler.OnFrameCompleted = _ => completed++;

        // Frame 300 is buffered incomplete in the window; frame 301 completes and must abandon 300.
        Assert.True(reassembler.AddShard(in f300[0].Header, f300[0].Data, 0));
        Assert.Equal(1, reassembler.ActiveFrames);
        int dataCount = packetizer.GetDataShardCount(frame.Length); // frame completes on the last data shard, before parity
        for (int i = 0; i < dataCount - 1; i++)
            Assert.True(reassembler.AddShard(in f301[i].Header, f301[i].Data, 5));
        Assert.Equal(2, reassembler.ActiveFrames); // two active slots: incomplete 300 and in-progress 301

        CapturedShard last = f301[dataCount - 1];
        var ex = Assert.Throws<InvalidOperationException>(() => reassembler.AddShard(in last.Header, last.Data, 10));
        Assert.Equal("drop callback boom", ex.Message);

        // The completed slot and the abandoned slot were both released before the callback threw.
        Assert.Equal(0, reassembler.ActiveFrames);
        Assert.Equal(1, reassembler.CompletedFrames);
        Assert.Equal(1, reassembler.DroppedFrames);
        Assert.Equal(new[] { (300u, false) }, drops); // newer keyframe 301 already completed -> no IDR needed
        Assert.Equal(0, completed); // OnFrameCompleted was not invoked because the drop callback threw

        // Re-feeding old/completed shards is benign late traffic and must not re-complete or re-drop.
        Assert.True(reassembler.AddShard(in f300[0].Header, f300[0].Data, 11));
        foreach (CapturedShard shard in f301)
            Assert.True(reassembler.AddShard(in shard.Header, shard.Data, 12));
        Assert.Equal(0, reassembler.ActiveFrames);
        Assert.Equal(1, reassembler.CompletedFrames);
        Assert.Equal(1, reassembler.DroppedFrames);
        Assert.Single(drops);
        Assert.Equal(0, completed);

        // The reassembler remains healthy: a newer frame completes and emits normally.
        reassembler.OnFrameDropped = null;
        List<CapturedShard> f302 = Packetize(packetizer, 302, VideoFrameFlags.None, 302, frame);
        foreach (CapturedShard shard in f302)
            Assert.True(reassembler.AddShard(in shard.Header, shard.Data, 20));
        Assert.Equal(0, reassembler.ActiveFrames);
        Assert.Equal(2, reassembler.CompletedFrames);
        Assert.Equal(1, completed);
        Assert.Equal(1, reassembler.DroppedFrames);
    }

    [Fact]
    public void ClearAndDispose_ReleaseAllActiveSlots_AndClearAllowsLowerFrameIdsAgain()
    {
        byte[] frame = MakeFrame(5000, 101);
        var packetizer = new VideoFecPacketizer();
        List<CapturedShard> f500 = Packetize(packetizer, 500, VideoFrameFlags.None, 500, frame);
        var reassembler = new VideoFrameReassembler();
        // Three incomplete active frames occupy all three slots (and hold pooled buffers).
        foreach (uint id in new uint[] { 500, 501, 502 })
        {
            VideoShardHeader slotHeader = f500[0].Header with { FrameId = id };
            Assert.True(reassembler.AddShard(in slotHeader, f500[0].Data, 0));
        }
        Assert.Equal(3, reassembler.ActiveFrames);

        reassembler.Clear();
        Assert.Equal(0, reassembler.ActiveFrames);
        Assert.False(reassembler.HasCompletedFrame);
        // After Clear a fresh stream starting at a lower FrameId is accepted and completes.
        List<CapturedShard> f1 = Packetize(packetizer, 1, VideoFrameFlags.KeyFrame, 1, frame);
        foreach (CapturedShard shard in f1)
            Assert.True(reassembler.AddShard(in shard.Header, shard.Data, 10));
        Assert.Equal(0, reassembler.ActiveFrames);
        Assert.Equal(1, reassembler.CompletedFrames);
        Assert.True(reassembler.HasCompletedFrame);

        // Dispose releases any active buffers and rejects subsequent shards.
        foreach (uint id in new uint[] { 600, 601, 602 })
        {
            VideoShardHeader slotHeader = f500[0].Header with { FrameId = id };
            Assert.True(reassembler.AddShard(in slotHeader, f500[0].Data, 20));
        }
        Assert.Equal(3, reassembler.ActiveFrames);
        reassembler.Dispose();
        reassembler.Dispose();
        Assert.Equal(0, reassembler.ActiveFrames);
        Assert.False(reassembler.AddShard(in f500[0].Header, f500[0].Data, 30));
    }
}
