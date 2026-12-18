using System;
using System.Buffers.Binary;

namespace NexDesk.Stream.Core;

/// <summary>
/// Zero-allocation block IMA-ADPCM (4-bit) codec for interleaved signed 16-bit little-endian PCM.
/// <para>
/// Layout: every channel is an independent block stored back-to-back:
/// <code>
/// 0  int16  initial predictor (exact sample 0 of the block)
/// 2  byte   initial step index (0..88)
/// 3  byte   reserved (0)
/// 4..      4-bit nibbles for samples 1..N-1, two per byte, low nibble first
/// </code>
/// A 48 kHz stereo 10 ms frame (480 samples/channel, 1920 PCM bytes) encodes to
/// 2 * (4 + 240) = 488 bytes (~3.93:1, ~390 kbps). All hot-path entry points are span-based and
/// allocation-free (static lookup tables only).
/// </para>
/// </summary>
public static class ImaAdpcmCodec
{
    public const int DefaultSampleRate = 48000;
    public const int DefaultChannels = 2;
    public const int DefaultFrameDurationMs = 10;
    public const int DefaultSamplesPerChannel = 480; // 10 ms @ 48 kHz
    public const int DefaultEncodedBytes = 488; // 2 channels * (4 header + 240 nibble bytes)
    public const int BlockHeaderBytes = 4;
    public const int MinStepIndex = 0;
    public const int MaxStepIndex = 88;
    public const int MaxChannels = 8;
    public const int MaxSamplesPerChannel = 65534;

    private static readonly int[] IndexTable =
    {
        -1, -1, -1, -1, 2, 4, 6, 8,
        -1, -1, -1, -1, 2, 4, 6, 8,
    };

    private static readonly int[] StepTable =
    {
        7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31,
        34, 37, 41, 45, 50, 55, 60, 66, 73, 80, 88, 97, 107, 118, 130, 143,
        157, 173, 190, 209, 230, 253, 279, 307, 337, 371, 408, 449, 494, 544, 598, 658,
        724, 796, 876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066, 2272, 2499, 2749, 3024,
        3327, 3660, 4026, 4428, 4871, 5358, 5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899,
        15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767,
    };

    private static bool IsValidShape(int samplesPerChannel, int channels)
        => channels >= 1 && channels <= MaxChannels
           && samplesPerChannel >= 2
           && samplesPerChannel <= MaxSamplesPerChannel
           && (samplesPerChannel & 1) == 0;

    /// <summary>Encoded byte count for a block frame: per channel 4 header bytes + N/2 nibble bytes.</summary>
    public static int GetEncodedByteCount(int samplesPerChannel, int channels)
    {
        if (!IsValidShape(samplesPerChannel, channels))
            throw new ArgumentOutOfRangeException(nameof(samplesPerChannel), "samplesPerChannel must be an even value in [2, 65534] and channels in [1, 8].");
        return channels * (BlockHeaderBytes + (samplesPerChannel >> 1));
    }

    /// <summary>
    /// Returns the exact decoded PCM16 byte count for an encoded buffer, or -1 when the encoded
    /// length is truncated/not divisible by <paramref name="channels"/> (safe for untrusted input).
    /// </summary>
    public static int GetPcm16ByteCount(int encodedByteCount, int channels)
    {
        if (channels < 1 || channels > MaxChannels || encodedByteCount <= 0 || encodedByteCount % channels != 0)
            return -1;
        int blockBytes = encodedByteCount / channels;
        if (blockBytes < BlockHeaderBytes + 1)
            return -1;
        int samplesPerChannel = (blockBytes - BlockHeaderBytes) * 2;
        if (samplesPerChannel < 2 || samplesPerChannel > MaxSamplesPerChannel)
            return -1;
        long pcmBytes = (long)samplesPerChannel * channels * 2;
        if (pcmBytes > int.MaxValue)
            return -1;
        return (int)pcmBytes;
    }

    /// <summary>
    /// Encodes interleaved PCM16 into a block IMA-ADPCM frame. Returns false (without throwing)
    /// for invalid shape, truncated PCM or too-small destination. Allocation-free.
    /// </summary>
    public static bool TryEncode(
        ReadOnlySpan<byte> pcm16,
        Span<byte> destination,
        int channels,
        int samplesPerChannel,
        out int bytesWritten)
    {
        bytesWritten = 0;
        if (!IsValidShape(samplesPerChannel, channels))
            return false;
        long requiredPcm = (long)samplesPerChannel * channels * 2;
        if (pcm16.Length < requiredPcm)
            return false;
        int nibbleBytesPerChannel = samplesPerChannel >> 1;
        int blockBytes = BlockHeaderBytes + nibbleBytesPerChannel;
        int encodedSize = channels * blockBytes;
        if (destination.Length < encodedSize)
            return false;

        int stride = channels * 2;
        for (int channel = 0; channel < channels; channel++)
        {
            int blockOffset = channel * blockBytes;
            int firstOffset = channel * 2;
            int firstSample = BinaryPrimitives.ReadInt16LittleEndian(pcm16.Slice(firstOffset, 2));

            // Pick an initial step index near the mean absolute sample delta so the ADPCM quantizer
            // starts in its linear range immediately (no ramp-up transient at the start of a block).
            long absDeltaSum = 0;
            int prev = firstSample;
            for (int sampleIndex = 1; sampleIndex < samplesPerChannel; sampleIndex++)
            {
                int current = BinaryPrimitives.ReadInt16LittleEndian(pcm16.Slice(firstOffset + sampleIndex * stride, 2));
                absDeltaSum += Math.Abs(current - prev);
                prev = current;
            }
            int averageDelta = (int)(absDeltaSum / (samplesPerChannel - 1));
            int index = SelectInitialStepIndex(averageDelta);

            destination[blockOffset] = (byte)(firstSample & 0xFF);
            destination[blockOffset + 1] = (byte)((firstSample >> 8) & 0xFF);
            destination[blockOffset + 2] = (byte)index;
            destination[blockOffset + 3] = 0;

            int predictor = firstSample;
            int nibbleOffset = blockOffset + BlockHeaderBytes;
            for (int sampleIndex = 1; sampleIndex < samplesPerChannel; sampleIndex++)
            {
                int sample = BinaryPrimitives.ReadInt16LittleEndian(pcm16.Slice(firstOffset + sampleIndex * stride, 2));
                int code = EncodeSample(sample, ref predictor, ref index);
                int nibbleIndex = sampleIndex - 1;
                if ((nibbleIndex & 1) == 0)
                {
                    // Low nibble first; the assignment clears the high nibble for the next code.
                    destination[nibbleOffset + (nibbleIndex >> 1)] = (byte)code;
                }
                else
                {
                    destination[nibbleOffset + (nibbleIndex >> 1)] |= (byte)(code << 4);
                }
            }
        }

        bytesWritten = encodedSize;
        return true;
    }

    /// <summary>Encodes interleaved PCM16 into a block IMA-ADPCM frame; throws on invalid input.</summary>
    public static int Encode(ReadOnlySpan<byte> pcm16, Span<byte> destination, int channels, int samplesPerChannel)
    {
        if (!TryEncode(pcm16, destination, channels, samplesPerChannel, out int written))
            throw new ArgumentException("PCM16 input, shape or destination buffer is invalid for IMA-ADPCM encoding.");
        return written;
    }

    /// <summary>
    /// Decodes a block IMA-ADPCM frame into interleaved PCM16. Truncated, odd-length (relative to
    /// channels) or oversized input and too-small destinations return false without throwing.
    /// Allocation-free.
    /// </summary>
    public static bool TryDecode(
        ReadOnlySpan<byte> encoded,
        Span<byte> pcm16Destination,
        int channels,
        out int samplesPerChannel,
        out int pcmBytesWritten)
    {
        samplesPerChannel = 0;
        pcmBytesWritten = 0;
        if (channels < 1 || channels > MaxChannels || encoded.Length <= 0 || encoded.Length % channels != 0)
            return false;
        int blockBytes = encoded.Length / channels;
        if (blockBytes < BlockHeaderBytes + 1)
            return false;
        int samples = (blockBytes - BlockHeaderBytes) * 2;
        if (samples < 2 || samples > MaxSamplesPerChannel)
            return false;
        long pcmBytes = (long)samples * channels * 2;
        if (pcmBytes > int.MaxValue || pcm16Destination.Length < (int)pcmBytes)
            return false;

        int stride = channels * 2;
        for (int channel = 0; channel < channels; channel++)
        {
            int blockOffset = channel * blockBytes;
            int firstOffset = channel * 2;
            int predictor = (short)(encoded[blockOffset] | (encoded[blockOffset + 1] << 8));
            int index = encoded[blockOffset + 2];
            if (index > MaxStepIndex)
                index = MaxStepIndex;
            BinaryPrimitives.WriteInt16LittleEndian(pcm16Destination.Slice(firstOffset, 2), (short)predictor);

            int nibbleOffset = blockOffset + BlockHeaderBytes;
            for (int sampleIndex = 1; sampleIndex < samples; sampleIndex++)
            {
                int nibbleIndex = sampleIndex - 1;
                byte packed = encoded[nibbleOffset + (nibbleIndex >> 1)];
                int code = (nibbleIndex & 1) == 0 ? (packed & 0x0F) : (packed >> 4);
                int sample = DecodeSample(code, ref predictor, ref index);
                BinaryPrimitives.WriteInt16LittleEndian(
                    pcm16Destination.Slice(firstOffset + sampleIndex * stride, 2),
                    (short)sample);
            }
        }

        samplesPerChannel = samples;
        pcmBytesWritten = (int)pcmBytes;
        return true;
    }

    /// <summary>Decodes a block IMA-ADPCM frame into interleaved PCM16; throws on invalid input.</summary>
    public static int Decode(ReadOnlySpan<byte> encoded, Span<byte> pcm16Destination, int channels, out int samplesPerChannel)
    {
        if (!TryDecode(encoded, pcm16Destination, channels, out samplesPerChannel, out int pcmBytes))
            throw new ArgumentException("Encoded IMA-ADPCM input, shape or destination buffer is invalid.");
        return pcmBytes;
    }

    private static int SelectInitialStepIndex(int averageAbsDelta)
    {
        if (averageAbsDelta <= StepTable[0])
            return 0;
        int bestIndex = MaxStepIndex;
        int bestDistance = int.MaxValue;
        for (int i = 0; i <= MaxStepIndex; i++)
        {
            int distance = Math.Abs(StepTable[i] - averageAbsDelta);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                bestIndex = i;
            }
        }
        return bestIndex;
    }

    private static int EncodeSample(int sample, ref int predictor, ref int index)
    {
        int step = StepTable[index];
        int diff = sample - predictor;
        int code = 0;
        if (diff < 0)
        {
            code = 8;
            diff = -diff;
        }

        int delta = step >> 3;
        if (diff >= step)
        {
            delta += step;
            diff -= step;
            code |= 4;
        }
        step >>= 1;
        if (diff >= step)
        {
            delta += step;
            diff -= step;
            code |= 2;
        }
        step >>= 1;
        if (diff >= step)
        {
            delta += step;
            code |= 1;
        }

        if ((code & 8) != 0)
        {
            predictor -= delta;
            if (predictor < short.MinValue)
                predictor = short.MinValue;
        }
        else
        {
            predictor += delta;
            if (predictor > short.MaxValue)
                predictor = short.MaxValue;
        }
        index += IndexTable[code & 7];
        if (index < MinStepIndex)
            index = MinStepIndex;
        else if (index > MaxStepIndex)
            index = MaxStepIndex;
        return code;
    }

    private static int DecodeSample(int code, ref int predictor, ref int index)
    {
        int step = StepTable[index];
        int diff = step >> 3;
        if ((code & 4) != 0)
            diff += step;
        if ((code & 2) != 0)
            diff += step >> 1;
        if ((code & 1) != 0)
            diff += step >> 2;

        if ((code & 8) != 0)
        {
            predictor -= diff;
            if (predictor < short.MinValue)
                predictor = short.MinValue;
        }
        else
        {
            predictor += diff;
            if (predictor > short.MaxValue)
                predictor = short.MaxValue;
        }
        index += IndexTable[code & 7];
        if (index < MinStepIndex)
            index = MinStepIndex;
        else if (index > MaxStepIndex)
            index = MaxStepIndex;
        return predictor;
    }
}
