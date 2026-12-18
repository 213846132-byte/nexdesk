using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NexDesk.Stream.Core;
using Xunit;

namespace NexDesk.Stream.Tests;

public sealed class AudioJitterBufferTests
{
    private static AudioPacket Packet(uint seq, int payloadLength = 4)
    {
        var payload = new byte[payloadLength];
        for (int i = 0; i < payload.Length; i++)
            payload[i] = (byte)(seq + i);
        return new AudioPacket
        {
            AudioSeq = seq,
            Codec = AudioCodec.Opus,
            SampleRate = 48000,
            Channels = 2,
            FrameDurationMs = 10,
            Payload = payload,
        };
    }

    [Fact]
    public void AudioPacket_RoundTrips_AndMatchesWireLayout()
    {
        AudioPacket packet = Packet(0x11223344, 160);
        byte[] wire = AudioPacketCodec.Serialize(packet);

        Assert.Equal(11 + 160, wire.Length);
        Assert.Equal(packet.EncodedSize, wire.Length);
        Assert.Equal(0x11223344u, BitConverter.ToUInt32(wire, 0));
        Assert.Equal((byte)AudioCodec.Opus, wire[4]);
        Assert.Equal(48000u, BitConverter.ToUInt32(wire, 5));
        Assert.Equal(2, wire[9]);
        Assert.Equal(10, wire[10]);
        Assert.Equal(packet.Payload, wire.AsSpan(11, 160).ToArray());

        Assert.True(AudioPacketCodec.TryDeserialize(wire, out AudioPacket? decoded));
        Assert.NotNull(decoded);
        Assert.Equal(packet.AudioSeq, decoded!.AudioSeq);
        Assert.Equal(packet.Codec, decoded.Codec);
        Assert.Equal(packet.SampleRate, decoded.SampleRate);
        Assert.Equal(packet.Channels, decoded.Channels);
        Assert.Equal(packet.FrameDurationMs, decoded.FrameDurationMs);
        Assert.Equal(packet.Payload, decoded.Payload);

        // Maximum payload fills the 1400-byte Ch3 payload budget exactly.
        AudioPacket max = Packet(1, AudioPacket.MaxPayloadBytes);
        byte[] maxWire = AudioPacketCodec.Serialize(max);
        Assert.Equal(PacketCodec.MaxPayloadLength, maxWire.Length);
        Assert.True(AudioPacketCodec.TryDeserialize(maxWire, out AudioPacket? maxDecoded));
        Assert.Equal(max.Payload, maxDecoded!.Payload);

        AudioPacket oversize = Packet(1, AudioPacket.MaxPayloadBytes + 1);
        Assert.False(AudioPacketCodec.TrySerialize(oversize, new byte[2000], out _));
        Assert.Throws<ArgumentException>(() => AudioPacketCodec.Serialize(oversize));
        Assert.False(AudioPacketCodec.TryDeserialize(maxWire.Concat(new byte[] { 0 }).ToArray(), out _));

        // PCM16 mono low-rate frame also round-trips.
        var pcm = new AudioPacket { AudioSeq = 9, Codec = AudioCodec.Pcm16, SampleRate = 8000, Channels = 1, FrameDurationMs = 20, Payload = new byte[] { 1, 2, 3, 4 } };
        Assert.True(AudioPacketCodec.TryDeserialize(AudioPacketCodec.Serialize(pcm), out AudioPacket? pcmDecoded));
        Assert.Equal(AudioCodec.Pcm16, pcmDecoded!.Codec);
        Assert.Equal(8000u, pcmDecoded.SampleRate);
    }

    [Fact]
    public void AudioPacket_MalformedInputs_AreRejectedWithoutThrowing()
    {
        byte[] valid = AudioPacketCodec.Serialize(Packet(7, 32));
        // Audio payload length is implicit in the datagram length, so only a header shorter than 11 bytes is invalid.
        for (int cut = 0; cut < AudioPacket.HeaderSize; cut++)
            Assert.False(AudioPacketCodec.TryDeserialize(valid.AsSpan(0, cut), out _));
        Assert.False(AudioPacketCodec.TryDeserialize(ReadOnlySpan<byte>.Empty, out _));
        Assert.True(AudioPacketCodec.TryDeserialize(valid.AsSpan(0, AudioPacket.HeaderSize), out AudioPacket? emptyPayload));
        Assert.Empty(emptyPayload!.Payload);
        Assert.True(AudioPacketCodec.TryDeserialize(valid.AsSpan(0, 20), out AudioPacket? shortPayload));
        Assert.Equal(9, shortPayload!.Payload.Length);

        Assert.False(AudioPacketCodec.Validate(null));
        Assert.False(AudioPacketCodec.Validate(new AudioPacket { Codec = (AudioCodec)3, SampleRate = 48000, Channels = 2, FrameDurationMs = 10 }));
        Assert.False(AudioPacketCodec.Validate(new AudioPacket { Codec = AudioCodec.Opus, SampleRate = 7999, Channels = 2, FrameDurationMs = 10 }));
        Assert.False(AudioPacketCodec.Validate(new AudioPacket { Codec = AudioCodec.Opus, SampleRate = 48000, Channels = 0, FrameDurationMs = 10 }));
        Assert.False(AudioPacketCodec.Validate(new AudioPacket { Codec = AudioCodec.Opus, SampleRate = 48000, Channels = 9, FrameDurationMs = 10 }));
        Assert.False(AudioPacketCodec.Validate(new AudioPacket { Codec = AudioCodec.Opus, SampleRate = 48000, Channels = 2, FrameDurationMs = 0 }));
        Assert.False(AudioPacketCodec.Validate(new AudioPacket { Codec = AudioCodec.Opus, SampleRate = 48000, Channels = 2, FrameDurationMs = 10, Payload = null! }));

        // Field violations on the wire.
        byte[] badCodec = valid.ToArray();
        badCodec[4] = 3;
        Assert.False(AudioPacketCodec.TryDeserialize(badCodec, out _));
        byte[] badRate = valid.ToArray();
        BitConverter.TryWriteBytes(badRate.AsSpan(5, 4), 7999u);
        Assert.False(AudioPacketCodec.TryDeserialize(badRate, out _));
        byte[] badChannels = valid.ToArray();
        badChannels[9] = 0;
        Assert.False(AudioPacketCodec.TryDeserialize(badChannels, out _));
        byte[] badDuration = valid.ToArray();
        badDuration[10] = 0;
        Assert.False(AudioPacketCodec.TryDeserialize(badDuration, out _));

        // Random garbage never throws.
        var rng = new Random(2468);
        byte[] buffer = new byte[1500];
        for (int i = 0; i < 2000; i++)
        {
            int len = rng.Next(0, 1450);
            rng.NextBytes(buffer.AsSpan(0, len));
            if (len >= 11 && (i & 1) == 0)
            {
                buffer[4] &= 1;
                BitConverter.TryWriteBytes(buffer.AsSpan(5, 4), 48000u);
                buffer[9] = 2;
                buffer[10] = 10;
            }
            AudioPacketCodec.TryDeserialize(buffer.AsSpan(0, len), out _);
        }
    }

    [Fact]
    public void DefaultConfiguration_TargetsTwoFramesAndFourMax()
    {
        var buffer = new AudioJitterBuffer();
        Assert.Equal(2, buffer.TargetFrames);
        Assert.Equal(4, buffer.MaxBufferedFrames);
        Assert.Equal(8, buffer.RingCapacity);
        Assert.Equal(0, buffer.Count);
        Assert.False(buffer.IsPrebufferReady);

        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioJitterBuffer(0, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioJitterBuffer(17, 20));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioJitterBuffer(4, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioJitterBuffer(2, 33));
    }

    [Fact]
    public void JitterBuffer_ReordersOutOfOrderFrames()
    {
        var buffer = new AudioJitterBuffer();
        Assert.True(buffer.TryEnqueue(Packet(10)));
        Assert.False(buffer.IsPrebufferReady); // 1 of 2 target frames
        Assert.True(buffer.TryEnqueue(Packet(12)));
        Assert.True(buffer.IsPrebufferReady);  // 2 frames buffered
        Assert.True(buffer.TryEnqueue(Packet(11)));
        Assert.Equal(3, buffer.Count);

        Assert.True(buffer.TryDequeue(out AudioPacket? p));
        Assert.Equal(10u, p!.AudioSeq);
        Assert.True(buffer.TryDequeue(out p));
        Assert.Equal(11u, p!.AudioSeq);
        Assert.True(buffer.TryDequeue(out p));
        Assert.Equal(12u, p!.AudioSeq);
        Assert.False(buffer.TryDequeue(out p));
        Assert.Null(p);
        Assert.Equal(0, buffer.Count);
        Assert.Equal(13u, buffer.NextSequence);
        Assert.Equal(3, buffer.Dequeued);
        Assert.Equal(0, buffer.LateDropped + buffer.DuplicateDropped + buffer.OverflowDropped);
    }

    [Fact]
    public void JitterBuffer_DropsLateAndDuplicateFrames()
    {
        var buffer = new AudioJitterBuffer();
        Assert.True(buffer.TryEnqueue(Packet(10)));
        Assert.True(buffer.TryEnqueue(Packet(11)));
        Assert.True(buffer.TryDequeue(out AudioPacket? p));
        Assert.Equal(10u, p!.AudioSeq);

        Assert.False(buffer.TryEnqueue(Packet(10))); // already played -> late
        Assert.False(buffer.TryEnqueue(Packet(9)));  // older than cursor -> late
        Assert.Equal(2, buffer.LateDropped);
        Assert.False(buffer.TryEnqueue(Packet(11))); // duplicate of a buffered frame
        Assert.Equal(1, buffer.DuplicateDropped);
        Assert.Equal(1, buffer.Count);

        Assert.True(buffer.TryEnqueue(Packet(13)));
        Assert.True(buffer.TryEnqueue(Packet(12)));
        Assert.True(buffer.TryDequeue(out p));
        Assert.Equal(11u, p!.AudioSeq);
        Assert.True(buffer.TryDequeue(out p));
        Assert.Equal(12u, p!.AudioSeq);
        Assert.True(buffer.TryDequeue(out p));
        Assert.Equal(13u, p!.AudioSeq);
        Assert.False(buffer.TryEnqueue(Packet(11))); // now older than cursor -> late
        Assert.Equal(3, buffer.LateDropped);
    }

    [Fact]
    public void JitterBuffer_GapStallsDequeue_UntilSkipMissingIsCalled()
    {
        var buffer = new AudioJitterBuffer();
        Assert.True(buffer.TryEnqueue(Packet(10)));
        Assert.True(buffer.TryEnqueue(Packet(12)));
        Assert.True(buffer.TryDequeue(out AudioPacket? p));
        Assert.Equal(10u, p!.AudioSeq);

        // Frame 11 is missing: strict dequeue returns false and does not reorder 12 ahead of 11.
        Assert.False(buffer.TryDequeue(out p));
        Assert.Null(p);
        Assert.Equal(1, buffer.Count);
        Assert.Equal(11u, buffer.NextSequence);

        // Playback skips the gap; the cursor jumps to the oldest buffered frame (timestamps/counters are not touched by the adapter).
        Assert.True(buffer.SkipMissing());
        Assert.Equal(12u, buffer.NextSequence);
        Assert.False(buffer.SkipMissing()); // cursor already at oldest buffered frame

        Assert.True(buffer.TryDequeue(out p));
        Assert.Equal(12u, p!.AudioSeq);
        Assert.False(buffer.SkipMissing()); // empty
        Assert.False(buffer.TryDequeue(out _));

        // 11 arrives too late now and is dropped.
        Assert.False(buffer.TryEnqueue(Packet(11)));
        Assert.Equal(1, buffer.LateDropped);
    }

    [Fact]
    public void JitterBuffer_BoundsBacklog_ForwardFramesEvictOldest()
    {
        var buffer = new AudioJitterBuffer(targetFrames: 2, maxBufferedFrames: 4);
        for (uint seq = 100; seq <= 109; seq++)
        {
            Assert.True(buffer.TryEnqueue(Packet(seq)));
            Assert.InRange(buffer.Count, 1, 4);
        }

        // 10 frames pushed while none were played: the oldest 6 were evicted to keep latency bounded.
        Assert.Equal(4, buffer.Count);
        Assert.Equal(6, buffer.OverflowDropped);
        Assert.Equal(106u, buffer.NextSequence);

        var drained = new List<uint>();
        while (buffer.TryDequeue(out AudioPacket? p))
            drained.Add(p!.AudioSeq);
        Assert.Equal(new uint[] { 106, 107, 108, 109 }, drained);
        Assert.Equal(0, buffer.Count);
    }

    [Fact]
    public void JitterBuffer_BoundsBacklog_GapFillerEvictsNewest()
    {
        var buffer = new AudioJitterBuffer(targetFrames: 2, maxBufferedFrames: 4);
        // Cursor starts at 100 (buffered). 101 is still missing; three future frames fill the buffer.
        Assert.True(buffer.TryEnqueue(Packet(100)));
        Assert.True(buffer.TryEnqueue(Packet(102)));
        Assert.True(buffer.TryEnqueue(Packet(103)));
        Assert.True(buffer.TryEnqueue(Packet(104)));
        Assert.Equal(4, buffer.Count);

        // The gap filler 101 arrives while full: the newest frame (104) is evicted so the window stays contiguous.
        Assert.True(buffer.TryEnqueue(Packet(101)));
        Assert.Equal(4, buffer.Count);
        Assert.Equal(1, buffer.OverflowDropped);
        Assert.Equal(100u, buffer.NextSequence); // cursor was not advanced

        var drained = new List<uint>();
        while (buffer.TryDequeue(out AudioPacket? p))
            drained.Add(p!.AudioSeq);
        Assert.Equal(new uint[] { 100, 101, 102, 103 }, drained);
        Assert.Equal(0, buffer.Count);
    }

    [Fact]
    public void JitterBuffer_FarAheadJump_EvictsStaleFrames()
    {
        var buffer = new AudioJitterBuffer(targetFrames: 2, maxBufferedFrames: 4);
        Assert.True(buffer.TryEnqueue(Packet(10)));
        Assert.True(buffer.TryEnqueue(Packet(11)));
        Assert.True(buffer.TryEnqueue(Packet(12)));

        // 1000 is far beyond the ring span (ring size 8): stale frames are discarded and the cursor jumps.
        Assert.True(buffer.TryEnqueue(Packet(1000)));
        Assert.Equal(3, buffer.OverflowDropped);
        Assert.Equal(1, buffer.Count);
        Assert.Equal(1000u, buffer.NextSequence);

        Assert.True(buffer.TryDequeue(out AudioPacket? p));
        Assert.Equal(1000u, p!.AudioSeq);
        Assert.False(buffer.TryDequeue(out _));

        // Old frames are now late.
        Assert.False(buffer.TryEnqueue(Packet(13)));
        Assert.Equal(1, buffer.LateDropped);
        Assert.True(buffer.TryEnqueue(Packet(1001)));
        Assert.Equal(1, buffer.Count);
        Assert.True(buffer.TryDequeue(out p));
        Assert.Equal(1001u, p!.AudioSeq);
        Assert.False(buffer.TryDequeue(out _));
    }

    [Fact]
    public void JitterBuffer_HandlesSequenceWrapAround()
    {
        var buffer = new AudioJitterBuffer();
        uint[] seqs = { uint.MaxValue - 2, uint.MaxValue - 1, uint.MaxValue, 0, 1, 2 };
        foreach (uint seq in seqs.Take(4))
            Assert.True(buffer.TryEnqueue(Packet(seq)));

        var drained = new List<uint>();
        while (buffer.TryDequeue(out AudioPacket? item))
            drained.Add(item!.AudioSeq);
        Assert.Equal(new uint[] { uint.MaxValue - 2, uint.MaxValue - 1, uint.MaxValue, 0 }, drained);
        Assert.Equal(1u, buffer.NextSequence);

        Assert.True(buffer.TryEnqueue(Packet(1)));
        Assert.True(buffer.TryEnqueue(Packet(2)));
        Assert.False(buffer.TryEnqueue(Packet(0))); // already played across the wrap
        Assert.True(buffer.TryDequeue(out AudioPacket? p));
        Assert.Equal(1u, p!.AudioSeq);
        Assert.True(buffer.TryDequeue(out p));
        Assert.Equal(2u, p!.AudioSeq);
        Assert.Equal(1, buffer.LateDropped);
    }

    [Fact]
    public void JitterBuffer_ClearResetsCursorAndSlots_KeepsCounters()
    {
        var buffer = new AudioJitterBuffer();
        Assert.True(buffer.TryEnqueue(Packet(50)));
        Assert.True(buffer.TryEnqueue(Packet(51)));
        Assert.False(buffer.TryEnqueue(Packet(50))); // duplicate
        buffer.Clear();
        Assert.Equal(0, buffer.Count);
        Assert.False(buffer.HasNextExpected);
        Assert.False(buffer.TryDequeue(out _));
        Assert.Equal(1, buffer.DuplicateDropped);

        // A fresh stream after Clear establishes a new cursor.
        Assert.True(buffer.TryEnqueue(Packet(5)));
        Assert.True(buffer.TryDequeue(out AudioPacket? p));
        Assert.Equal(5u, p!.AudioSeq);
    }

    [Fact]
    public async Task JitterBuffer_ConcurrentProducerConsumer_StaysBoundedAndInOrder()
    {
        var buffer = new AudioJitterBuffer(targetFrames: 2, maxBufferedFrames: 4);
        const int total = 6000;
        var produced = new List<uint>(total);
        Task producer = Task.Run(() =>
        {
            for (uint seq = 0; seq < total; seq++)
            {
                Assert.True(buffer.TryEnqueue(Packet(seq, payloadLength: 2)));
                produced.Add(seq);
                if ((seq & 255) == 0)
                    Thread.Yield();
            }
        });

        var consumed = new List<uint>(total);
        int maxObservedCount = 0;
        while (!producer.IsCompleted || buffer.Count > 0)
        {
            if (buffer.TryDequeue(out AudioPacket? p))
            {
                consumed.Add(p!.AudioSeq);
            }
            else
            {
                if (buffer.SkipMissing())
                    continue;
                Thread.Yield();
            }
            int count = buffer.Count;
            if (count > maxObservedCount)
                maxObservedCount = count;
        }
        await producer.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(producer.IsCompletedSuccessfully);
        Assert.InRange(maxObservedCount, 1, 4);
        Assert.Equal(total, produced.Count);
        Assert.True(consumed.Count > 0);
        for (int i = 1; i < consumed.Count; i++)
            Assert.True(consumed[i] > consumed[i - 1], "Consumed sequences must be strictly increasing.");
        Assert.Equal((long)total, buffer.Enqueued);
        Assert.Equal(consumed.Count, buffer.Dequeued);
        Assert.Equal(total, consumed.Count + buffer.OverflowDropped);
        Assert.Equal(0, buffer.LateDropped);
        Assert.Equal(0, buffer.DuplicateDropped);
        Assert.Equal(0, buffer.Count);
    }

    [Fact]
    public void AudioPacketCodec_TryParse_IsZeroAllocation_AndMatchesDeserializeValidation()
    {
        AudioPacket packet = Packet(0xCAFEBABE, 320);
        byte[] wire = AudioPacketCodec.Serialize(packet);
        for (int i = 0; i < 100; i++)
            Assert.True(AudioPacketCodec.TryParse(wire, out AudioPacketView _)); // warm up
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool ok = true;
        for (int i = 0; i < 1000; i++)
        {
            if (!AudioPacketCodec.TryParse(wire, out AudioPacketView view) || view.AudioSeq != packet.AudioSeq || view.EncodedSize != wire.Length)
                ok = false;
        }
        long after = GC.GetAllocatedBytesForCurrentThread();
        Assert.True(ok);
        Assert.Equal(0, after - before);

        Assert.True(AudioPacketCodec.TryParse(wire, out AudioPacketView parsed));
        Assert.Equal(packet.AudioSeq, parsed.AudioSeq);
        Assert.Equal(packet.Codec, parsed.Codec);
        Assert.Equal(packet.SampleRate, parsed.SampleRate);
        Assert.Equal(packet.Channels, parsed.Channels);
        Assert.Equal(packet.FrameDurationMs, parsed.FrameDurationMs);
        Assert.Equal(packet.Payload, parsed.Payload.ToArray());

        // Malformed wire input rejected identically by TryParse and TryDeserialize.
        Assert.False(AudioPacketCodec.TryParse(ReadOnlySpan<byte>.Empty, out _));
        byte[] badCodec = wire.ToArray(); badCodec[4] = 3;
        Assert.False(AudioPacketCodec.TryParse(badCodec, out _));
        byte[] badRate = wire.ToArray(); BitConverter.TryWriteBytes(badRate.AsSpan(5, 4), 7999u);
        Assert.False(AudioPacketCodec.TryParse(badRate, out _));
        byte[] badChannels = wire.ToArray(); badChannels[9] = 9;
        Assert.False(AudioPacketCodec.TryParse(badChannels, out _));
        byte[] badDuration = wire.ToArray(); badDuration[10] = 0;
        Assert.False(AudioPacketCodec.TryParse(badDuration, out _));
        byte[] oversize = new byte[AudioPacket.HeaderSize + AudioPacket.MaxPayloadBytes + 1];
        Assert.False(AudioPacketCodec.TryParse(oversize, out _));
    }

    [Fact]
    public void TryEnqueue_ValidatesPacket_AndResetClearsCursorSlotsAndCounters()
    {
        var buffer = new AudioJitterBuffer();
        // Invalid constructed packets are rejected at the TryEnqueue entry and change nothing.
        Assert.False(buffer.TryEnqueue(new AudioPacket { AudioSeq = 1, Codec = (AudioCodec)9, SampleRate = 48000, Channels = 2, FrameDurationMs = 10, Payload = new byte[4] }));
        Assert.False(buffer.TryEnqueue(new AudioPacket { AudioSeq = 2, Codec = AudioCodec.Opus, SampleRate = 100, Channels = 2, FrameDurationMs = 10, Payload = new byte[4] }));
        Assert.False(buffer.TryEnqueue(new AudioPacket { AudioSeq = 3, Codec = AudioCodec.Opus, SampleRate = 48000, Channels = 9, FrameDurationMs = 10, Payload = new byte[4] }));
        Assert.False(buffer.TryEnqueue(new AudioPacket { AudioSeq = 4, Codec = AudioCodec.Opus, SampleRate = 48000, Channels = 2, FrameDurationMs = 0, Payload = new byte[4] }));
        Assert.False(buffer.TryEnqueue(new AudioPacket { AudioSeq = 5, Codec = AudioCodec.Opus, SampleRate = 48000, Channels = 2, FrameDurationMs = 10, Payload = new byte[AudioPacket.MaxPayloadBytes + 1] }));
        Assert.Equal(0, buffer.Count);
        Assert.False(buffer.HasNextExpected);
        Assert.Equal(0, buffer.Enqueued);
        Assert.Throws<ArgumentNullException>(() => buffer.TryEnqueue(null!));

        // Populate frames and counters, then Reset clears everything including the cursor.
        Assert.True(buffer.TryEnqueue(Packet(50)));
        Assert.True(buffer.TryEnqueue(Packet(51)));
        Assert.False(buffer.TryEnqueue(Packet(50))); // duplicate counter
        Assert.True(buffer.TryDequeue(out AudioPacket? p));
        Assert.Equal(50u, p!.AudioSeq);
        buffer.Reset();
        Assert.Equal(0, buffer.Count);
        Assert.False(buffer.HasNextExpected);
        Assert.False(buffer.IsPrebufferReady);
        Assert.False(buffer.TryDequeue(out _));
        Assert.Equal(0, buffer.Enqueued);
        Assert.Equal(0, buffer.Dequeued);
        Assert.Equal(0, buffer.LateDropped);
        Assert.Equal(0, buffer.OverflowDropped);
        Assert.Equal(0, buffer.DuplicateDropped);

        // A fresh stream after Reset can start from any sequence (including one lower than before).
        Assert.True(buffer.TryEnqueue(Packet(5)));
        Assert.True(buffer.TryDequeue(out p));
        Assert.Equal(5u, p!.AudioSeq);
        Assert.Equal(1, buffer.Enqueued);
        Assert.Equal(1, buffer.Dequeued);
    }
}
