using System;
using System.Buffers.Binary;
using System.Globalization;
using NexDesk.Stream.Core;
using Xunit;
using Xunit.Abstractions;

namespace NexDesk.Stream.Tests;

public sealed class ImaAdpcmCodecTests
{
    private const int SampleRate = 48000;
    private const int FrameSamples = 480; // 10 ms @ 48 kHz
    private const int Amplitude = 12000;
    private readonly ITestOutputHelper _output;

    public ImaAdpcmCodecTests(ITestOutputHelper output) => _output = output;

    private static byte[] MakeStereoFrame(int samplesPerChannel, double leftHz, double rightHz, int amplitude, long firstSampleIndex)
    {
        var pcm = new byte[samplesPerChannel * 2 * sizeof(short)];
        double twoPi = Math.PI * 2.0;
        for (int i = 0; i < samplesPerChannel; i++)
        {
            double t = (firstSampleIndex + i) / (double)SampleRate;
            short left = (short)Math.Round(amplitude * Math.Sin(twoPi * leftHz * t));
            short right = (short)Math.Round(amplitude * Math.Sin(twoPi * rightHz * t));
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 4, 2), left);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 4 + 2, 2), right);
        }
        return pcm;
    }

    [Fact]
    public void ProtocolConstants_AdvertiseImaAdpcmAndAudioCapabilityBits()
    {
        Assert.Equal(0, (byte)AudioCodec.Pcm16);
        Assert.Equal(1, (byte)AudioCodec.Opus);
        Assert.Equal(2, (byte)AudioCodec.ImaAdpcm);
        Assert.Equal(488, ImaAdpcmCodec.DefaultEncodedBytes);
        Assert.Equal(488, ImaAdpcmCodec.GetEncodedByteCount(FrameSamples, 2));
        Assert.Equal(1920, ImaAdpcmCodec.GetPcm16ByteCount(488, 2));
        Assert.Equal(-1, ImaAdpcmCodec.GetPcm16ByteCount(487, 2));
        Assert.Equal(1u << 14, AudioCapabilities.Pcm16);
        Assert.Equal(1u << 15, AudioCapabilities.ImaAdpcm);
        Assert.True(AudioPacketCodec.IsSupportedCodec(AudioCodec.ImaAdpcm));
        Assert.False(AudioPacketCodec.IsSupportedCodec((AudioCodec)3));

        var valid = new AudioPacket
        {
            AudioSeq = 7,
            Codec = AudioCodec.ImaAdpcm,
            SampleRate = 48000,
            Channels = 2,
            FrameDurationMs = 10,
            Payload = new byte[488],
        };
        Assert.True(AudioPacketCodec.Validate(valid));
        valid = new AudioPacket
        {
            AudioSeq = 7,
            Codec = (AudioCodec)3,
            SampleRate = 48000,
            Channels = 2,
            FrameDurationMs = 10,
            Payload = new byte[4],
        };
        Assert.False(AudioPacketCodec.Validate(valid));
    }

    [Fact]
    public void Stereo48k_440HzLeft_880HzRight_10msFrames_CompressFourToOne_WithHighSnr()
    {
        const int frames = 50; // 500 ms
        var pcm = new byte[FrameSamples * 2 * sizeof(short)];
        var encoded = new byte[ImaAdpcmCodec.DefaultEncodedBytes];
        var decoded = new byte[pcm.Length];

        double signalLeft = 0, errorLeft = 0, signalRight = 0, errorRight = 0;
        int totalEncodedBytes = 0;
        long encodedTicks = 0, decodedTicks = 0;

        for (int frame = 0; frame < frames; frame++)
        {
            byte[] source = MakeStereoFrame(FrameSamples, 440.0, 880.0, Amplitude, (long)frame * FrameSamples);
            Buffer.BlockCopy(source, 0, pcm, 0, pcm.Length);

            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            Assert.True(ImaAdpcmCodec.TryEncode(pcm, encoded, 2, FrameSamples, out int encodedBytes));
            long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
            Assert.True(ImaAdpcmCodec.TryDecode(encoded, decoded, 2, out int samplesPerChannel, out int pcmBytes));
            long t2 = System.Diagnostics.Stopwatch.GetTimestamp();
            encodedTicks += t1 - t0;
            decodedTicks += t2 - t1;

            Assert.Equal(488, encodedBytes);
            Assert.Equal(FrameSamples, samplesPerChannel);
            Assert.Equal(pcm.Length, pcmBytes);
            totalEncodedBytes += encodedBytes;

            for (int i = 0; i < FrameSamples; i++)
            {
                int sL = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i * 4, 2));
                int dL = BinaryPrimitives.ReadInt16LittleEndian(decoded.AsSpan(i * 4, 2));
                int sR = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i * 4 + 2, 2));
                int dR = BinaryPrimitives.ReadInt16LittleEndian(decoded.AsSpan(i * 4 + 2, 2));
                signalLeft += (double)sL * sL;
                errorLeft += (double)(dL - sL) * (dL - sL);
                signalRight += (double)sR * sR;
                errorRight += (double)(dR - sR) * (dR - sR);
            }
        }

        double snrLeft = 10.0 * Math.Log10(signalLeft / errorLeft);
        double snrRight = 10.0 * Math.Log10(signalRight / errorRight);
        double rawPcmBytes = (double)frames * FrameSamples * 2 * sizeof(short);
        double compressionRatio = rawPcmBytes / totalEncodedBytes;
        double bitrateKbps = totalEncodedBytes * 8.0 / (frames * 10.0 / 1000.0) / 1000.0;
        double encodeUs = encodedTicks * 1_000_000.0 / System.Diagnostics.Stopwatch.Frequency / frames;
        double decodeUs = decodedTicks * 1_000_000.0 / System.Diagnostics.Stopwatch.Frequency / frames;

        _output.WriteLine(
            $"IMA-ADPCM 48k stereo 10ms: encoded={totalEncodedBytes / frames} B/frame, ratio={compressionRatio:F3}:1, bitrate={bitrateKbps:F1} kbps, " +
            $"SNR L={snrLeft:F2} dB R={snrRight:F2} dB, encode={encodeUs:F1} us/frame, decode={decodeUs:F1} us/frame");
        Metrics.Record("audio.imaAdpcm.encodedBytesPerFrame", (totalEncodedBytes / frames).ToString(CultureInfo.InvariantCulture));
        Metrics.Record("audio.imaAdpcm.compressionRatio", compressionRatio.ToString("F3", CultureInfo.InvariantCulture));
        Metrics.Record("audio.imaAdpcm.bitrateKbps", bitrateKbps.ToString("F1", CultureInfo.InvariantCulture));
        Metrics.Record("audio.imaAdpcm.snrLeftDb", snrLeft.ToString("F2", CultureInfo.InvariantCulture));
        Metrics.Record("audio.imaAdpcm.snrRightDb", snrRight.ToString("F2", CultureInfo.InvariantCulture));
        Metrics.Record("audio.imaAdpcm.encodeUsPerFrame", encodeUs.ToString("F1", CultureInfo.InvariantCulture));
        Metrics.Record("audio.imaAdpcm.decodeUsPerFrame", decodeUs.ToString("F1", CultureInfo.InvariantCulture));

        // ~4:1 compression (488 B vs 1920 B) -> ~390 kbps, SNR comfortably above the 28 dB gate.
        Assert.Equal(488, totalEncodedBytes / frames);
        Assert.InRange(compressionRatio, 3.90, 4.0);
        Assert.InRange(bitrateKbps, 385.0, 395.0);
        Assert.True(snrLeft > 28.0, $"Left channel SNR {snrLeft:F2} dB must exceed 28 dB.");
        Assert.True(snrRight > 28.0, $"Right channel SNR {snrRight:F2} dB must exceed 28 dB.");
    }

    [Fact]
    public void Mono_And_Silence_RoundTrip()
    {
        const int monoFrames = 240; // 5 ms @ 48 kHz
        var pcm = new byte[monoFrames * 2];
        double twoPi = Math.PI * 2.0;
        for (int i = 0; i < monoFrames; i++)
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2, 2), (short)Math.Round(Amplitude * Math.Sin(twoPi * 440.0 * i / SampleRate)));

        int expectedEncoded = ImaAdpcmCodec.GetEncodedByteCount(monoFrames, 1);
        Assert.Equal(4 + monoFrames / 2, expectedEncoded);
        var encoded = new byte[expectedEncoded];
        var decoded = new byte[pcm.Length];
        Assert.Equal(expectedEncoded, ImaAdpcmCodec.Encode(pcm, encoded, 1, monoFrames));
        Assert.Equal(pcm.Length, ImaAdpcmCodec.Decode(encoded, decoded, 1, out int decodedSamples));
        Assert.Equal(monoFrames, decodedSamples);

        double signal = 0, error = 0;
        for (int i = 0; i < monoFrames; i++)
        {
            int s = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i * 2, 2));
            int d = BinaryPrimitives.ReadInt16LittleEndian(decoded.AsSpan(i * 2, 2));
            signal += (double)s * s;
            error += (double)(d - s) * (d - s);
        }
        Assert.True(10.0 * Math.Log10(signal / error) > 28.0);

        // Digital silence stays exactly silent.
        var silentPcm = new byte[FrameSamples * 2 * 2];
        var silentEncoded = new byte[ImaAdpcmCodec.DefaultEncodedBytes];
        var silentDecoded = new byte[silentPcm.Length];
        Assert.True(ImaAdpcmCodec.TryEncode(silentPcm, silentEncoded, 2, FrameSamples, out int silentBytes));
        Assert.Equal(488, silentBytes);
        Assert.True(ImaAdpcmCodec.TryDecode(silentEncoded, silentDecoded, 2, out _, out int silentPcmBytes));
        Assert.Equal(silentPcm.Length, silentPcmBytes);
        for (int i = 0; i < silentDecoded.Length; i++)
            Assert.Equal(0, silentDecoded[i]);
    }

    [Fact]
    public void Boundary_TruncatedOddAndInvalidShapes_AreRejectedSafely()
    {
        var pcm = MakeStereoFrame(FrameSamples, 440.0, 880.0, Amplitude, 0);
        var encoded = new byte[ImaAdpcmCodec.DefaultEncodedBytes];
        Assert.True(ImaAdpcmCodec.TryEncode(pcm, encoded, 2, FrameSamples, out _));
        var decoded = new byte[pcm.Length];

        // Truncated / odd-length / non-channel-divisible encoded buffers never throw and return false.
        // 10 bytes = 2 channels * (4 header + 1 nibble) is the minimal valid block (2 samples/channel).
        for (int cut = 0; cut < 10; cut++)
            Assert.False(ImaAdpcmCodec.TryDecode(encoded.AsSpan(0, cut), decoded, 2, out _, out _));
        Assert.True(ImaAdpcmCodec.TryDecode(encoded.AsSpan(0, 10), decoded, 2, out int minimalSamples, out int minimalPcmBytes));
        Assert.Equal(2, minimalSamples);
        Assert.Equal(2 * 2 * 2, minimalPcmBytes);
        Assert.False(ImaAdpcmCodec.TryDecode(ReadOnlySpan<byte>.Empty, decoded, 2, out _, out _));
        Assert.False(ImaAdpcmCodec.TryDecode(encoded.AsSpan(0, encoded.Length - 1), decoded, 2, out _, out _));
        Assert.False(ImaAdpcmCodec.TryDecode(encoded.AsSpan(0, 488), decoded, 3, out _, out _)); // 488 % 3 != 0
        Assert.False(ImaAdpcmCodec.TryDecode(new byte[8], decoded, 2, out _, out _)); // block < 5 bytes
        Assert.False(ImaAdpcmCodec.TryDecode(encoded, decoded.AsSpan(0, decoded.Length - 1), 2, out _, out _));
        Assert.Throws<ArgumentException>(() => ImaAdpcmCodec.Decode(encoded.AsSpan(0, 3), decoded, 2, out _));
        Assert.Equal(-1, ImaAdpcmCodec.GetPcm16ByteCount(0, 2));
        Assert.Equal(-1, ImaAdpcmCodec.GetPcm16ByteCount(8, 2));
        Assert.Equal(-1, ImaAdpcmCodec.GetPcm16ByteCount(488, 0));
        Assert.Equal(-1, ImaAdpcmCodec.GetPcm16ByteCount(488, 9));

        // Corrupted step index bytes must be clamped safely instead of throwing or overflowing.
        var corrupted = (byte[])encoded.Clone();
        foreach (int block in new[] { 0, 244 })
            corrupted[block + 2] = 255;
        Assert.True(ImaAdpcmCodec.TryDecode(corrupted, decoded, 2, out int samples, out int bytes));
        Assert.Equal(FrameSamples, samples);
        Assert.Equal(pcm.Length, bytes);

        // Invalid encode shapes / truncated PCM / tiny destination all return false.
        Assert.False(ImaAdpcmCodec.TryEncode(pcm, encoded, 2, FrameSamples - 1, out _)); // odd samples
        Assert.False(ImaAdpcmCodec.TryEncode(pcm, encoded, 2, 0, out _));
        Assert.False(ImaAdpcmCodec.TryEncode(pcm, encoded, 0, FrameSamples, out _));
        Assert.False(ImaAdpcmCodec.TryEncode(pcm, encoded, 9, FrameSamples, out _));
        Assert.False(ImaAdpcmCodec.TryEncode(pcm.AsSpan(0, pcm.Length - 1), encoded, 2, FrameSamples, out _));
        Assert.False(ImaAdpcmCodec.TryEncode(pcm, encoded.AsSpan(0, encoded.Length - 1), 2, FrameSamples, out _));
        Assert.Throws<ArgumentException>(() => ImaAdpcmCodec.Encode(pcm, encoded.AsSpan(0, 10), 2, FrameSamples));
    }

    [Fact]
    public void HotPath_EncodeDecodeAndWireParse_AreZeroAllocation()
    {
        var pcm = MakeStereoFrame(FrameSamples, 440.0, 880.0, Amplitude, 0);
        var encoded = new byte[ImaAdpcmCodec.DefaultEncodedBytes];
        var decoded = new byte[pcm.Length];
        var wire = new byte[PacketCodec.MaxPayloadLength];

        for (int i = 0; i < 64; i++)
        {
            ImaAdpcmCodec.TryEncode(pcm, encoded, 2, FrameSamples, out _);
            ImaAdpcmCodec.TryDecode(encoded, decoded, 2, out _, out _);
            AudioPacketCodec.TryWrite(wire, (uint)i, AudioCodec.ImaAdpcm, 48000, 2, 10, encoded, out int len);
            AudioPacketCodec.TryParse(wire.AsSpan(0, len), out AudioPacketView _);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        bool ok = true;
        for (int i = 0; i < 500; i++)
        {
            if (!ImaAdpcmCodec.TryEncode(pcm, encoded, 2, FrameSamples, out int encodedBytes) || encodedBytes != 488)
                ok = false;
            if (!ImaAdpcmCodec.TryDecode(encoded, decoded, 2, out int samples, out int pcmBytes) || samples != FrameSamples || pcmBytes != pcm.Length)
                ok = false;
            if (!AudioPacketCodec.TryWrite(wire, (uint)i, AudioCodec.ImaAdpcm, 48000, 2, 10, encoded, out int wireLength) || wireLength != 499)
                ok = false;
            if (!AudioPacketCodec.TryParse(wire.AsSpan(0, 499), out AudioPacketView view) || view.Codec != AudioCodec.ImaAdpcm || view.EncodedSize != 499)
                ok = false;
        }
        long after = GC.GetAllocatedBytesForCurrentThread();
        Assert.True(ok);
        Assert.Equal(0, after - before);
    }

    [Fact]
    public void AudioPacketCodec_ImaAdpcm_RoundTrips_AndTryWriteMatchesSerialize()
    {
        var pcm = MakeStereoFrame(FrameSamples, 440.0, 880.0, Amplitude, 0);
        var payload = new byte[ImaAdpcmCodec.DefaultEncodedBytes];
        Assert.True(ImaAdpcmCodec.TryEncode(pcm, payload, 2, FrameSamples, out int payloadLength));
        var packet = new AudioPacket
        {
            AudioSeq = 0x12345678,
            Codec = AudioCodec.ImaAdpcm,
            SampleRate = 48000,
            Channels = 2,
            FrameDurationMs = 10,
            Payload = payload,
        };
        byte[] serialized = AudioPacketCodec.Serialize(packet);
        Assert.Equal(AudioPacket.HeaderSize + payloadLength, serialized.Length);

        var direct = new byte[PacketCodec.MaxPayloadLength];
        Assert.True(AudioPacketCodec.TryWrite(direct, packet.AudioSeq, packet.Codec, packet.SampleRate, packet.Channels, packet.FrameDurationMs, payload, out int written));
        Assert.Equal(serialized.Length, written);
        Assert.Equal(serialized, direct.AsSpan(0, written).ToArray());

        Assert.True(AudioPacketCodec.TryDeserialize(serialized, out AudioPacket? decoded));
        Assert.Equal(AudioCodec.ImaAdpcm, decoded!.Codec);
        Assert.Equal(48000u, decoded.SampleRate);
        Assert.Equal(2, decoded.Channels);
        Assert.Equal(10, decoded.FrameDurationMs);
        Assert.Equal(payload, decoded.Payload);
        Assert.True(AudioPacketCodec.TryParse(serialized, out AudioPacketView view));
        Assert.Equal(AudioCodec.ImaAdpcm, view.Codec);
        Assert.Equal(488, view.Payload.Length);

        // Oversize payload / invalid fields are rejected without throwing.
        Assert.False(AudioPacketCodec.TryWrite(direct, 1, AudioCodec.ImaAdpcm, 48000, 2, 10, new byte[AudioPacket.MaxPayloadBytes + 1], out _));
        Assert.False(AudioPacketCodec.TryWrite(direct.AsSpan(0, 10), 1, AudioCodec.ImaAdpcm, 48000, 2, 10, payload, out _));
        Assert.False(AudioPacketCodec.TryWrite(direct, 1, (AudioCodec)3, 48000, 2, 10, payload, out _));
    }
}
