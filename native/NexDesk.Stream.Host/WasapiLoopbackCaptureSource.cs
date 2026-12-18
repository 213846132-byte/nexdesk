using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Threading;
using NexDesk.Stream.Core;

namespace NexDesk.Stream.Host;

/// <summary>
/// Pure Win32 WASAPI loopback capture source (no external native DLLs). Opens the default render
/// endpoint in shared loopback mode, converts the endpoint mix format (32-bit float / 16-bit PCM /
/// 24-bit / 32-bit PCM, any sample rate and channel count) to 48 kHz stereo signed 16-bit PCM in
/// real time and emits exact fixed-duration frames: 5 ms raw PCM16 (960 bytes) or 10 ms IMA-ADPCM
/// (488 bytes). Handles silence packets, endpoint invalidation (<c>AUDCLNT_E_DEVICE_INVALIDATED</c>)
/// and default output device switches by rebuilding the capture session without crashing the host.
/// </summary>
public sealed class WasapiLoopbackCaptureSource : IAudioCaptureSource
{
    private const int Render = 0;
    private const int Multimedia = 1;
    private const uint Loopback = 0x00020000;
    private const uint NoPersist = 0x00080000;
    private const uint Silent = 0x2;
    private const uint Discontinuity = 0x1;
    private const uint ClassContextAll = 23;
    private const int OutputSampleRate = 48000;
    private const int OutputChannels = 2;

    private const int MixPollIntervalMs = 2;
    private const int RebuildBackoffMs = 250;

    private readonly AudioCodec _codec;
    private readonly int _frameDurationMs;
    private readonly int _frameSamplesPerChannel;
    private readonly short[] _pcmFrame;
    private readonly byte[] _encodedFrame;

    // Capture-thread-only conversion state.
    private byte[] _mixScratch = Array.Empty<byte>();
    private int _frameFillSamples;
    private bool _hasPrev;
    private float _prevLeft;
    private float _prevRight;
    private double _resampleT;

    private readonly object _gate = new object();
    private CancellationTokenSource? _cts;
    private Thread? _thread;
    private bool _disposed;
    private long _sessionsStarted;
    private long _framesEmitted;

    public WasapiLoopbackCaptureSource(AudioCodec codec = AudioCodec.Pcm16)
    {
        if (codec != AudioCodec.Pcm16 && codec != AudioCodec.ImaAdpcm)
            throw new ArgumentOutOfRangeException(nameof(codec), "WASAPI loopback audio supports Pcm16 or ImaAdpcm.");

        _codec = codec;
        if (codec == AudioCodec.ImaAdpcm)
        {
            _frameSamplesPerChannel = ImaAdpcmCodec.DefaultSamplesPerChannel; // 480 = 10 ms
            _frameDurationMs = ImaAdpcmCodec.DefaultFrameDurationMs;
            _encodedFrame = new byte[ImaAdpcmCodec.DefaultEncodedBytes];
        }
        else
        {
            _frameSamplesPerChannel = OutputSampleRate / 1000 * 5; // 240 = 5 ms
            _frameDurationMs = 5;
            _encodedFrame = Array.Empty<byte>();
        }
        _pcmFrame = new short[_frameSamplesPerChannel * OutputChannels];
    }

    public AudioFrameCapturedHandler? AudioFrameCaptured { get; set; }
    public AudioCodec Codec => _codec;
    public uint SampleRate => OutputSampleRate;
    public byte Channels => OutputChannels;
    public uint FrameDurationMs => (uint)_frameDurationMs;
    public int FrameSamplesPerChannel => _frameSamplesPerChannel;

    public bool IsRunning
    {
        get { lock (_gate) return _thread is not null; }
    }

    /// <summary>Number of loopback sessions opened (initial open + automatic rebuilds after device changes).</summary>
    public long SessionsStarted => Interlocked.Read(ref _sessionsStarted);
    public long FramesEmitted => Interlocked.Read(ref _framesEmitted);

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(WasapiLoopbackCaptureSource));
            if (_thread is not null)
                return;

            Interlocked.Exchange(ref _framesEmitted, 0);
            var cts = new CancellationTokenSource();
            _cts = cts;
            _thread = new Thread(() => CaptureThreadLoop(cts.Token))
            {
                IsBackground = true,
                Name = "NexDesk.Stream.WasapiLoopback",
            };
            _thread.Start();
        }
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        Thread? thread;
        lock (_gate)
        {
            cts = _cts;
            thread = _thread;
            _cts = null;
            _thread = null;
        }
        if (cts is null && thread is null)
            return;
        try
        {
            cts?.Cancel();
        }
        catch
        {
            // Ignore cancellation failures during teardown.
        }
        if (thread is not null && thread != Thread.CurrentThread)
        {
            try
            {
                thread.Join(2000);
            }
            catch
            {
                // Ignore join failures during teardown.
            }
        }
        cts?.Dispose();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        Stop();
        AudioFrameCaptured = null;
    }

    // ---------------------------------------------------------------------
    // Capture thread / device session lifecycle
    // ---------------------------------------------------------------------

    private void CaptureThreadLoop(CancellationToken token)
    {
        int hr = CoInitializeEx(IntPtr.Zero, 0); // COINIT_MULTITHREADED; tolerate RPC_E_CHANGED_MODE
        try
        {
            while (!token.IsCancellationRequested)
            {
                RunCaptureSession(token);
                if (token.IsCancellationRequested)
                    break;
                // The endpoint was invalidated (unplugged, default output switched) or failed to open:
                // retry with backoff so the host never crashes and recovers automatically.
                if (token.WaitHandle.WaitOne(RebuildBackoffMs))
                    break;
            }
        }
        finally
        {
            if (hr >= 0)
                CoUninitialize();
        }
    }

    private void RunCaptureSession(CancellationToken token)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? client = null;
        ICaptureClient? capture = null;
        IntPtr format = IntPtr.Zero;
        bool started = false;
        try
        {
            enumerator = (IMMDeviceEnumerator)new MmDeviceEnumeratorComObject();
            enumerator.GetDefaultAudioEndpoint(Render, Multimedia, out device);
            Guid clientIid = typeof(IAudioClient).GUID;
            device.Activate(ref clientIid, ClassContextAll, IntPtr.Zero, out object clientObject);
            client = (IAudioClient)clientObject;

            client.GetMixFormat(out format);
            var mix = MixFormat.FromWaveFormat(format);
            // Shared-mode loopback on the default playback endpoint. Polling works on drivers that
            // do not support loopback event notifications.
            client.Initialize(0, Loopback | NoPersist, 1_000_000, 0, format, IntPtr.Zero);
            Guid captureIid = typeof(ICaptureClient).GUID;
            client.GetService(ref captureIid, out object captureObject);
            capture = (ICaptureClient)captureObject;

            ResetMixerState();
            client.Start();
            started = true;
            Interlocked.Increment(ref _sessionsStarted);

            while (!token.IsCancellationRequested)
            {
                capture.GetNextPacketSize(out uint available);
                if (available == 0)
                {
                    if (token.WaitHandle.WaitOne(MixPollIntervalMs))
                        break;
                    continue;
                }

                capture.GetBuffer(out IntPtr samples, out uint frames, out uint flags, out _, out _);
                try
                {
                    if ((flags & Discontinuity) != 0)
                        ResetResampler();
                    if (frames != 0)
                    {
                        bool silent = (flags & Silent) != 0 || samples == IntPtr.Zero;
                        ProcessMixFrames(samples, (int)frames, silent, in mix);
                    }
                }
                finally
                {
                    capture.ReleaseBuffer(frames);
                }
            }
        }
        catch (COMException)
        {
            // AUDCLNT_E_DEVICE_INVALIDATED / endpoint removed / stream error: rebuild on next loop.
        }
        catch (Exception)
        {
            // Conversion/device errors must never terminate the host; retry after backoff.
        }
        finally
        {
            if (started)
            {
                try
                {
                    client!.Stop();
                }
                catch
                {
                    // The endpoint can be unplugged while stopping.
                }
            }
            if (format != IntPtr.Zero)
                Marshal.FreeCoTaskMem(format);
            if (capture != null)
                Marshal.ReleaseComObject(capture);
            if (client != null)
                Marshal.ReleaseComObject(client);
            if (device != null)
                Marshal.ReleaseComObject(device);
            if (enumerator != null)
                Marshal.ReleaseComObject(enumerator);
        }
    }

    // ---------------------------------------------------------------------
    // Mix format -> 48 kHz stereo PCM16 -> fixed frames
    // ---------------------------------------------------------------------

    private void ResetMixerState()
    {
        _frameFillSamples = 0;
        ResetResampler();
    }

    private void ResetResampler()
    {
        _hasPrev = false;
        _prevLeft = 0f;
        _prevRight = 0f;
        _resampleT = 0.0;
    }

    private void ProcessMixFrames(IntPtr data, int frames, bool silent, in MixFormat mix)
    {
        int bytes = checked(frames * mix.BlockAlign);
        if (!silent)
        {
            if (_mixScratch.Length < bytes)
                _mixScratch = new byte[bytes];
            Marshal.Copy(data, _mixScratch, 0, bytes);
        }

        double step = (double)mix.SampleRate / OutputSampleRate;
        for (int i = 0; i < frames; i++)
        {
            ReadFrameStereo(mix, i, silent, out float currentLeft, out float currentRight);
            if (!_hasPrev)
            {
                _prevLeft = currentLeft;
                _prevRight = currentRight;
                _hasPrev = true;
                _resampleT = 0.0;
                continue;
            }

            while (_resampleT < 1.0)
            {
                float frac = (float)_resampleT;
                float outLeft = _prevLeft + (currentLeft - _prevLeft) * frac;
                float outRight = _prevRight + (currentRight - _prevRight) * frac;
                AppendOutputFrame(outLeft, outRight);
                _resampleT += step;
            }
            _resampleT -= 1.0;
            _prevLeft = currentLeft;
            _prevRight = currentRight;
        }
    }

    private void ReadFrameStereo(in MixFormat mix, int frameIndex, bool silent, out float left, out float right)
    {
        if (silent)
        {
            left = 0f;
            right = 0f;
            return;
        }

        int frameOffset = frameIndex * mix.BlockAlign;
        if (mix.Channels == 1)
        {
            float mono = ReadChannelSample(mix, frameOffset);
            left = mono;
            right = mono;
            return;
        }
        if (mix.Channels == 2)
        {
            left = ReadChannelSample(mix, frameOffset);
            right = ReadChannelSample(mix, frameOffset + mix.SampleBytes);
            return;
        }
        // Multichannel mix (5.1 / 7.1 / spatial): front left and front right are channels 0 and 1
        // in the standard Windows channel mask order.
        left = ReadChannelSample(mix, frameOffset);
        right = ReadChannelSample(mix, frameOffset + mix.SampleBytes);
    }

    private float ReadChannelSample(in MixFormat mix, int offset)
    {
        ReadOnlySpan<byte> sample = _mixScratch.AsSpan(offset, mix.SampleBytes);
        double value;
        if (mix.IsFloat)
        {
            value = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(sample));
            if (!double.IsFinite(value))
                return 0f;
        }
        else
        {
            value = mix.SampleBytes switch
            {
                1 => (sample[0] - 128) / 128.0,
                2 => BinaryPrimitives.ReadInt16LittleEndian(sample) / 32768.0,
                3 => ((sample[2] << 24) | (sample[1] << 16) | (sample[0] << 8)) / 2147483648.0,
                _ => BinaryPrimitives.ReadInt32LittleEndian(sample) / 2147483648.0,
            };
        }
        if (value > 1.0)
            value = 1.0;
        else if (value < -1.0)
            value = -1.0;
        return (float)value;
    }

    private void AppendOutputFrame(float left, float right)
    {
        int offset = _frameFillSamples * OutputChannels;
        _pcmFrame[offset] = ToPcm16(left);
        _pcmFrame[offset + 1] = ToPcm16(right);
        _frameFillSamples++;
        if (_frameFillSamples < _frameSamplesPerChannel)
            return;

        _frameFillSamples = 0;
        EmitFrame();
    }

    private static short ToPcm16(float value)
    {
        if (float.IsNaN(value))
            return 0;
        double clamped = value < -1f ? -1.0 : value > 1f ? 1.0 : value;
        int scaled = (int)Math.Round(clamped * 32767.0);
        if (scaled > short.MaxValue)
            scaled = short.MaxValue;
        else if (scaled < short.MinValue)
            scaled = short.MinValue;
        return (short)scaled;
    }

    private void EmitFrame()
    {
        AudioFrameCapturedHandler? handler = AudioFrameCaptured;
        if (handler is null)
            return;

        Interlocked.Increment(ref _framesEmitted);
        if (_codec == AudioCodec.ImaAdpcm)
        {
            ReadOnlySpan<byte> pcmBytes = MemoryMarshal.AsBytes(_pcmFrame.AsSpan());
            if (ImaAdpcmCodec.TryEncode(pcmBytes, _encodedFrame, OutputChannels, _frameSamplesPerChannel, out int encodedBytes))
                handler(_encodedFrame.AsSpan(0, encodedBytes), _codec, OutputSampleRate, OutputChannels, (byte)_frameDurationMs);
        }
        else
        {
            ReadOnlySpan<byte> pcmBytes = MemoryMarshal.AsBytes(_pcmFrame.AsSpan());
            handler(pcmBytes, _codec, OutputSampleRate, OutputChannels, (byte)_frameDurationMs);
        }
    }

    // ---------------------------------------------------------------------
    // Minimal Win32 WASAPI COM interop (read-only reference pattern) + ole32 init
    // ---------------------------------------------------------------------

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MmDeviceEnumeratorComObject
    {
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(int dataFlow, uint stateMask, out IntPtr devices);
        void GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        void Activate(ref Guid iid, uint context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        void Initialize(int shareMode, uint flags, long duration, long periodicity, IntPtr format, IntPtr sessionGuid);
        void GetBufferSize(out uint frames);
        void GetStreamLatency(out long latency);
        void GetCurrentPadding(out uint frames);
        void IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestFormat);
        void GetMixFormat(out IntPtr format);
        void GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        void Start();
        void Stop();
        void Reset();
        void SetEventHandle(IntPtr handle);
        void GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICaptureClient
    {
        void GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong position, out ulong counter);
        void ReleaseBuffer(uint frames);
        void GetNextPacketSize(out uint frames);
    }

    private readonly struct MixFormat
    {
        public MixFormat(int sampleRate, int channels, int sampleBytes, int blockAlign, bool isFloat)
        {
            SampleRate = sampleRate;
            Channels = channels;
            SampleBytes = sampleBytes;
            BlockAlign = blockAlign;
            IsFloat = isFloat;
        }

        public int SampleRate { get; }
        public int Channels { get; }
        public int SampleBytes { get; }
        public int BlockAlign { get; }
        public bool IsFloat { get; }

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
            bool integer = tag == 1 && (bits == 8 || bits == 16 || bits == 24 || bits == 32);
            int sampleBytes = bits / 8;
            if ((!floating && !integer) || channels < 1 || channels > 32 || rate < 8_000 || rate > 384_000 ||
                blockAlign != channels * sampleBytes)
            {
                throw new NotSupportedException("Unsupported Windows playback mix format.");
            }
            return new MixFormat(rate, channels, sampleBytes, blockAlign, floating);
        }
    }
}
