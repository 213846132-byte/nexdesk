using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace NexDesk.WinBridge.Interop
{
    // Converts the endpoint mix to 24 or 48 kHz, mono, signed 16-bit little endian.
    internal sealed class LoopbackPcm
    {
        private readonly int OutputRate;
        private readonly byte[] chunk;
        private readonly MixFormat format;
        private readonly Action<byte[]> output;
        private int length;
        private int phase;
        private int count;
        private double sum;

        public LoopbackPcm(MixFormat format, Action<byte[]> output, int rate = 24_000)
        {
            OutputRate = rate;
            chunk = new byte[rate * 2 / 50];
            this.format = format;
            this.output = output;
        }

        public int BlockAlign => format.BlockAlign;

        public void Append(byte[] packet, int frames, bool silent)
        {
            for (int frame = 0; frame < frames; frame++)
            {
                double mono = silent ? 0 : ReadFrame(packet, frame * BlockAlign);
                sum += mono;
                count++;
                phase += OutputRate;
                if (phase < format.SampleRate) continue;

                double average = sum / count;
                do
                {
                    short sample = (short)Math.Clamp(Math.Round(average * 32768), short.MinValue, short.MaxValue);
                    BinaryPrimitives.WriteInt16LittleEndian(chunk.AsSpan(length), sample);
                    length += sizeof(short);
                    if (length == chunk.Length) Flush();
                    phase -= format.SampleRate;
                }
                while (phase >= format.SampleRate);
                count = 0;
                sum = 0;
            }
        }

        public void Flush()
        {
            if (length == 0) return;
            output(chunk.AsSpan(0, length).ToArray());
            length = 0;
        }

        public void Reset()
        {
            length = 0;
            phase = 0;
            count = 0;
            sum = 0;
        }

        private double ReadFrame(byte[] packet, int offset)
        {
            double mono = 0;
            for (int channel = 0; channel < format.Channels; channel++)
            {
                var bytes = packet.AsSpan(offset + channel * format.SampleBytes, format.SampleBytes);
                double sample = format.IsFloat
                    ? BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(bytes))
                    : format.SampleBytes switch
                    {
                        1 => (bytes[0] - 128) / 128.0,
                        2 => BinaryPrimitives.ReadInt16LittleEndian(bytes) / 32768.0,
                        3 => ((bytes[2] << 24) | (bytes[1] << 16) | (bytes[0] << 8)) / 2147483648.0,
                        _ => BinaryPrimitives.ReadInt32LittleEndian(bytes) / 2147483648.0,
                    };
                mono += double.IsFinite(sample) ? Math.Clamp(sample, -1, 1) : 0;
            }
            return mono / format.Channels;
        }

        internal readonly record struct MixFormat(int SampleRate, int Channels, int SampleBytes, int BlockAlign, bool IsFloat)
        {
            public static MixFormat FromWaveFormat(IntPtr wave)
            {
                int tag = (ushort)Marshal.ReadInt16(wave);
                int channels = (ushort)Marshal.ReadInt16(wave, 2);
                int rate = Marshal.ReadInt32(wave, 4);
                int blockAlign = (ushort)Marshal.ReadInt16(wave, 12);
                int bits = (ushort)Marshal.ReadInt16(wave, 14);
                if (tag == 0xfffe && (ushort)Marshal.ReadInt16(wave, 16) >= 22)
                {
                    var subFormat = Marshal.PtrToStructure<Guid>(IntPtr.Add(wave, 24));
                    tag = subFormat == new Guid("00000003-0000-0010-8000-00AA00389B71") ? 3
                        : subFormat == new Guid("00000001-0000-0010-8000-00AA00389B71") ? 1 : 0;
                }
                bool floating = tag == 3 && bits == 32;
                bool integer = tag == 1 && bits is 8 or 16 or 24 or 32;
                int sampleBytes = bits / 8;
                if ((!floating && !integer) || channels is < 1 or > 32 || rate is < 8_000 or > 384_000 ||
                    blockAlign != channels * sampleBytes)
                {
                    throw new NotSupportedException("Unsupported Windows playback mix format.");
                }
                return new MixFormat(rate, channels, sampleBytes, blockAlign, floating);
            }
        }
    }
}
