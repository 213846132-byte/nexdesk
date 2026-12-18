using System;
using System.Diagnostics;
using System.Threading;
using NexDesk.Stream.Core;

namespace NexDesk.Stream.Host;

/// <summary>
/// Receives one encoded Ch3 audio frame from an <see cref="IAudioCaptureSource"/>. The payload span
/// aliases the source's reusable frame buffer and is only valid for the duration of the callback,
/// which runs synchronously on the capture thread. The host serializes it into a Ch3 packet before
/// returning (no copy is retained).
/// </summary>
public delegate void AudioFrameCapturedHandler(
    ReadOnlySpan<byte> payload, AudioCodec codec, uint sampleRate, byte channels, byte frameDurationMs);

/// <summary>
/// Host-side audio capture abstraction feeding <see cref="NativeStreamHost"/> with encoded Ch3
/// payloads (<see cref="AudioCodec.Pcm16"/> raw 5 ms frames or <see cref="AudioCodec.ImaAdpcm"/>
/// compressed 10 ms frames at 48 kHz stereo). Implemented by <see cref="WasapiLoopbackCaptureSource"/>
/// (real Windows system mix) and <see cref="SyntheticAudioCaptureSource"/> (deterministic test tone).
/// </summary>
public interface IAudioCaptureSource : IDisposable
{
    AudioFrameCapturedHandler? AudioFrameCaptured { get; set; }

    /// <summary>
    /// Codec actually emitted by <see cref="AudioFrameCaptured"/>. Defaults to
    /// <see cref="AudioCodec.Pcm16"/> so simple test/synthetic sources need not override it.
    /// </summary>
    AudioCodec Codec => AudioCodec.Pcm16;

    void Start();
    void Stop();
}

/// <summary>
/// Deterministic 48 kHz stereo test tone source: 440 Hz on the left channel, 880 Hz on the right.
/// Emits exact 5 ms frames (960 PCM bytes) for <see cref="AudioCodec.Pcm16"/> or 10 ms frames
/// (1920 PCM bytes encoded to 488 IMA-ADPCM bytes) for <see cref="AudioCodec.ImaAdpcm"/> with
/// high-resolution frame pacing. Used by automated end-to-end UDP audio tests and CI hosts so no
/// physical sound card or audible output is required.
/// </summary>
public sealed class SyntheticAudioCaptureSource : IAudioCaptureSource
{
    public const uint SampleRate = 48000;
    public const byte Channels = 2;
    public const double LeftToneHz = 440.0;
    public const double RightToneHz = 880.0;
    public const int DefaultAmplitude = 12000;
    public const int EmitHistorySize = 2048; // power of two

    private readonly AudioCodec _codec;
    private readonly int _amplitude;
    private readonly int _frameSamplesPerChannel;
    private readonly uint _frameDurationMs;
    private readonly int _encodedLength;
    private readonly short[] _pcmFrame;
    private readonly byte[] _encodedFrame;
    private readonly object _emitGate = new object();
    private readonly uint[] _emitSeqs = new uint[EmitHistorySize];
    private readonly long[] _emitTicks = new long[EmitHistorySize];

    private readonly object _gate = new object();
    private CancellationTokenSource? _cts;
    private Thread? _thread;
    private bool _disposed;
    private long _framesEmitted;

    public SyntheticAudioCaptureSource(AudioCodec codec = AudioCodec.Pcm16, int amplitude = DefaultAmplitude)
    {
        if (codec != AudioCodec.Pcm16 && codec != AudioCodec.ImaAdpcm)
            throw new ArgumentOutOfRangeException(nameof(codec), "Synthetic audio supports Pcm16 or ImaAdpcm.");
        if (amplitude < 1 || amplitude > short.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(amplitude), "Amplitude must be in [1, 32767].");

        _codec = codec;
        _amplitude = amplitude;
        if (codec == AudioCodec.ImaAdpcm)
        {
            _frameSamplesPerChannel = ImaAdpcmCodec.DefaultSamplesPerChannel; // 480 samples = 10 ms
            _frameDurationMs = ImaAdpcmCodec.DefaultFrameDurationMs;
            _encodedLength = ImaAdpcmCodec.DefaultEncodedBytes; // 488 bytes
        }
        else
        {
            _frameSamplesPerChannel = checked((int)(SampleRate / 1000 * 5)); // 240 samples = 5 ms
            _frameDurationMs = 5;
            _encodedLength = 0;
        }

        _pcmFrame = new short[checked(_frameSamplesPerChannel * Channels)];
        _encodedFrame = codec == AudioCodec.ImaAdpcm ? new byte[_encodedLength] : Array.Empty<byte>();
    }

    public AudioFrameCapturedHandler? AudioFrameCaptured { get; set; }
    public AudioCodec Codec => _codec;
    public uint FrameSampleRate => SampleRate;
    public byte FrameChannels => Channels;
    public uint FrameDurationMs => _frameDurationMs;
    public int FrameSamplesPerChannel => _frameSamplesPerChannel;
    public int PcmFrameBytes => _frameSamplesPerChannel * Channels * sizeof(short);
    public int EncodedFrameBytes => _codec == AudioCodec.ImaAdpcm ? _encodedLength : PcmFrameBytes;
    public long FramesEmitted => Interlocked.Read(ref _framesEmitted);

    public bool IsRunning
    {
        get { lock (_gate) return _thread is not null; }
    }

    /// <summary>
    /// Returns the high-resolution <see cref="Stopwatch.GetTimestamp"/> tick at which the source
    /// emitted frame number <paramref name="frameSeq"/> (1-based, matching the host's AudioSeq).
    /// Supports latency measurements in tests without touching the capture callback.
    /// </summary>
    public bool TryGetFrameEmitTicks(uint frameSeq, out long ticks)
    {
        int slot = (int)(frameSeq & (EmitHistorySize - 1));
        lock (_emitGate)
        {
            if (_emitSeqs[slot] == frameSeq)
            {
                ticks = _emitTicks[slot];
                return true;
            }
        }
        ticks = 0;
        return false;
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(SyntheticAudioCaptureSource));
            if (_thread is not null)
                return;

            Interlocked.Exchange(ref _framesEmitted, 0);
            lock (_emitGate)
            {
                Array.Clear(_emitSeqs, 0, _emitSeqs.Length);
                Array.Clear(_emitTicks, 0, _emitTicks.Length);
            }
            var cts = new CancellationTokenSource();
            _cts = cts;
            _thread = new Thread(() => CaptureLoop(cts.Token))
            {
                IsBackground = true,
                Name = "NexDesk.Stream.SyntheticAudio",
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

    private void CaptureLoop(CancellationToken token)
    {
        int frameSamples = _frameSamplesPerChannel;
        int channels = Channels;
        double twoPi = Math.PI * 2.0;
        double leftIncrement = twoPi * LeftToneHz / SampleRate;
        double rightIncrement = twoPi * RightToneHz / SampleRate;
        double phaseLeft = 0.0;
        double phaseRight = 0.0;
        long intervalTicks = Math.Max(1L, (long)Math.Round(Stopwatch.Frequency * (double)_frameDurationMs / 1000.0));
        uint frameSeq = 0;

        using var timer = new HighResolutionFrameTimer();
        var watch = Stopwatch.StartNew();
        long dueTicks = 0;

        try
        {
            while (!token.IsCancellationRequested)
            {
                if (timer.IsValid)
                    timer.WaitUntil(dueTicks, watch, token);
                if (token.IsCancellationRequested)
                    break;

                for (int sample = 0; sample < frameSamples; sample++)
                {
                    short left = (short)Math.Clamp((int)Math.Round(_amplitude * Math.Sin(phaseLeft)), short.MinValue, short.MaxValue);
                    short right = (short)Math.Clamp((int)Math.Round(_amplitude * Math.Sin(phaseRight)), short.MinValue, short.MaxValue);
                    phaseLeft += leftIncrement;
                    if (phaseLeft >= twoPi)
                        phaseLeft -= twoPi;
                    phaseRight += rightIncrement;
                    if (phaseRight >= twoPi)
                        phaseRight -= twoPi;

                    int offset = sample * channels;
                    _pcmFrame[offset] = left;
                    _pcmFrame[offset + 1] = right;
                }

                frameSeq++;
                long emitTicks = Stopwatch.GetTimestamp();
                int slot = (int)(frameSeq & (EmitHistorySize - 1));
                lock (_emitGate)
                {
                    _emitSeqs[slot] = frameSeq;
                    _emitTicks[slot] = emitTicks;
                }
                Interlocked.Increment(ref _framesEmitted);

                AudioFrameCapturedHandler? handler = AudioFrameCaptured;
                if (handler is not null)
                {
                    if (_codec == AudioCodec.ImaAdpcm)
                    {
                        ReadOnlySpan<byte> pcmBytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(_pcmFrame.AsSpan());
                        if (ImaAdpcmCodec.TryEncode(pcmBytes, _encodedFrame, Channels, frameSamples, out int encodedBytes))
                            handler(_encodedFrame.AsSpan(0, encodedBytes), _codec, SampleRate, Channels, (byte)_frameDurationMs);
                    }
                    else
                    {
                        ReadOnlySpan<byte> pcmBytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(_pcmFrame.AsSpan());
                        handler(pcmBytes, _codec, SampleRate, Channels, (byte)_frameDurationMs);
                    }
                }

                dueTicks += intervalTicks;
                long nowTicks = watch.ElapsedTicks;
                // If a long scheduling stall put us several frames behind, resynchronize instead of
                // bursting stale frames; the sine phase stays continuous.
                if (dueTicks < nowTicks - intervalTicks * 4)
                    dueTicks = nowTicks;
            }
        }
        catch (ObjectDisposedException)
        {
            // Timer or cancellation source torn down concurrently.
        }
    }
}
