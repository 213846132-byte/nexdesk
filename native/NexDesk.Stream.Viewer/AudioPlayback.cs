using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace NexDesk.Stream.Viewer;

/// <summary>
/// Sink for decoded Ch3 PCM16 audio on the viewer. The real implementation is
/// <see cref="WasapiAudioPlayer"/>; tests inject a silent mock so automated audio verification never
/// plays sound through the machine's speakers.
/// </summary>
public interface IAudioPlaybackSink : IDisposable
{
    /// <summary>Queues one decoded interleaved signed 16-bit little-endian PCM frame (or burst).</summary>
    void WritePcm16(ReadOnlySpan<byte> pcm16Bytes, uint sampleRate, byte channels);

    /// <summary>When true no audible output is produced (hardware player feeds silence and drops stale input).</summary>
    bool Muted { get; set; }

    /// <summary>Playback gain in [0.0, 1.0].</summary>
    float Volume { get; set; }

    /// <summary>Frames rendered by the sink (hardware player counts silence frames written to the device).</summary>
    long PlayedFrames { get; }

    /// <summary>Number of hardware buffer starvation episodes (0 for passive mocks).</summary>
    long UnderrunCount { get; }
}

/// <summary>
/// Pure Win32 WASAPI shared-mode low-latency render player (no external native DLLs):
/// <list type="bullet">
/// <item><c>IMMDeviceEnumerator</c> → default render endpoint → <c>IAudioClient</c> +
/// <c>IAudioRenderClient</c> with a ~15 ms shared buffer; the audio engine auto-converts our
/// 48 kHz stereo PCM16 stream format (<c>AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM</c>).</item>
/// <item>A small internal ring keeps at most 4 frames: bursts drop the oldest frames so playback
/// always chases the newest audio and never accumulates latency.</item>
/// <item>Anti-pop protection: a 2 ms reserve stays at the front of the ring; when the stream really
/// starves, the drained reserve is ramped to zero over ~2 ms and recovery ramps back in over ~2 ms,
/// eliminating clicks from packet loss or abrupt pauses.</item>
/// <item><see cref="Muted"/> feeds hardware silence and discards queued/incoming audio;
/// <see cref="Volume"/> scales samples in real time. Endpoint invalidation (device switch / unplug)
/// automatically rebuilds the render session on the background thread.</item>
/// </list>
/// </summary>
public sealed class WasapiAudioPlayer : IAudioPlaybackSink
{
    public const int MaxBufferedFrames = 4;
    public const double FadeMs = 2.0;
    public const int BufferDurationMs = 15;

    private const uint RenderFlags = 0x80000000u | 0x08000000u; // AUTOCONVERTPCM | SRC_DEFAULT_QUALITY
    private const long BufferDurationHns = BufferDurationMs * 10_000L;
    private const uint ClassContextAll = 23;

    private readonly object _gate = new object();
    private readonly AutoResetEvent _dataSignal = new AutoResetEvent(false);

    // Ring / format state protected by _gate.
    private short[] _ring = Array.Empty<short>();
    private int _ringCapacityFrames;
    private int _ringReadFrame;
    private int _ringWriteFrame;
    private int _ringCountFrames;
    private uint _streamSampleRate;
    private int _streamChannels;
    private int _nominalFrameFrames;
    private int _formatGeneration;
    private long _overflowDroppedFrames;
    private Thread? _thread;

    // Render-thread-only state.
    private short[] _outScratch = Array.Empty<short>();
    private int _fadeFrames;
    private int _reserveFrames;
    private int _fadeInRemaining;
    private bool _needsFadeIn = true;
    private bool _inUnderrun;

    private volatile bool _muted;
    private int _volumeBits = BitConverter.SingleToInt32Bits(1f);
    private int _disposed;
    private long _playedFrames;
    private long _underrunCount;

    public WasapiAudioPlayer()
    {
        _fadeInRemaining = 0;
    }

    // ---------------------------------------------------------------------
    // IAudioPlaybackSink
    // ---------------------------------------------------------------------

    public bool Muted
    {
        get => _muted;
        set
        {
            _muted = value;
            if (value)
                ClearRing();
        }
    }

    public float Volume
    {
        get => BitConverter.Int32BitsToSingle(Volatile.Read(ref _volumeBits));
        set
        {
            float clamped = float.IsNaN(value) ? 0f : value < 0f ? 0f : value > 1f ? 1f : value;
            Volatile.Write(ref _volumeBits, BitConverter.SingleToInt32Bits(clamped));
        }
    }

    public long PlayedFrames => Interlocked.Read(ref _playedFrames);
    public long UnderrunCount => Interlocked.Read(ref _underrunCount);

    /// <summary>Frames discarded from the oldest end of the internal ring to keep at most 4 frames buffered.</summary>
    public long OverflowDroppedFrames => Interlocked.Read(ref _overflowDroppedFrames);

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public void WritePcm16(ReadOnlySpan<byte> pcm16Bytes, uint sampleRate, byte channels)
    {
        if (Volatile.Read(ref _disposed) != 0 || _muted)
            return;
        if (sampleRate < 8000 || sampleRate > 384000 || channels < 1 || channels > 8)
            return;
        int bytesPerFrame = channels * 2;
        int totalFrames = pcm16Bytes.Length / bytesPerFrame;
        if (totalFrames <= 0)
            return;

        ReadOnlySpan<short> samples = MemoryMarshal.Cast<byte, short>(pcm16Bytes.Slice(0, totalFrames * bytesPerFrame));
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0 || _muted)
                return;

            if (_streamChannels != channels || _streamSampleRate != sampleRate)
            {
                if (_streamChannels != 0)
                    _formatGeneration++;
                _streamChannels = channels;
                _streamSampleRate = sampleRate;
                _nominalFrameFrames = totalFrames;
                _ringReadFrame = 0;
                _ringWriteFrame = 0;
                _ringCountFrames = 0;
                EnsureRingCapacityLocked(MaxBufferedFrames * _nominalFrameFrames);
            }
            else if (totalFrames > _nominalFrameFrames)
            {
                _nominalFrameFrames = totalFrames;
                EnsureRingCapacityLocked(MaxBufferedFrames * _nominalFrameFrames);
            }

            int maxBufferedFrames = _nominalFrameFrames * MaxBufferedFrames;
            ReadOnlySpan<short> source = samples;
            int framesToWrite = totalFrames;
            if (framesToWrite > maxBufferedFrames)
            {
                // A single oversized write: keep only the newest 4 frames.
                int discard = framesToWrite - maxBufferedFrames;
                source = source.Slice(discard * channels);
                framesToWrite = maxBufferedFrames;
                _ringReadFrame = 0;
                _ringWriteFrame = 0;
                _ringCountFrames = 0;
                Interlocked.Add(ref _overflowDroppedFrames, discard);
            }

            int overflow = _ringCountFrames + framesToWrite - maxBufferedFrames;
            if (overflow > 0)
            {
                // Burst backlog: drop the oldest frames so playback chases the newest audio.
                _ringReadFrame = (_ringReadFrame + overflow) % _ringCapacityFrames;
                _ringCountFrames -= overflow;
                Interlocked.Add(ref _overflowDroppedFrames, overflow);
            }

            int firstFrames = Math.Min(framesToWrite, _ringCapacityFrames - _ringWriteFrame);
            source.Slice(0, firstFrames * channels).CopyTo(_ring.AsSpan(_ringWriteFrame * channels));
            if (framesToWrite > firstFrames)
                source.Slice(firstFrames * channels).CopyTo(_ring.AsSpan(0));
            _ringWriteFrame = (_ringWriteFrame + framesToWrite) % _ringCapacityFrames;
            _ringCountFrames += framesToWrite;

            if (_thread is null)
            {
                var thread = new Thread(RenderLoop)
                {
                    IsBackground = true,
                    Name = "NexDesk.Stream.Viewer.Audio",
                };
                _thread = thread;
                thread.Start();
            }
        }

        try
        {
            _dataSignal.Set();
        }
        catch (ObjectDisposedException)
        {
            // Teardown race: the player is already disposed.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try
        {
            _dataSignal.Set();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        Thread? thread;
        lock (_gate)
        {
            thread = _thread;
            _thread = null;
        }
        bool joined = true;
        if (thread is not null && thread != Thread.CurrentThread)
        {
            try
            {
                joined = thread.Join(2000);
            }
            catch
            {
                joined = false;
            }
        }
        lock (_gate)
        {
            _ringCountFrames = 0;
            _ringReadFrame = 0;
            _ringWriteFrame = 0;
        }
        if (joined)
        {
            try
            {
                _dataSignal.Dispose();
            }
            catch
            {
                // Ignore disposal failures.
            }
        }
    }

    // ---------------------------------------------------------------------
    // Ring helpers (call under _gate)
    // ---------------------------------------------------------------------

    private void ClearRing()
    {
        lock (_gate)
        {
            _ringCountFrames = 0;
            _ringReadFrame = 0;
            _ringWriteFrame = 0;
        }
    }

    private void EnsureRingCapacityLocked(int capacityFrames)
    {
        int channels = _streamChannels;
        if (channels <= 0)
            return;
        int requiredShorts = checked(capacityFrames * channels);
        if (_ring.Length >= requiredShorts)
        {
            _ringCapacityFrames = _ring.Length / channels;
            return;
        }

        var next = new short[requiredShorts];
        int count = _ringCountFrames;
        if (count > 0 && _ring.Length > 0 && _ringCapacityFrames > 1)
        {
            for (int i = 0; i < count; i++)
            {
                int sourceFrame = (_ringReadFrame + i) % _ringCapacityFrames;
                Array.Copy(_ring, sourceFrame * channels, next, i * channels, channels);
            }
            _ringCountFrames = count;
            _ringReadFrame = 0;
            _ringWriteFrame = count % capacityFrames;
        }
        else
        {
            _ringCountFrames = 0;
            _ringReadFrame = 0;
            _ringWriteFrame = 0;
        }
        _ring = next;
        _ringCapacityFrames = capacityFrames;
    }

    private void PopRingFramesToScratchLocked(int frames, int channels)
    {
        int firstFrames = Math.Min(frames, _ringCapacityFrames - _ringReadFrame);
        Array.Copy(_ring, _ringReadFrame * channels, _outScratch, 0, firstFrames * channels);
        if (frames > firstFrames)
            Array.Copy(_ring, 0, _outScratch, firstFrames * channels, (frames - firstFrames) * channels);
        _ringReadFrame = (_ringReadFrame + frames) % _ringCapacityFrames;
        _ringCountFrames -= frames;
    }

    // ---------------------------------------------------------------------
    // Render thread / WASAPI device session
    // ---------------------------------------------------------------------

    private void WaitForSignal(int milliseconds)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        try
        {
            _dataSignal.WaitOne(milliseconds);
        }
        catch (ObjectDisposedException)
        {
            // Teardown race.
        }
    }

    private void RenderLoop()
    {
        int hr = CoInitializeEx(IntPtr.Zero, 0); // COINIT_MULTITHREADED; tolerate RPC_E_CHANGED_MODE
        try
        {
            while (Volatile.Read(ref _disposed) == 0)
            {
                IMMDeviceEnumerator? enumerator = null;
                IMMDevice? device = null;
                IAudioClient? client = null;
                IAudioRenderClient? render = null;
                bool started = false;
                try
                {
                    uint sampleRate;
                    int channels;
                    int generation;
                    lock (_gate)
                    {
                        sampleRate = _streamSampleRate;
                        channels = _streamChannels;
                        generation = _formatGeneration;
                    }
                    if (sampleRate < 8000 || channels < 1 || channels > 8)
                    {
                        WaitForSignal(5);
                        continue;
                    }

                    enumerator = (IMMDeviceEnumerator)new MmDeviceEnumeratorComObject();
                    enumerator.GetDefaultAudioEndpoint(0, 0, out device); // eRender, eConsole
                    Guid clientIid = typeof(IAudioClient).GUID;
                    device.Activate(ref clientIid, ClassContextAll, IntPtr.Zero, out object clientObject);
                    client = (IAudioClient)clientObject;

                    IntPtr format = BuildPcm16WaveFormat(sampleRate, (ushort)channels);
                    try
                    {
                        client.Initialize(0, RenderFlags, BufferDurationHns, 0, format, IntPtr.Zero);
                    }
                    finally
                    {
                        Marshal.FreeCoTaskMem(format);
                    }

                    client.GetBufferSize(out uint bufferFrames);
                    if (bufferFrames < 1 || bufferFrames > 1_000_000)
                        throw new InvalidOperationException("WASAPI render buffer size is invalid.");
                    Guid renderIid = typeof(IAudioRenderClient).GUID;
                    client.GetService(ref renderIid, out object renderObject);
                    render = (IAudioRenderClient)renderObject;

                    _outScratch = new short[checked((int)bufferFrames * channels)];
                    _fadeFrames = Math.Max(1, (int)Math.Round(sampleRate * FadeMs / 1000.0));
                    _reserveFrames = Math.Max(1, _fadeFrames);
                    _fadeInRemaining = _fadeFrames;
                    _needsFadeIn = true;
                    _inUnderrun = false;
                    lock (_gate)
                    {
                        // A freshly (re)opened device starts clean: never replay stale queued audio.
                        _ringCountFrames = 0;
                        _ringReadFrame = 0;
                        _ringWriteFrame = 0;
                    }

                    // Prefill the shared buffer with silence so Start() never glitches.
                    Array.Clear(_outScratch, 0, _outScratch.Length);
                    WriteOutFrames(render, (int)bufferFrames, channels);
                    client.Start();
                    started = true;
                    RenderWithDevice(client, render, (int)bufferFrames, channels, generation);
                }
                catch (COMException)
                {
                    // AUDCLNT_E_DEVICE_INVALIDATED / endpoint removed / stream error: rebuild.
                }
                catch (Exception)
                {
                    // Device errors must never crash the viewer; retry with backoff.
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
                            // The endpoint can disappear while stopping.
                        }
                    }
                    if (render != null)
                        Marshal.ReleaseComObject(render);
                    if (client != null)
                        Marshal.ReleaseComObject(client);
                    if (device != null)
                        Marshal.ReleaseComObject(device);
                    if (enumerator != null)
                        Marshal.ReleaseComObject(enumerator);
                }

                WaitForRetryBackoff(250);
            }
        }
        finally
        {
            if (hr >= 0)
                CoUninitialize();
        }
    }

    private void WaitForRetryBackoff(int milliseconds)
    {
        int waited = 0;
        while (waited < milliseconds && Volatile.Read(ref _disposed) == 0)
        {
            Thread.Sleep(25);
            waited += 25;
        }
    }

    private void RenderWithDevice(IAudioClient client, IAudioRenderClient render, int bufferFrames, int channels, int generation)
    {
        while (Volatile.Read(ref _disposed) == 0)
        {
            if (Volatile.Read(ref _formatGeneration) != generation)
                return;

            client.GetCurrentPadding(out uint padding);
            int available = bufferFrames - (int)padding;
            if (available <= 0)
            {
                WaitForSignal(2);
                continue;
            }

            if (_muted)
            {
                Array.Clear(_outScratch, 0, available * channels);
                WriteOutFrames(render, available, channels);
                Interlocked.Add(ref _playedFrames, available);
                _needsFadeIn = true;
                _fadeInRemaining = _fadeFrames;
                _inUnderrun = false;
                continue;
            }

            float volume = Volume;
            int produced = 0;
            bool underrunDrain = false;
            bool graceWait = false;
            bool formatChanged = false;
            lock (_gate)
            {
                if (_streamChannels != channels || Volatile.Read(ref _formatGeneration) != generation || _streamSampleRate == 0)
                {
                    formatChanged = true;
                }
                else if (_ringCountFrames > _reserveFrames)
                {
                    int fillable = Math.Min(available, _ringCountFrames - _reserveFrames);
                    if (fillable > 0)
                    {
                        PopRingFramesToScratchLocked(fillable, channels);
                        produced = fillable;
                    }
                    else
                    {
                        graceWait = true;
                    }
                }
                else if (available >= bufferFrames / 2)
                {
                    // Real starvation (the device buffer is at least half drained): drain the 2 ms
                    // reserve and fade it to zero, filling the rest of the hardware buffer with silence.
                    int drain = Math.Min(available, _ringCountFrames);
                    if (drain > 0)
                    {
                        PopRingFramesToScratchLocked(drain, channels);
                        produced = drain;
                    }
                    underrunDrain = true;
                }
                else
                {
                    // Ring holds only the reserve while the device still has > half a buffer queued:
                    // wait briefly for a late packet instead of tapping the reserve prematurely.
                    graceWait = true;
                }
            }
            if (formatChanged)
                return;
            if (graceWait)
            {
                WaitForSignal(1);
                continue;
            }

            if (!underrunDrain)
            {
                // Normal path: write the produced frames; a partial fill is fine while the ring
                // rebuilds its lead and never touches the reserve.
                if (_needsFadeIn)
                    ApplyFadeIn(_outScratch, produced, channels, volume);
                else if (volume < 0.9999f)
                    ApplyVolume(_outScratch, produced, channels, volume);
                _inUnderrun = false;
                WriteOutFrames(render, produced, channels);
                Interlocked.Add(ref _playedFrames, produced);
                continue;
            }

            // Starvation path: ramp the drained reserve to zero, zero the remainder, fill the device.
            if (produced > 0)
            {
                ApplyFadeOut(_outScratch, produced, channels, volume);
                if (available > produced)
                    Array.Clear(_outScratch, produced * channels, (available - produced) * channels);
            }
            else
            {
                Array.Clear(_outScratch, 0, available * channels);
            }
            if (!_inUnderrun)
                Interlocked.Increment(ref _underrunCount);
            _inUnderrun = true;
            _needsFadeIn = true;
            _fadeInRemaining = _fadeFrames;
            WriteOutFrames(render, available, channels);
            Interlocked.Add(ref _playedFrames, available);
        }
    }

    private void WriteOutFrames(IAudioRenderClient render, int frames, int channels)
    {
        if (frames <= 0)
            return;
        render.GetBuffer((uint)frames, out IntPtr data);
        Marshal.Copy(_outScratch, 0, data, frames * channels);
        render.ReleaseBuffer((uint)frames, 0);
    }

    // ---------------------------------------------------------------------
    // Gain / fade helpers
    // ---------------------------------------------------------------------

    private void ApplyVolume(short[] buffer, int frames, int channels, float volume)
    {
        int samples = frames * channels;
        for (int i = 0; i < samples; i++)
        {
            int scaled = (int)Math.Round(buffer[i] * volume);
            if (scaled > short.MaxValue)
                scaled = short.MaxValue;
            else if (scaled < short.MinValue)
                scaled = short.MinValue;
            buffer[i] = (short)scaled;
        }
    }

    private void ApplyFadeIn(short[] buffer, int frames, int channels, float volume)
    {
        int total = _fadeFrames;
        int remaining = _fadeInRemaining > 0 ? _fadeInRemaining : total;
        for (int f = 0; f < frames; f++)
        {
            float gain = volume;
            if (remaining > 0)
            {
                int progressed = total - remaining;
                gain = volume * ((progressed + 1f) / total);
                remaining--;
            }
            int offset = f * channels;
            for (int c = 0; c < channels; c++)
            {
                int scaled = (int)Math.Round(buffer[offset + c] * gain);
                if (scaled > short.MaxValue)
                    scaled = short.MaxValue;
                else if (scaled < short.MinValue)
                    scaled = short.MinValue;
                buffer[offset + c] = (short)scaled;
            }
        }
        _fadeInRemaining = remaining;
        _needsFadeIn = remaining > 0;
    }

    private void ApplyFadeOut(short[] buffer, int frames, int channels, float volume)
    {
        int total = _fadeFrames;
        int fadeFrames = Math.Min(frames, total);
        int steadyFrames = frames - fadeFrames;
        if (steadyFrames > 0 && volume < 0.9999f)
            ApplyVolume(buffer, steadyFrames, channels, volume);
        for (int i = 0; i < fadeFrames; i++)
        {
            float gain = volume * ((fadeFrames - i) / (float)fadeFrames);
            int offset = (steadyFrames + i) * channels;
            for (int c = 0; c < channels; c++)
            {
                int scaled = (int)Math.Round(buffer[offset + c] * gain);
                if (scaled > short.MaxValue)
                    scaled = short.MaxValue;
                else if (scaled < short.MinValue)
                    scaled = short.MinValue;
                buffer[offset + c] = (short)scaled;
            }
        }
    }

    private static IntPtr BuildPcm16WaveFormat(uint sampleRate, ushort channels)
    {
        IntPtr format = Marshal.AllocCoTaskMem(18);
        ushort blockAlign = (ushort)(channels * 2);
        Marshal.WriteInt16(format, 0, 1); // WAVE_FORMAT_PCM
        Marshal.WriteInt16(format, 2, (short)channels);
        Marshal.WriteInt32(format, 4, (int)sampleRate);
        Marshal.WriteInt32(format, 8, (int)sampleRate * blockAlign);
        Marshal.WriteInt16(format, 12, (short)blockAlign);
        Marshal.WriteInt16(format, 14, 16); // wBitsPerSample
        Marshal.WriteInt16(format, 16, 0); // cbSize
        return format;
    }

    // ---------------------------------------------------------------------
    // Minimal Win32 WASAPI COM interop + ole32 init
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

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioRenderClient
    {
        void GetBuffer(uint numFramesRequested, out IntPtr data);
        void ReleaseBuffer(uint numFramesWritten, uint flags);
    }
}
