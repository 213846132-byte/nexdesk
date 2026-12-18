using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NexDesk.Stream.Core;
using NexDesk.Stream.Host;
using NexDesk.Stream.Viewer;
using Xunit;
using Xunit.Abstractions;
using HostVideoCodec = NexDesk.Stream.Host.VideoCodecKind;

namespace NexDesk.Stream.Tests;

/// <summary>
/// Real end-to-end Ch3 UDP audio tests: <see cref="SyntheticAudioCaptureSource"/> → real
/// <see cref="NativeStreamHost"/> (real UDP socket + HMAC transport) → loopback UDP (optionally via a
/// 5% loss relay) → real <see cref="NativeStreamViewerClient"/> → silent mock
/// <see cref="IAudioPlaybackSink"/>. No physical sound card is opened and no audible output is ever
/// produced by this test class.
/// </summary>
public sealed class EndToEndAudioStreamTests
{
    private readonly ITestOutputHelper _output;

    public EndToEndAudioStreamTests(ITestOutputHelper output) => _output = output;

    private static readonly byte[] SessionKey =
    {
        0x4E, 0x58, 0x41, 0x55, 0x44, 0x49, 0x4F, 0x2D, 0x4B, 0x45, 0x59, 0x2D, 0x30, 0x36, 0x21, 0x5A,
        0xA5, 0x3C, 0xC3, 0x69, 0x96, 0x0F, 0xF0, 0x34, 0x12, 0x78, 0x56, 0xBC, 0x9A, 0xF1, 0xDE, 0x42,
    };

    private const uint SessionId = 0x41554436; // "AUD6"

    private static string F(double value, string format = "F3") => value.ToString(format, CultureInfo.InvariantCulture);

    private static double Percentile(List<double> sorted, double percentile)
    {
        if (sorted.Count == 0)
            return 0;
        int rank = (int)Math.Ceiling(percentile / 100.0 * sorted.Count) - 1;
        rank = Math.Clamp(rank, 0, sorted.Count - 1);
        return sorted[rank];
    }

    private static void WaitUntil(Func<bool> condition, int timeoutMs, string message)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds >= timeoutMs)
                throw new Xunit.Sdk.XunitException($"{message} (timed out after {timeoutMs} ms)");
            Thread.Sleep(2);
        }
    }

    // ---------------------------------------------------------------------
    // Test doubles (all silent)
    // ---------------------------------------------------------------------

    private sealed class IdleVideoCaptureSource : IVideoCaptureSource
    {
        public int Width => 320;
        public int Height => 180;
        public int Fps => 30;
        public HostVideoCodec RequestedCodec => HostVideoCodec.H264;
        public HostVideoCodec ActualCodec => HostVideoCodec.H264;
        public bool IsHardware => false;
        public bool UsesGpuSurface => false;
        public string GpuName => "IdleTestSource";
        public string EncoderName => "IdleTestSource";
        public int TargetBitrate => 2_000_000;
        public EncodedFrameHandler? FrameEncoded { get; set; }
        public Action<CursorPosMessage>? OnCursorPosition { get; set; }
        public Action<CursorShapeMessage>? OnCursorShape { get; set; }
        public Action? OnCaptureIteration { get; set; }
        public void RequestKeyframe() { }
        public bool TrySetBitrate(int bitsPerSecond) => true;

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown.
            }
        }

        public void Dispose() { }
    }

    private sealed class NullHostInjector : IHostInputInjector
    {
        public bool Inject(ReadOnlySpan<InputEvent> events) => true;
        public void ReleaseAll() { }
        public int HeldInputCount => 0;
        public void Dispose() { }
    }

    /// <summary>
    /// Strictly silent mock sink: tracks write calls and audible vs muted frame counts, never touches
    /// a sound device. Muted writes are counted separately and produce no audible frames.
    /// </summary>
    private sealed class MockAudioPlaybackSink : IAudioPlaybackSink
    {
        private volatile bool _muted;
        private int _volumeBits = BitConverter.SingleToInt32Bits(1f);
        private long _writeCalls;
        private long _audibleFrames;
        private long _mutedFrames;
        private long _playedFrames;

        public bool Muted
        {
            get => _muted;
            set => _muted = value;
        }

        public float Volume
        {
            get => BitConverter.Int32BitsToSingle(Volatile.Read(ref _volumeBits));
            set
            {
                float clamped = float.IsNaN(value) ? 3f : value < 0f ? 0f : value > 1f ? 1f : value;
                Volatile.Write(ref _volumeBits, BitConverter.SingleToInt32Bits(clamped));
            }
        }

        public long PlayedFrames => Interlocked.Read(ref _playedFrames);
        public long UnderrunCount => 0;
        public long WriteCalls => Interlocked.Read(ref _writeCalls);
        public long AudibleFrames => Interlocked.Read(ref _audibleFrames);
        public long MutedFrames => Interlocked.Read(ref _mutedFrames);
        public long LastWriteSeq { get; private set; }
        public long SampleRateSeen { get; private set; }
        public int ChannelsSeen { get; private set; }

        public void WritePcm16(ReadOnlySpan<byte> pcm16Bytes, uint sampleRate, byte channels)
        {
            if (channels < 1)
                return;
            int frames = pcm16Bytes.Length / (channels * 2);
            Interlocked.Increment(ref _writeCalls);
            SampleRateSeen = sampleRate;
            ChannelsSeen = channels;
            if (_muted)
                Interlocked.Add(ref _mutedFrames, frames);
            else
                Interlocked.Add(ref _audibleFrames, frames);
            Interlocked.Add(ref _playedFrames, frames);
        }

        public void Dispose()
        {
            _muted = true;
        }
    }

    private sealed class ReceivedAudioFrame
    {
        public uint Seq;
        public byte[] Pcm = Array.Empty<byte>();
        public uint SampleRate;
        public byte Channels;
        public long RecvTicks;
    }

    private sealed class AudioStatsSnapshot
    {
        public long PacketsReceived;
        public long FramesDelivered;
        public long LateDropped;
        public long OverflowDropped;
        public long DuplicateDropped;
        public long Underruns;
        public long DecodeErrors;
        public long Rejected;
        public int BufferCount;
        public int BufferMaxFrames;
    }

    // ---------------------------------------------------------------------
    // Clean end-to-end tests (Pcm16 5 ms x 100 frames, ImaAdpcm 10 ms x 50 frames)
    // ---------------------------------------------------------------------

    [Fact]
    public void EndToEnd_Pcm16_5ms_100Frames_500ms_AllArrive_Contiguous_SineRestored_MuteToggle()
        => RunCleanStreamTest(AudioCodec.Pcm16, targetFrames: 100);

    [Fact]
    public void EndToEnd_ImaAdpcm_10ms_50Frames_500ms_AllArrive_Contiguous_SineRestored_MuteToggle()
        => RunCleanStreamTest(AudioCodec.ImaAdpcm, targetFrames: 50);

    private void RunCleanStreamTest(AudioCodec codec, int targetFrames)
    {
        string label = codec == AudioCodec.Pcm16 ? "pcm16" : "adpcm";
        int samplesPerChannel = codec == AudioCodec.Pcm16 ? 240 : 480;
        int expectedPcmBytesPerFrame = samplesPerChannel * 2 * sizeof(short);
        int expectedWireBytes = codec == AudioCodec.Pcm16 ? 960 : 488;

        var synthetic = new SyntheticAudioCaptureSource(codec);
        IAudioCaptureSource? source = synthetic;
        var video = new IdleVideoCaptureSource();
        var sink = new MockAudioPlaybackSink();
        NativeStreamHost? host = null;
        NativeStreamViewerClient? client = null;

        try
        {
            host = new NativeStreamHost(video, new NullHostInjector(), udpPort: 0, options: null, audioCaptureSource: source);
            video = null!;
            source = null!; // ownership transferred to host (the synthetic instance stays queryable for emit ticks)
            host.RegisterSession(SessionId, SessionKey, new HostSessionOptions
            {
                AllowAudio = true,
                AudioCodec = codec,
            });
            host.Start();
            Assert.True(host.AudioEnabled);
            Assert.True(host.Port > 0);

            var frames = new List<ReceivedAudioFrame>(targetFrames + 4);
            var frameGate = new object();
            var targetReached = new ManualResetEventSlim(false);
            Exception? callbackError = null;
            AudioStatsSnapshot? snapshotAtTarget = null;

            client = new NativeStreamViewerClient(
                new IPEndPoint(IPAddress.Loopback, host.Port), SessionId, SessionKey,
                new ViewerClientOptions
                {
                    Width = 320,
                    Height = 180,
                    Fps = 30,
                    TargetBitrateKbps = 2000,
                    PingIntervalMs = 200,
                    AudioEnabled = true,
                });
            NativeStreamViewerClient activeClient = client;

            activeClient.OnAudioFrame = (ReadOnlySpan<byte> pcm16, uint sampleRate, byte channels, uint audioSeq) =>
            {
                try
                {
                    long recvTicks = Stopwatch.GetTimestamp();
                    sink.WritePcm16(pcm16, sampleRate, channels);
                    if (pcm16.Length != expectedPcmBytesPerFrame || sampleRate != 48000 || channels != 2)
                    {
                        callbackError = new Xunit.Sdk.XunitException(
                            $"Unexpected audio frame: bytes={pcm16.Length} rate={sampleRate} channels={channels} seq={audioSeq}");
                        targetReached.Set();
                        return;
                    }
                    lock (frameGate)
                    {
                        if (frames.Count < targetFrames)
                        {
                            frames.Add(new ReceivedAudioFrame
                            {
                                Seq = audioSeq,
                                Pcm = pcm16.ToArray(),
                                SampleRate = sampleRate,
                                Channels = channels,
                                RecvTicks = recvTicks,
                            });
                            if (frames.Count == targetFrames)
                            {
                                snapshotAtTarget = new AudioStatsSnapshot
                                {
                                    PacketsReceived = activeClient.AudioPacketsReceived,
                                    FramesDelivered = activeClient.AudioFramesDelivered,
                                    LateDropped = activeClient.AudioLateDropped,
                                    OverflowDropped = activeClient.AudioOverflowDropped,
                                    DuplicateDropped = activeClient.AudioDuplicateDropped,
                                    Underruns = activeClient.AudioUnderruns,
                                    DecodeErrors = activeClient.AudioDecodeErrors,
                                    Rejected = activeClient.AudioRejectedPackets,
                                    BufferCount = activeClient.AudioJitterBufferCount,
                                    BufferMaxFrames = activeClient.AudioJitterMaxFrames,
                                };
                                targetReached.Set();
                            }
                        }
                    }
                }
                catch (Exception error)
                {
                    callbackError = error;
                    targetReached.Set();
                }
            };

            activeClient.Connect(TimeSpan.FromSeconds(10));
            Assert.True(activeClient.Connected);
            Assert.True(activeClient.HostSupportsAudioPcm16 == (codec == AudioCodec.Pcm16), "HelloAck AudioPcm16 capability does not match the attached capture source.");
            Assert.True(activeClient.HostSupportsAudioImaAdpcm == (codec == AudioCodec.ImaAdpcm), "HelloAck AudioImaAdpcm capability does not match the attached capture source.");
            Assert.Equal(codec == AudioCodec.Pcm16, (activeClient.HostCapabilities & AudioCapabilities.Pcm16) != 0);
            Assert.Equal(codec == AudioCodec.ImaAdpcm, (activeClient.HostCapabilities & AudioCapabilities.ImaAdpcm) != 0);

            bool reached = targetReached.Wait(TimeSpan.FromSeconds(10));
            if (!reached || callbackError is not null)
            {
                throw new Xunit.Sdk.XunitException(
                    $"E2E audio [{label}] did not deliver {targetFrames} frames: reached={reached}, " +
                    $"collected={SafeCount(frames, frameGate)}, rx={activeClient.AudioPacketsReceived}, " +
                    $"delivered={activeClient.AudioFramesDelivered}, decodeErrors={activeClient.AudioDecodeErrors}, callbackError={callbackError}");
            }
            Assert.Null(callbackError);

            List<ReceivedAudioFrame> captured;
            lock (frameGate)
                captured = frames.ToList();
            Assert.Equal(targetFrames, captured.Count);

            // 1) 100% arrival and contiguous sequence numbers from the first received frame.
            for (int i = 1; i < captured.Count; i++)
                Assert.Equal(captured[i - 1].Seq + 1, captured[i].Seq);
            Assert.NotNull(snapshotAtTarget);
            Assert.Equal(targetFrames, snapshotAtTarget!.FramesDelivered);
            Assert.True(snapshotAtTarget.PacketsReceived >= targetFrames);
            Assert.Equal(0, snapshotAtTarget.LateDropped);
            Assert.Equal(0, snapshotAtTarget.OverflowDropped);
            Assert.Equal(0, snapshotAtTarget.DuplicateDropped);
            Assert.Equal(0, snapshotAtTarget.Underruns);
            Assert.Equal(0, snapshotAtTarget.DecodeErrors);
            Assert.Equal(0, snapshotAtTarget.Rejected);
            Assert.Equal(4, snapshotAtTarget.BufferMaxFrames);
            Assert.InRange(snapshotAtTarget.BufferCount, 0, 4);

            // 2) Host / wire / viewer codec telemetry.
            Assert.True(host.AudioFramesCaptured >= targetFrames);
            Assert.True(host.AudioFramesSent >= targetFrames);
            Assert.Equal(0L, host.AudioFramesDropped);
            Assert.True(host.CapturedAudioCodec == codec);
            Assert.True(activeClient.LastAudioCodec == codec);
            Assert.True(activeClient.AudioFramesDelivered >= targetFrames);
            Assert.Equal(0L, activeClient.AudioDecodeErrors);
            Assert.Equal(0L, activeClient.AudioCallbackErrors);
            Assert.Equal(0L, activeClient.AudioRejectedPackets);
            Assert.Equal(0L, activeClient.AudioLateDropped);
            Assert.Equal(0L, activeClient.AudioOverflowDropped);
            Assert.Equal(0L, activeClient.AudioUnderruns);
            Assert.Equal(48000u, activeClient.LastAudioSampleRate);
            Assert.Equal(2, activeClient.LastAudioChannels);
            Assert.Equal((byte)(codec == AudioCodec.Pcm16 ? 5 : 10), activeClient.LastAudioFrameDurationMs);
            Assert.Equal(codec == AudioCodec.Pcm16 ? 960 : 488, activeClient.LastAudioWirePayloadBytes);
            ViewerStats stats = activeClient.GetStats();
            Assert.True(stats.AudioPacketsReceived >= targetFrames);
            Assert.True(stats.AudioFramesDelivered >= targetFrames);
            Assert.Equal(0, stats.AudioLateDropped);
            Assert.Equal(0, stats.AudioOverflowDropped);
            Assert.Equal(0, stats.AudioUnderruns);
            Assert.Equal(0, stats.AudioDecodeErrors);

            // 3) 440 Hz / 880 Hz stereo sine is restored with correct energy, phase and channel separation.
            WaveformStats wave = AnalyzeWaveform(captured, samplesPerChannel);
            Assert.True(wave.LeftCorrelation > 0.95, $"{label} left correlation {wave.LeftCorrelation:F4} too low.");
            Assert.True(wave.RightCorrelation > 0.95, $"{label} right correlation {wave.RightCorrelation:F4} too low.");
            Assert.True(wave.CrossLeftAt880 < 0.25, $"{label} left channel leaks 880 Hz: {wave.CrossLeftAt880:F4}");
            Assert.True(wave.CrossRightAt440 < 0.25, $"{label} right channel leaks 440 Hz: {wave.CrossRightAt440:F4}");
            Assert.InRange(wave.LeftRms, 8000.0, 9000.0);
            Assert.InRange(wave.RightRms, 8000.0, 9000.0);
            if (codec == AudioCodec.ImaAdpcm)
            {
                Assert.True(wave.LeftSnrDb > 28.0, $"Decoded left SNR {wave.LeftSnrDb:F2} dB must exceed 28 dB.");
                Assert.True(wave.RightSnrDb > 28.0, $"Decoded right SNR {wave.RightSnrDb:F2} dB must exceed 28 dB.");
            }
            else
            {
                Assert.True(wave.LeftSnrDb > 60.0);
                Assert.True(wave.RightSnrDb > 60.0);
            }
            Assert.Equal(1f, sink.Volume); // default sink volume is unity
            Assert.Equal(48000u, (uint)sink.SampleRateSeen);
            Assert.Equal(2, sink.ChannelsSeen);
            Assert.True(sink.AudibleFrames >= targetFrames * samplesPerChannel);

            // 4) End-to-end delivery latency from source frame emission to viewer callback (tick-exact).
            List<double> latenciesMs = new List<double>();
            foreach (ReceivedAudioFrame frame in captured)
            {
                Assert.True(synthetic.TryGetFrameEmitTicks(frame.Seq, out long emitTicks));
                double latencyMs = (frame.RecvTicks - emitTicks) * 1000.0 / Stopwatch.Frequency;
                Assert.True(latencyMs >= 0, $"Negative audio latency {latencyMs} ms for seq {frame.Seq}.");
                latenciesMs.Add(latencyMs);
            }
            latenciesMs.Sort();
            double p50 = Percentile(latenciesMs, 50);
            double p99 = Percentile(latenciesMs, 99);
            Assert.True(p50 < 25.0, $"{label} audio P50 latency {p50:F3} ms exceeds 25 ms.");
            Assert.True(p99 < 25.0, $"{label} audio P99 latency {p99:F3} ms exceeds 25 ms.");

            // 5) Mute toggle: muting the sink stops audible frames immediately while the Ch3 stream keeps
            //    flowing (client counters advance); unmuting resumes audible playback with no reconnect.
            sink.Muted = true;
            long callsAtMute = sink.WriteCalls;
            WaitUntil(() => sink.WriteCalls >= callsAtMute + 2, 3000, $"{label}: audio stream stopped flowing after mute.");
            long audibleAtMute = sink.AudibleFrames;
            long mutedAtMute = sink.MutedFrames;
            long receivedAtMute = activeClient.AudioPacketsReceived;
            long muteFramesToWait = codec == AudioCodec.Pcm16 ? 20 : 10;
            WaitUntil(() => sink.MutedFrames >= mutedAtMute + muteFramesToWait * samplesPerChannel, 4000, $"{label}: muted sink did not receive more frames.");
            Assert.Equal(audibleAtMute, sink.AudibleFrames);
            Assert.True(activeClient.AudioPacketsReceived > receivedAtMute, $"{label}: client should keep receiving Ch3 while locally muted.");
            Assert.True(activeClient.AudioFramesDelivered > targetFrames);

            sink.Muted = false;
            long audibleBeforeUnmute = sink.AudibleFrames;
            WaitUntil(() => sink.AudibleFrames >= audibleBeforeUnmute + 10L * samplesPerChannel, 4000, $"{label}: playback did not resume after unmute.");
            Assert.True(sink.AudibleFrames > audibleBeforeUnmute);

            string metricsPrefix = $"audio.{label}";
            _output.WriteLine(
                $"[{label}] frames={targetFrames} ({targetFrames * (codec == AudioCodec.Pcm16 ? 5 : 10)} ms) wirePayload={expectedWireBytes} B pcm/frame={expectedPcmBytesPerFrame} B " +
                $"corrL={wave.LeftCorrelation:F5} corrR={wave.RightCorrelation:F5} snrL={wave.LeftSnrDb:F2} dB snrR={wave.RightSnrDb:F2} dB rmsL={wave.LeftRms:F1} rmsR={wave.RightRms:F1} " +
                $"e2eP50={p50:F3} ms e2eP99={p99:F3} ms rx={snapshotAtTarget.PacketsReceived} hostSent={host.AudioFramesSent} muteToggle=ok");

            Metrics.Record($"{metricsPrefix}.framesDelivered", targetFrames.ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"{metricsPrefix}.durationMs", (targetFrames * (codec == AudioCodec.Pcm16 ? 5 : 10)).ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"{metricsPrefix}.wirePayloadBytes", expectedWireBytes.ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"{metricsPrefix}.pcmBytesPerFrame", expectedPcmBytesPerFrame.ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"{metricsPrefix}.packetsReceived", snapshotAtTarget.PacketsReceived.ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"{metricsPrefix}.hostFramesSent", host.AudioFramesSent.ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"{metricsPrefix}.lateDropped", activeClient.AudioLateDropped.ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"{metricsPrefix}.overflowDropped", activeClient.AudioOverflowDropped.ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"{metricsPrefix}.underruns", activeClient.AudioUnderruns.ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"{metricsPrefix}.decodeErrors", activeClient.AudioDecodeErrors.ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"{metricsPrefix}.correlationLeft", wave.LeftCorrelation.ToString("F5", CultureInfo.InvariantCulture));
            Metrics.Record($"{metricsPrefix}.correlationRight", wave.RightCorrelation.ToString("F5", CultureInfo.InvariantCulture));
            Metrics.Record($"{metricsPrefix}.snrLeftDb", wave.LeftSnrDb.ToString("F2", CultureInfo.InvariantCulture));
            Metrics.Record($"{metricsPrefix}.snrRightDb", wave.RightSnrDb.ToString("F2", CultureInfo.InvariantCulture));
            Metrics.Record($"{metricsPrefix}.rmsLeft", wave.LeftRms.ToString("F1", CultureInfo.InvariantCulture));
            Metrics.Record($"{metricsPrefix}.rmsRight", wave.RightRms.ToString("F1", CultureInfo.InvariantCulture));
            Metrics.Record($"{metricsPrefix}.e2eLatencyP50Ms", F(p50));
            Metrics.Record($"{metricsPrefix}.e2eLatencyP99Ms", F(p99));
            Metrics.Record($"{metricsPrefix}.e2eLatencyMaxMs", F(latenciesMs[^1]));
            Metrics.Record($"{metricsPrefix}.e2eLatencySamples", latenciesMs.Count.ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"{metricsPrefix}.muteToggle", "audible=stopped_during_mute;stream=continued;resumed_after_unmute");
            Metrics.Record($"{metricsPrefix}.audioMetricsFile", Metrics.FilePath);
        }
        finally
        {
            try { client?.Dispose(); } catch { }
            try { sink.Dispose(); } catch { }
            try { host?.Dispose(); } catch { }
            // If host construction failed before ownership transfer, dispose the stand-alone sources.
            if (host is null)
            {
                try { source?.Dispose(); } catch { }
                try { video?.Dispose(); } catch { }
            }
        }
    }

    private static int SafeCount(List<ReceivedAudioFrame> frames, object gate)
    {
        lock (gate)
            return frames.Count;
    }

    // ---------------------------------------------------------------------
    // 5% random packet loss test through a real UDP loss relay
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("Pcm16")]
    [InlineData("ImaAdpcm")]
    public void EndToEnd_5PercentRandomAudioLoss_JitterSkipsGaps_KeepsPlaying_NoStall_NoUnboundedBacklog(string codecName)
    {
        AudioCodec codec = codecName == "ImaAdpcm" ? AudioCodec.ImaAdpcm : AudioCodec.Pcm16;
        string label = codec == AudioCodec.Pcm16 ? "pcm16" : "adpcm";
        int samplesPerChannel = codec == AudioCodec.Pcm16 ? 240 : 480;
        int frameDurationMs = codec == AudioCodec.Pcm16 ? 5 : 10;
        int targetDelivered = codec == AudioCodec.Pcm16 ? 150 : 75; // ~0.8 s of audio at 5% loss
        const double lossRate = 0.05;

        var synthetic = new SyntheticAudioCaptureSource(codec);
        IAudioCaptureSource? source = synthetic;
        var video = new IdleVideoCaptureSource();
        var sink = new MockAudioPlaybackSink();
        NativeStreamHost? host = null;
        UdpLossRelay? relay = null;
        NativeStreamViewerClient? client = null;

        try
        {
            host = new NativeStreamHost(video, new NullHostInjector(), udpPort: 0, options: null, audioCaptureSource: source);
            video = null!;
            source = null!;
            host.RegisterSession(SessionId, SessionKey, new HostSessionOptions { AllowAudio = true, AudioCodec = codec });
            host.Start();

            relay = new UdpLossRelay(host.Port, lossRate, seed: 20261219);

            var frames = new List<ReceivedAudioFrame>(targetDelivered + 4);
            var frameGate = new object();
            var targetReached = new ManualResetEventSlim(false);
            Exception? callbackError = null;
            AudioStatsSnapshot? snapshotAtTarget = null;

            client = new NativeStreamViewerClient(
                new IPEndPoint(IPAddress.Loopback, relay.RelayPort), SessionId, SessionKey,
                new ViewerClientOptions
                {
                    Width = 320,
                    Height = 180,
                    Fps = 30,
                    TargetBitrateKbps = 2000,
                    PingIntervalMs = 200,
                    AudioEnabled = true,
                });
            NativeStreamViewerClient activeClient = client;

            activeClient.OnAudioFrame = (ReadOnlySpan<byte> pcm16, uint sampleRate, byte channels, uint audioSeq) =>
            {
                try
                {
                    long recvTicks = Stopwatch.GetTimestamp();
                    sink.WritePcm16(pcm16, sampleRate, channels);
                    if (pcm16.Length != samplesPerChannel * 2 * sizeof(short) || sampleRate != 48000 || channels != 2)
                    {
                        callbackError = new Xunit.Sdk.XunitException(
                            $"Unexpected audio frame: bytes={pcm16.Length} rate={sampleRate} channels={channels} seq={audioSeq}");
                        targetReached.Set();
                        return;
                    }
                    lock (frameGate)
                    {
                        if (frames.Count < targetDelivered)
                        {
                            frames.Add(new ReceivedAudioFrame
                            {
                                Seq = audioSeq,
                                Pcm = pcm16.ToArray(),
                                SampleRate = sampleRate,
                                Channels = channels,
                                RecvTicks = recvTicks,
                            });
                            if (frames.Count == targetDelivered)
                            {
                                snapshotAtTarget = new AudioStatsSnapshot
                                {
                                    PacketsReceived = activeClient.AudioPacketsReceived,
                                    FramesDelivered = activeClient.AudioFramesDelivered,
                                    LateDropped = activeClient.AudioLateDropped,
                                    OverflowDropped = activeClient.AudioOverflowDropped,
                                    DuplicateDropped = activeClient.AudioDuplicateDropped,
                                    Underruns = activeClient.AudioUnderruns,
                                    DecodeErrors = activeClient.AudioDecodeErrors,
                                    Rejected = activeClient.AudioRejectedPackets,
                                    BufferCount = activeClient.AudioJitterBufferCount,
                                    BufferMaxFrames = activeClient.AudioJitterMaxFrames,
                                };
                                targetReached.Set();
                            }
                        }
                    }
                }
                catch (Exception error)
                {
                    callbackError = error;
                    targetReached.Set();
                }
            };

            activeClient.Connect(TimeSpan.FromSeconds(10));
            Assert.True(activeClient.Connected);
            bool reached = targetReached.Wait(TimeSpan.FromSeconds(10));
            if (!reached || callbackError is not null)
            {
                throw new Xunit.Sdk.XunitException(
                    $"Loss E2E audio [{label}] stalled before {targetDelivered} frames: reached={reached}, " +
                    $"collected={SafeCount(frames, frameGate)}, rx={activeClient.AudioPacketsReceived}, delivered={activeClient.AudioFramesDelivered}, " +
                    $"underruns={activeClient.AudioUnderruns}, buffer={activeClient.AudioJitterBufferCount}, relayDropped={relay.DroppedAudioPackets}, callbackError={callbackError}");
            }
            Assert.Null(callbackError);

            List<ReceivedAudioFrame> captured;
            lock (frameGate)
                captured = frames.ToList();
            Assert.Equal(targetDelivered, captured.Count);

            // Relay really dropped ~5% of Ch3 audio datagrams (and never dropped control/video).
            long relayDropped = relay.DroppedAudioPackets;
            long relayForwarded = relay.ForwardedAudioPackets;
            _output.WriteLine($"[{label}] loss relay: dropped={relayDropped} forwarded={relayForwarded} rate={(double)relayDropped / Math.Max(1, relayDropped + relayForwarded):P2}");
            Assert.True(relayDropped >= 1, $"Relay did not drop any of the {relayForwarded + relayDropped} Ch3 audio packets.");
            Assert.InRange((double)relayDropped / (relayDropped + relayForwarded), 0.015, 0.12);

            // Delivered frames are strictly increasing and contain visible sequence gaps where packets were lost.
            int gapFrames = 0;
            int gapEvents = 0;
            for (int i = 1; i < captured.Count; i++)
            {
                long diff = (long)captured[i].Seq - captured[i - 1].Seq;
                Assert.True(diff > 0, $"Non-increasing audio sequence at index {i}: {captured[i - 1].Seq} -> {captured[i].Seq}");
                if (diff > 1)
                {
                    gapFrames += (int)(diff - 1);
                    gapEvents++;
                }
            }
            Assert.True(gapEvents >= 1, "Expected at least one missing-sequence gap from the 5% relay loss.");
            Assert.True(gapFrames >= 1);
            Assert.True(gapFrames <= relayDropped, $"Gap frames {gapFrames} exceed relay drops {relayDropped}.");

            // Jitter buffer skipped every gap and kept delivering; never stalled, never accumulated backlog.
            Assert.NotNull(snapshotAtTarget);
            AudioStatsSnapshot snapshot = snapshotAtTarget!;
            Assert.Equal(targetDelivered, snapshot.FramesDelivered);
            Assert.True(snapshot.PacketsReceived >= targetDelivered);
            Assert.True(snapshot.Underruns >= 1, "Expected AudioUnderruns to record skipped gap(s).");
            Assert.InRange(snapshot.Underruns, 1, gapFrames);
            Assert.Equal(0, snapshot.OverflowDropped);
            Assert.Equal(0, snapshot.LateDropped);
            Assert.Equal(0, snapshot.DuplicateDropped);
            Assert.Equal(0, snapshot.DecodeErrors);
            Assert.Equal(0, snapshot.Rejected);
            Assert.Equal(4, snapshot.BufferMaxFrames);
            Assert.InRange(snapshot.BufferCount, 0, 4);
            ViewerStats stats = activeClient.GetStats();
            Assert.Equal(0, stats.AudioLateDropped);
            Assert.Equal(0, stats.AudioOverflowDropped);
            Assert.True(stats.AudioUnderruns >= 1);
            Assert.Equal(0L, activeClient.AudioDecodeErrors);

            // Playback continued smoothly after gaps with the correct 440/880 Hz tone and phase.
            WaveformStats wave = AnalyzeWaveform(captured, samplesPerChannel);
            Assert.True(wave.LeftCorrelation > 0.95, $"{label} loss run left correlation {wave.LeftCorrelation:F4} too low.");
            Assert.True(wave.RightCorrelation > 0.95, $"{label} loss run right correlation {wave.RightCorrelation:F4} too low.");
            Assert.InRange(wave.LeftRms, 8000.0, 9000.0);
            Assert.InRange(wave.RightRms, 8000.0, 9000.0);
            Assert.True(sink.AudibleFrames >= targetDelivered * samplesPerChannel);

            List<double> latenciesMs = new List<double>();
            foreach (ReceivedAudioFrame frame in captured)
            {
                Assert.True(synthetic.TryGetFrameEmitTicks(frame.Seq, out long emitTicks));
                double latencyMs = (frame.RecvTicks - emitTicks) * 1000.0 / Stopwatch.Frequency;
                Assert.True(latencyMs >= 0);
                latenciesMs.Add(latencyMs);
            }
            latenciesMs.Sort();
            double p50 = Percentile(latenciesMs, 50);
            double p99 = Percentile(latenciesMs, 99);

            _output.WriteLine(
                $"[{label} +5% loss] delivered={targetDelivered} hostSent={host.AudioFramesSent} relayDropped={relayDropped} gapEvents={gapEvents} gapFrames={gapFrames} " +
                $"underruns={snapshot.Underruns} lateDropped={snapshot.LateDropped} overflowDropped={snapshot.OverflowDropped} bufferAtEnd={snapshot.BufferCount}/{snapshot.BufferMaxFrames} " +
                $"corrL={wave.LeftCorrelation:F5} corrR={wave.RightCorrelation:F5} e2eP50={p50:F3} ms e2eP99={p99:F3} ms");

            string prefix = $"audio.loss5.{label}";
            Metrics.Record($"{prefix}.framesDelivered", targetDelivered.ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"{prefix}.framesPerSecondTarget", (1000 / frameDurationMs).ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"{prefix}.relayDroppedAudioPackets", relayDropped.ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"{prefix}.relayForwardedAudioPackets", relayForwarded.ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"{prefix}.relayDropRateObserved", ((double)relayDropped / (relayDropped + relayForwarded)).ToString("P2", CultureInfo.InvariantCulture));
            Metrics.Record($"{prefix}.gapEventsSkipped", gapEvents.ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"{prefix}.gapFramesSkipped", gapFrames.ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"{prefix}.clientUnderruns", snapshot.Underruns.ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"{prefix}.lateDropped", snapshot.LateDropped.ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"{prefix}.overflowDropped", snapshot.OverflowDropped.ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"{prefix}.duplicateDropped", snapshot.DuplicateDropped.ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"{prefix}.decodeErrors", snapshot.DecodeErrors.ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"{prefix}.bufferCountAtTarget", snapshot.BufferCount.ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"{prefix}.bufferMaxFrames", snapshot.BufferMaxFrames.ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"{prefix}.correlationLeft", wave.LeftCorrelation.ToString("F5", CultureInfo.InvariantCulture));
            Metrics.Record($"{prefix}.correlationRight", wave.RightCorrelation.ToString("F5", CultureInfo.InvariantCulture));
            Metrics.Record($"{prefix}.e2eLatencyP50Ms", F(p50));
            Metrics.Record($"{prefix}.e2eLatencyP99Ms", F(p99));
            Metrics.Record($"{prefix}.stalled", "false");
        }
        finally
        {
            try { client?.Dispose(); } catch { }
            try { relay?.Dispose(); } catch { }
            try { sink.Dispose(); } catch { }
            try { host?.Dispose(); } catch { }
            if (host is null)
            {
                try { source?.Dispose(); } catch { }
                try { video?.Dispose(); } catch { }
            }
        }
    }

    // ---------------------------------------------------------------------
    // Host CLI wiring: --offscreen-test + explicit --audio adpcm uses synthetic source & streams Ch3
    // ---------------------------------------------------------------------

    [Fact]
    [Trait("Category", "HardwareGpu")]
    public async Task HostCli_OffscreenTest_ExplicitAudioAdpcm_UsesSyntheticSource_AdvertisesCapabilities_StreamsDecodedCh3_StopsCleanly()
    {
        string hostExe = ResolveHostExe();
        string keyHex = Convert.ToHexString(SessionKey);
        var startInfo = new ProcessStartInfo
        {
            FileName = hostExe,
            Arguments = $"--port 0 --session-id {SessionId} --session-key {keyHex} --fps 30 --bitrate-kbps 4000 --offscreen-test --audio adpcm",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using Process? process = Process.Start(startInfo);
        Assert.NotNull(process);
        try
        {
            using var readCts = new CancellationTokenSource(15000);
            string? json = await process!.StandardOutput.ReadLineAsync().WaitAsync(readCts.Token);
            Assert.False(string.IsNullOrEmpty(json), "Host CLI ready line was empty.");
            using JsonDocument document = JsonDocument.Parse(json!);
            JsonElement root = document.RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean());
            int port = root.GetProperty("port").GetInt32();
            Assert.True(port > 0);
            Assert.Equal("h264", root.GetProperty("codec").GetString());
            Assert.Equal("adpcm", root.GetProperty("audio").GetString());
            Assert.Equal(SessionId, root.GetProperty("sessionId").GetUInt32());

            var frames = new List<ReceivedAudioFrame>();
            var gate = new object();
            var receivedEnough = new ManualResetEventSlim(false);
            var sink = new MockAudioPlaybackSink();
            using var client = new NativeStreamViewerClient(
                new IPEndPoint(IPAddress.Loopback, port), SessionId, SessionKey,
                new ViewerClientOptions
                {
                    Width = 1920,
                    Height = 1080,
                    Fps = 30,
                    TargetBitrateKbps = 4000,
                    PingIntervalMs = 200,
                });
            client.OnAudioFrame = (ReadOnlySpan<byte> pcm16, uint sampleRate, byte channels, uint audioSeq) =>
            {
                sink.WritePcm16(pcm16, sampleRate, channels);
                lock (gate)
                {
                    if (frames.Count < 5)
                    {
                        frames.Add(new ReceivedAudioFrame
                        {
                            Seq = audioSeq,
                            Pcm = pcm16.ToArray(),
                            SampleRate = sampleRate,
                            Channels = channels,
                        });
                        if (frames.Count == 5)
                            receivedEnough.Set();
                    }
                }
            };

            client.Connect(TimeSpan.FromSeconds(10));
            Assert.False(client.HostSupportsAudioPcm16, "CLI host with IMA-ADPCM audio must not advertise AudioPcm16.");
            Assert.True(client.HostSupportsAudioImaAdpcm, "CLI host with IMA-ADPCM audio did not advertise AudioImaAdpcm.");
            Assert.True(receivedEnough.Wait(TimeSpan.FromSeconds(6)), "CLI host did not stream 5 decoded IMA-ADPCM Ch3 frames.");
            List<ReceivedAudioFrame> captured;
            lock (gate)
                captured = frames.ToList();
            Assert.Equal(5, captured.Count);
            for (int i = 0; i < captured.Count; i++)
            {
                Assert.Equal(1920, captured[i].Pcm.Length); // 10 ms * 48 kHz * 2 ch * 16-bit decoded from 488-byte ADPCM
                Assert.Equal(48000u, captured[i].SampleRate);
                Assert.Equal((byte)2, captured[i].Channels);
                if (i > 0)
                    Assert.Equal(captured[i - 1].Seq + 1, captured[i].Seq);
            }
            Assert.True(sink.AudibleFrames >= 5 * 480);

            await process.StandardInput.WriteLineAsync("stop");
            await process.StandardInput.FlushAsync();
            using var exitCts = new CancellationTokenSource(10000);
            await process.WaitForExitAsync(exitCts.Token);
            Assert.Equal(0, process.ExitCode);
            string stderr = await process.StandardError.ReadToEndAsync();
            Assert.Equal(string.Empty, stderr);
            _output.WriteLine($"Host CLI ready JSON: {json}; decoded audio frames={captured.Count}; exitCode={process.ExitCode}");
            Metrics.Record("audio.cli.readyJson", json!);
            Metrics.Record("audio.cli.decodedAudioFrames", captured.Count.ToString(CultureInfo.InvariantCulture));
            Metrics.Record("audio.cli.exitCode", process.ExitCode.ToString(CultureInfo.InvariantCulture));
        }
        finally
        {
            if (process is not null && !process.HasExited)
            {
                try
                {
                    process.Kill(true);
                }
                catch
                {
                    // Best effort cleanup for a failed test.
                }
            }
        }
    }

    private static string ResolveHostExe()
    {
        string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        string[] parts = baseDir.Split(Path.DirectorySeparatorChar);
        int binIndex = Array.LastIndexOf(parts, "bin");
        string config = binIndex >= 0 && binIndex + 1 < parts.Length ? parts[binIndex + 1] : "Release";
        string hostExe = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..",
            "NexDesk.Stream.Host", "bin", config, "net6.0-windows", "NexDesk.Stream.Host.exe"));
        if (!File.Exists(hostExe))
            hostExe = Path.Combine(baseDir, "NexDesk.Stream.Host.exe");
        Assert.True(File.Exists(hostExe), $"Host CLI executable not found at {hostExe}");
        return hostExe;
    }

    // ---------------------------------------------------------------------
    // Signal analysis helpers
    // ---------------------------------------------------------------------

    private readonly struct WaveformStats
    {
        public double LeftCorrelation { get; init; }
        public double RightCorrelation { get; init; }
        public double CrossLeftAt880 { get; init; }
        public double CrossRightAt440 { get; init; }
        public double LeftRms { get; init; }
        public double RightRms { get; init; }
        public double LeftSnrDb { get; init; }
        public double RightSnrDb { get; init; }
    }

    private static WaveformStats AnalyzeWaveform(List<ReceivedAudioFrame> frames, int samplesPerChannel)
    {
        double twoPi = Math.PI * 2.0;
        double refL2 = 0, refR2 = 0, sigL2 = 0, sigR2 = 0, prodL = 0, prodR = 0;
        double crossLwithR = 0, crossRwithL = 0;
        double errL2 = 0, errR2 = 0, idealL2 = 0, idealR2 = 0;
        double rmsLSum = 0, rmsRSum = 0;
        long sampleCount = 0;
        double idealScale = SyntheticAudioCaptureSource.DefaultAmplitude / 32768.0;

        foreach (ReceivedAudioFrame frame in frames)
        {
            long baseSampleIndex = ((long)frame.Seq - 1) * samplesPerChannel;
            for (int i = 0; i < samplesPerChannel; i++)
            {
                double t = (baseSampleIndex + i) / 48000.0;
                double idealL = Math.Sin(twoPi * SyntheticAudioCaptureSource.LeftToneHz * t);
                double idealR = Math.Sin(twoPi * SyntheticAudioCaptureSource.RightToneHz * t);
                int rawL = BinaryPrimitives.ReadInt16LittleEndian(frame.Pcm.AsSpan(i * 4, 2));
                int rawR = BinaryPrimitives.ReadInt16LittleEndian(frame.Pcm.AsSpan(i * 4 + 2, 2));
                double sigL = rawL / 32768.0;
                double sigR = rawR / 32768.0;

                refL2 += idealL * idealL;
                refR2 += idealR * idealR;
                sigL2 += sigL * sigL;
                sigR2 += sigR * sigR;
                prodL += idealL * sigL;
                prodR += idealR * sigR;
                crossLwithR += idealR * sigL;
                crossRwithL += idealL * sigR;

                double scaledL = idealScale * idealL;
                double scaledR = idealScale * idealR;
                idealL2 += scaledL * scaledL;
                idealR2 += scaledR * scaledR;
                errL2 += (sigL - scaledL) * (sigL - scaledL);
                errR2 += (sigR - scaledR) * (sigR - scaledR);
                rmsLSum += (double)rawL * rawL;
                rmsRSum += (double)rawR * rawR;
                sampleCount++;
            }
        }

        double eps = 1e-30;
        return new WaveformStats
        {
            LeftCorrelation = prodL / Math.Sqrt(Math.Max(eps, refL2 * sigL2)),
            RightCorrelation = prodR / Math.Sqrt(Math.Max(eps, refR2 * sigR2)),
            CrossLeftAt880 = crossLwithR / Math.Sqrt(Math.Max(eps, refR2 * sigL2)),
            CrossRightAt440 = crossRwithL / Math.Sqrt(Math.Max(eps, refL2 * sigR2)),
            LeftRms = Math.Sqrt(rmsLSum / Math.Max(1, sampleCount)),
            RightRms = Math.Sqrt(rmsRSum / Math.Max(1, sampleCount)),
            LeftSnrDb = 10.0 * Math.Log10(Math.Max(eps, idealL2) / Math.Max(eps, errL2)),
            RightSnrDb = 10.0 * Math.Log10(Math.Max(eps, idealR2) / Math.Max(eps, errR2)),
        };
    }

    // ---------------------------------------------------------------------
    // UDP loss relay: real sockets, drops a random 5% of host -> viewer Ch3 datagrams
    // ---------------------------------------------------------------------

    private sealed class UdpLossRelay : IDisposable
    {
        private readonly Socket _downstream; // viewer connects here; relay learns the viewer endpoint
        private readonly Socket _upstream;   // relay's own endpoint facing the host
        private readonly IPEndPoint _hostEndPoint;
        private readonly double _lossRate;
        private readonly Random _random;
        private readonly Thread _clientToHostThread;
        private readonly Thread _hostToClientThread;
        private volatile IPEndPoint? _clientEndpoint;
        private int _disposed;
        private long _droppedAudioPackets;
        private long _forwardedAudioPackets;

        public UdpLossRelay(int hostPort, double lossRate, int seed)
        {
            _hostEndPoint = new IPEndPoint(IPAddress.Loopback, hostPort);
            _lossRate = lossRate;
            _random = new Random(seed);

            _downstream = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _downstream.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _downstream.ReceiveBufferSize = 256 * 1024;
            RelayPort = ((IPEndPoint)_downstream.LocalEndPoint!).Port;

            _upstream = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _upstream.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _upstream.ReceiveBufferSize = 256 * 1024;

            _clientToHostThread = new Thread(ClientToHostLoop)
            {
                IsBackground = true,
                Name = "NexDesk.Test.UdpRelay.ClientToHost",
            };
            _hostToClientThread = new Thread(HostToClientLoop)
            {
                IsBackground = true,
                Name = "NexDesk.Test.UdpRelay.HostToClient",
            };
            _clientToHostThread.Start();
            _hostToClientThread.Start();
        }

        public int RelayPort { get; }
        public long DroppedAudioPackets => Interlocked.Read(ref _droppedAudioPackets);
        public long ForwardedAudioPackets => Interlocked.Read(ref _forwardedAudioPackets);

        private void ClientToHostLoop()
        {
            var buffer = new byte[2048];
            EndPoint remote = new IPEndPoint(IPAddress.Loopback, 0);
            try
            {
                while (Volatile.Read(ref _disposed) == 0)
                {
                    int received = _downstream.ReceiveFrom(buffer, ref remote);
                    if (received <= 0)
                        continue;
                    var client = (IPEndPoint)remote;
                    _clientEndpoint = new IPEndPoint(client.Address, client.Port);
                    _upstream.SendTo(buffer, 0, received, SocketFlags.None, _hostEndPoint);
                }
            }
            catch (SocketException)
            {
                // Socket closed during teardown.
            }
            catch (ObjectDisposedException)
            {
                // Socket closed during teardown.
            }
        }

        private void HostToClientLoop()
        {
            var buffer = new byte[2048];
            EndPoint remote = new IPEndPoint(IPAddress.Loopback, 0);
            try
            {
                while (Volatile.Read(ref _disposed) == 0)
                {
                    int received = _upstream.ReceiveFrom(buffer, ref remote);
                    if (received <= 0)
                        continue;
                    IPEndPoint? client = _clientEndpoint;
                    if (client is null)
                        continue;
                    bool isAudio = received >= 4 && buffer[3] == (byte)StreamChannel.Audio;
                    if (isAudio)
                    {
                        if (_random.NextDouble() < _lossRate)
                        {
                            Interlocked.Increment(ref _droppedAudioPackets);
                            continue;
                        }
                        Interlocked.Increment(ref _forwardedAudioPackets);
                    }
                    _downstream.SendTo(buffer, 0, received, SocketFlags.None, client);
                }
            }
            catch (SocketException)
            {
                // Socket closed during teardown.
            }
            catch (ObjectDisposedException)
            {
                // Socket closed during teardown.
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            try { _downstream.Close(); } catch { }
            try { _upstream.Close(); } catch { }
            try { _clientToHostThread.Join(1000); } catch { }
            try { _hostToClientThread.Join(1000); } catch { }
            try { _downstream.Dispose(); } catch { }
            try { _upstream.Dispose(); } catch { }
        }
    }
}
