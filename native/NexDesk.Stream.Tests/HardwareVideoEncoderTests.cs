using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexDesk.Stream.Core;
using NexDesk.Stream.Host;
using Xunit;
using Xunit.Abstractions;

namespace NexDesk.Stream.Tests;

[Trait("Category", "HardwareGpu")]
public sealed class HardwareVideoEncoderTests
{
    private readonly ITestOutputHelper _output;

    public HardwareVideoEncoderTests(ITestOutputHelper output) => _output = output;

    private sealed class EncodedFrameRecord
    {
        public uint FrameId;
        public bool IsKeyFrame;
        public bool IsHevc;
        public uint TimestampUs;
        public double LatencyMs;
        public int Bytes;
        public byte[] Data = Array.Empty<byte>();
        public List<byte> NalHeaders = new();
    }

    /// <summary>Captures encoder frames and runs every one through VideoFecPacketizer + VideoFrameReassembler.</summary>
    private sealed class CaptureSink
    {
        private readonly VideoFecPacketizer _packetizer = new();
        private readonly VideoFrameReassembler _reassembler = new();
        private readonly Dictionary<uint, byte[]> _originals = new();
        private uint _nextFrameId = 1;
        private long _nowMs;

        public List<EncodedFrameRecord> Frames { get; } = new();
        public List<uint> ReassembledFrameIds { get; } = new();
        public int ByteMismatches { get; private set; }
        public int DroppedFrames { get; private set; }
        public int RejectedShards { get; private set; }

        public CaptureSink()
        {
            _reassembler.OnFrameCompleted = frame =>
            {
                if (_originals.TryGetValue(frame.FrameId, out byte[]? original) && frame.Data.SequenceEqual(original))
                    ReassembledFrameIds.Add(frame.FrameId);
                else
                    ByteMismatches++;
            };
            _reassembler.OnFrameDropped = (_, _) => DroppedFrames++;
        }

        public void OnEncoded(ReadOnlySpan<byte> annexBData, bool isKeyFrame, bool isHevc, uint timestampUs, double encodeLatencyMs)
        {
            uint frameId = _nextFrameId++;
            byte[] copy = annexBData.ToArray();
            Frames.Add(new EncodedFrameRecord
            {
                FrameId = frameId,
                IsKeyFrame = isKeyFrame,
                IsHevc = isHevc,
                TimestampUs = timestampUs,
                LatencyMs = encodeLatencyMs,
                Bytes = copy.Length,
                Data = copy,
                NalHeaders = ParseNalHeaders(annexBData),
            });
            _originals[frameId] = copy;
            _nowMs += 10;

            VideoFrameFlags flags = isKeyFrame ? VideoFrameFlags.KeyFrame : VideoFrameFlags.None;
            if (isHevc)
                flags |= VideoFrameFlags.Hevc;
            _packetizer.EmitShards(frameId, flags, timestampUs, annexBData, FeedShard);
        }

        private void FeedShard(in VideoShardHeader header, ReadOnlySpan<byte> shardData)
        {
            if (!_reassembler.AddShard(in header, shardData, _nowMs))
                RejectedShards++;
        }
    }

    private sealed class BenchmarkStats
    {
        public string GpuName = string.Empty;
        public string EncoderName = string.Empty;
        public bool UsesGpuSurface;
        public bool IsHardware;
        public bool IsAsync;
        public bool LowLatencyApplied;
        public bool BFramesDisabled;
        public bool CbrApplied;
        public bool GopConfigured;
        public int Frames;
        public int KeyFrames;
        public double LatencyP50Ms;
        public double LatencyP99Ms;
        public double LatencyAvgMs;
        public double LatencyMinMs;
        public double LatencyMaxMs;
        public double FirstFrameLatencyMs;
        public double SteadyP50Ms;
        public double SteadyP99Ms;
        public double AvgIdrBytes;
        public double AvgPBytes;
        public long PoolOverflow;
        public long PoolAcquires;
        public long PoolComBusySkips;
        public long EncodedFrames;
        public bool AllReassembled;
        public uint FirstTimestampUs;
        public uint LastTimestampUs;
    }

    private static List<byte> ParseNalHeaders(ReadOnlySpan<byte> data)
    {
        var headers = new List<byte>();
        int i = 0;
        int payloadStart = -1;
        while (i + 2 < data.Length)
        {
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1)
            {
                if (payloadStart >= 0 && payloadStart < data.Length)
                    headers.Add(data[payloadStart]);
                i += 3;
                payloadStart = i;
            }
            else
            {
                i++;
            }
        }
        if (payloadStart >= 0 && payloadStart < data.Length)
            headers.Add(data[payloadStart]);
        return headers;
    }

    private static List<int> H264NalTypes(EncodedFrameRecord frame) => frame.NalHeaders.Select(h => h & 0x1F).ToList();

    private static List<int> HevcNalTypes(EncodedFrameRecord frame) => frame.NalHeaders.Select(h => (h >> 1) & 0x3F).ToList();

    private static void AssertAnnexBStartsWithStartCode(byte[] data)
    {
        Assert.True(data.Length > 4);
        Assert.Equal(0, data[0]);
        Assert.Equal(0, data[1]);
        Assert.Equal(0, data[2]);
        Assert.Equal(1, data[3]);
    }

    private static void AssertH264KeyframeHasParameterSets(EncodedFrameRecord frame)
    {
        AssertAnnexBStartsWithStartCode(frame.Data);
        List<int> types = H264NalTypes(frame);
        Assert.True(types.Count >= 3, $"Expected SPS/PPS/IDR NAL units, got: {string.Join(',', types)}");
        Assert.Equal(7, types[0]); // SPS first
        int ppsIndex = types.IndexOf(8);
        int idrIndex = types.IndexOf(5);
        Assert.True(ppsIndex > 0, $"PPS missing in keyframe NAL types: {string.Join(',', types)}");
        Assert.True(idrIndex > ppsIndex, $"IDR slice must follow SPS/PPS: {string.Join(',', types)}");
    }

    private static void AssertHevcKeyframeHasParameterSets(EncodedFrameRecord frame)
    {
        AssertAnnexBStartsWithStartCode(frame.Data);
        List<int> types = HevcNalTypes(frame);
        int vps = types.IndexOf(32);
        int sps = types.IndexOf(33);
        int pps = types.IndexOf(34);
        int idr = types.FindIndex(t => t is >= 16 and <= 21);
        Assert.True(vps >= 0, $"VPS missing in HEVC keyframe NAL types: {string.Join(',', types)}");
        Assert.True(sps > vps, $"SPS must follow VPS: {string.Join(',', types)}");
        Assert.True(pps > sps, $"PPS must follow SPS: {string.Join(',', types)}");
        Assert.True(idr > pps, $"HEVC IRAP/IDR slice must follow VPS/SPS/PPS: {string.Join(',', types)}");
    }

    private static double Percentile(List<double> sorted, double percentile)
    {
        if (sorted.Count == 0)
            return 0;
        int index = (int)Math.Ceiling(percentile / 100.0 * sorted.Count) - 1;
        index = Math.Clamp(index, 0, sorted.Count - 1);
        return sorted[index];
    }

    private BenchmarkStats RunBenchmark(int fps, int frames, int bitrate = 8_000_000)
    {
        using var capturer = new OffscreenPatternCapturer(new OffscreenPatternOptions
        {
            Width = 1920,
            Height = 1080,
            Fps = fps,
            Bitrate = bitrate,
            Codec = VideoCodecKind.H264,
        });
        var sink = new CaptureSink();
        capturer.FrameEncoded = sink.OnEncoded;

        Assert.True(capturer.UsesGpuSurface, "Hardware encoder must use DXGI GPU surfaces (UsesGpuSurface == true).");
        Assert.True(capturer.IsHardware);
        Assert.Equal(VideoCodecKind.H264, capturer.ActualCodec);
        Assert.False(capturer.FellBackFromHevc);
        Assert.False(string.IsNullOrWhiteSpace(capturer.GpuName));
        Assert.False(string.IsNullOrWhiteSpace(capturer.EncoderName));
        Assert.True(capturer.Encoder.LowLatencyModeApplied, "CODECAPI_AVLowLatencyMode must be accepted by the hardware encoder.");
        Assert.True(capturer.Encoder.BFramesDisabled, "Zero B-frames (AVEncMPVDefaultBPictureCount=0) must be applied.");
        Assert.True(capturer.Encoder.RateControlCbrApplied, "CBR rate control mode must be applied.");

        int submitted = capturer.RunFrames(frames);
        Assert.Equal(frames, submitted);
        Assert.True(capturer.Encoder.Drain(TimeSpan.FromSeconds(3)), "Encoder did not drain all submitted frames.");
        Assert.Equal(frames, sink.Frames.Count);
        Assert.Equal(frames, capturer.Encoder.EncodedFrames);
        Assert.Equal(0, capturer.SurfacePool.OverflowAllocations);
        Assert.Equal(0, capturer.SurfacePool.OverflowActive);

        // First frame is an IDR keyframe carrying SPS + PPS before the IDR slice.
        Assert.True(sink.Frames[0].IsKeyFrame);
        Assert.False(sink.Frames[0].IsHevc);
        AssertH264KeyframeHasParameterSets(sink.Frames[0]);

        // Every emitted frame must be a valid Annex-B access unit; non-key frames must not be empty.
        Assert.All(sink.Frames, frame =>
        {
            AssertAnnexBStartsWithStartCode(frame.Data);
            Assert.False(frame.IsHevc);
            Assert.True(frame.Bytes > 0);
            Assert.NotEmpty(H264NalTypes(frame));
        });

        // Timestamps strictly increase.
        for (int i = 1; i < sink.Frames.Count; i++)
            Assert.True(sink.Frames[i].TimestampUs > sink.Frames[i - 1].TimestampUs, $"Timestamp did not increase at frame {i}.");

        // Every frame must survive FEC packetization and reassembly byte-exactly.
        Assert.Equal(frames, sink.ReassembledFrameIds.Count);
        Assert.Equal(0, sink.ByteMismatches);
        Assert.Equal(0, sink.DroppedFrames);
        Assert.Equal(0, sink.RejectedShards);
        Assert.Equal(Enumerable.Range(1, frames).Select(i => (uint)i).ToList(), sink.ReassembledFrameIds);

        var latencies = sink.Frames.Select(f => f.LatencyMs).OrderBy(v => v).ToList();
        var steadyLatencies = sink.Frames.Skip(1).Select(f => f.LatencyMs).OrderBy(v => v).ToList();
        var keyFrames = sink.Frames.Where(f => f.IsKeyFrame).ToList();
        var pFrames = sink.Frames.Where(f => !f.IsKeyFrame).ToList();
        Assert.NotEmpty(keyFrames);
        Assert.NotEmpty(steadyLatencies);

        var stats = new BenchmarkStats
        {
            GpuName = capturer.GpuName,
            EncoderName = capturer.EncoderName,
            UsesGpuSurface = capturer.UsesGpuSurface,
            IsHardware = capturer.IsHardware,
            IsAsync = capturer.Encoder.IsAsync,
            LowLatencyApplied = capturer.Encoder.LowLatencyModeApplied,
            BFramesDisabled = capturer.Encoder.BFramesDisabled,
            CbrApplied = capturer.Encoder.RateControlCbrApplied,
            GopConfigured = capturer.Encoder.GopConfigured,
            Frames = frames,
            KeyFrames = keyFrames.Count,
            LatencyP50Ms = Percentile(latencies, 50),
            LatencyP99Ms = Percentile(latencies, 99),
            LatencyAvgMs = latencies.Average(),
            LatencyMinMs = latencies.Min(),
            LatencyMaxMs = latencies.Max(),
            FirstFrameLatencyMs = sink.Frames[0].LatencyMs,
            SteadyP50Ms = Percentile(steadyLatencies, 50),
            SteadyP99Ms = Percentile(steadyLatencies, 99),
            AvgIdrBytes = keyFrames.Average(f => (double)f.Bytes),
            AvgPBytes = pFrames.Count > 0 ? pFrames.Average(f => (double)f.Bytes) : 0,
            PoolOverflow = capturer.SurfacePool.OverflowAllocations,
            PoolAcquires = capturer.SurfacePool.TotalAcquires,
            PoolComBusySkips = capturer.SurfacePool.ComBusySkips,
            EncodedFrames = capturer.Encoder.EncodedFrames,
            AllReassembled = sink.ReassembledFrameIds.Count == frames && sink.ByteMismatches == 0,
            FirstTimestampUs = sink.Frames[0].TimestampUs,
            LastTimestampUs = sink.Frames[frames - 1].TimestampUs,
        };
        Assert.True(stats.SteadyP99Ms < 25.0,
            $"Steady-state encode P99 {stats.SteadyP99Ms:F3} ms exceeds 25 ms (cold first frame {stats.FirstFrameLatencyMs:F3} ms).");
        return stats;
    }

    private void RecordAndPrint(BenchmarkStats stats, int fps)
    {
        string prefix = $"gpu.h264.{fps}fps";
        string lat = string.Create(CultureInfo.InvariantCulture,
            $"frames={stats.Frames} p50Ms={stats.LatencyP50Ms:F3} p99Ms={stats.LatencyP99Ms:F3} avgMs={stats.LatencyAvgMs:F3} minMs={stats.LatencyMinMs:F3} maxMs={stats.LatencyMaxMs:F3}");
        string steady = string.Create(CultureInfo.InvariantCulture,
            $"coldFirstFrameMs={stats.FirstFrameLatencyMs:F3} steadyP50Ms={stats.SteadyP50Ms:F3} steadyP99Ms={stats.SteadyP99Ms:F3} (steadyP99<25ms=true)");
        string bytes = string.Create(CultureInfo.InvariantCulture,
            $"keyFrames={stats.KeyFrames} avgIdrBytes={stats.AvgIdrBytes:F1} avgPBytes={stats.AvgPBytes:F1} poolOverflow={stats.PoolOverflow} poolAcquires={stats.PoolAcquires} comBusySkips={stats.PoolComBusySkips}");
        _output.WriteLine($"GPU={stats.GpuName} encoder='{stats.EncoderName}' async={stats.IsAsync} usesGpuSurface={stats.UsesGpuSurface} isHardware={stats.IsHardware}");
        _output.WriteLine($"lowLatency={stats.LowLatencyApplied} zeroBFrames={stats.BFramesDisabled} cbr={stats.CbrApplied} gopConfigured={stats.GopConfigured}");
        _output.WriteLine($"{fps}fps: {lat} | {bytes} | reassembled={stats.AllReassembled}");
        _output.WriteLine($"{fps}fps steady: {steady}");
        Metrics.Record("gpu.adapter", stats.GpuName);
        Metrics.Record("gpu.encoder.h264", stats.EncoderName);
        Metrics.Record("gpu.usesGpuSurface", stats.UsesGpuSurface ? "true" : "false");
        Metrics.Record("gpu.isHardware", stats.IsHardware ? "true" : "false");
        Metrics.Record("gpu.encoderAsync", stats.IsAsync ? "true" : "false");
        Metrics.Record("gpu.lowLatencyApplied", stats.LowLatencyApplied ? "true" : "false");
        Metrics.Record("gpu.zeroBFrames", stats.BFramesDisabled ? "true" : "false");
        Metrics.Record("gpu.cbrApplied", stats.CbrApplied ? "true" : "false");
        Metrics.Record($"{prefix}.frames", stats.Frames.ToString(CultureInfo.InvariantCulture));
        Metrics.Record($"{prefix}.latencyP50Ms", stats.LatencyP50Ms.ToString("F3", CultureInfo.InvariantCulture));
        Metrics.Record($"{prefix}.latencyP99Ms", stats.LatencyP99Ms.ToString("F3", CultureInfo.InvariantCulture));
        Metrics.Record($"{prefix}.latencyAvgMs", stats.LatencyAvgMs.ToString("F3", CultureInfo.InvariantCulture));
        Metrics.Record($"{prefix}.coldFirstFrameMs", stats.FirstFrameLatencyMs.ToString("F3", CultureInfo.InvariantCulture));
        Metrics.Record($"{prefix}.steadyP50Ms", stats.SteadyP50Ms.ToString("F3", CultureInfo.InvariantCulture));
        Metrics.Record($"{prefix}.steadyP99Ms", stats.SteadyP99Ms.ToString("F3", CultureInfo.InvariantCulture));
        Metrics.Record($"{prefix}.avgIdrBytes", stats.AvgIdrBytes.ToString("F1", CultureInfo.InvariantCulture));
        Metrics.Record($"{prefix}.avgPBytes", stats.AvgPBytes.ToString("F1", CultureInfo.InvariantCulture));
        Metrics.Record($"{prefix}.keyFrames", stats.KeyFrames.ToString(CultureInfo.InvariantCulture));
        Metrics.Record($"{prefix}.poolOverflow", stats.PoolOverflow.ToString(CultureInfo.InvariantCulture));
        Metrics.Record($"{prefix}.poolAcquires", stats.PoolAcquires.ToString(CultureInfo.InvariantCulture));
        Metrics.Record($"{prefix}.reassembledAllFrames", stats.AllReassembled ? "true" : "false");
    }

    [Fact]
    public void HardwareH264_Offscreen1920x1080_90FramesAt60Fps_RealGpuBenchmark()
    {
        BenchmarkStats stats = RunBenchmark(fps: 60, frames: 90);
        RecordAndPrint(stats, 60);
    }

    [Fact]
    public void HardwareH264_Offscreen1920x1080_90FramesAt120Fps_RealGpuBenchmark()
    {
        BenchmarkStats stats = RunBenchmark(fps: 120, frames: 90);
        RecordAndPrint(stats, 120);
    }

    [Fact]
    public void HardwareH264_RequestKeyframeAndTrySetBitrate_WorkAtRuntime()
    {
        using var capturer = new OffscreenPatternCapturer(new OffscreenPatternOptions
        {
            Width = 1920,
            Height = 1080,
            Fps = 60,
            Bitrate = 8_000_000,
            Codec = VideoCodecKind.H264,
        });
        var sink = new CaptureSink();
        capturer.FrameEncoded = sink.OnEncoded;

        Assert.True(capturer.UsesGpuSurface);
        Assert.Equal(30, capturer.RunFrames(30));
        Assert.True(capturer.Encoder.Drain(TimeSpan.FromSeconds(3)));
        int keyFramesBefore = sink.Frames.Count(f => f.IsKeyFrame);
        Assert.Equal(1, keyFramesBefore); // 2 second GOP at 60 fps => only the first frame is IDR
        Assert.True(sink.Frames[0].IsKeyFrame);

        // Runtime bitrate change must not throw and must update the encoder target.
        Assert.True(capturer.TrySetBitrate(6_000_000));
        Assert.Equal(6_000_000, capturer.Encoder.TargetBitrate);
        Assert.False(capturer.TrySetBitrate(50_000));
        Assert.False(capturer.TrySetBitrate(500_000_000));

        int beforeRequest = sink.Frames.Count;
        capturer.RequestKeyframe();
        Assert.Equal(6, capturer.RunFrames(6));
        Assert.True(capturer.Encoder.Drain(TimeSpan.FromSeconds(3)));
        List<EncodedFrameRecord> afterRequest = sink.Frames.Skip(beforeRequest).ToList();
        Assert.Equal(6, afterRequest.Count);

        // The very next encoded frame after RequestKeyframe() must be an IDR with SPS/PPS injected.
        Assert.True(afterRequest[0].IsKeyFrame, "The first frame after RequestKeyframe() must be an IDR keyframe.");
        AssertH264KeyframeHasParameterSets(afterRequest[0]);
        Assert.Contains(5, H264NalTypes(afterRequest[0]));
        Assert.True(capturer.Encoder.KeyframeRequestsApplied >= 2);
        Assert.Equal(2, sink.Frames.Count(f => f.IsKeyFrame));
        Assert.Equal(sink.Frames.Count(f => f.IsKeyFrame), capturer.Encoder.KeyFrames);

        // Change bitrate again mid-stream and keep encoding.
        Assert.True(capturer.TrySetBitrate(9_000_000));
        Assert.Equal(9_000_000, capturer.Encoder.TargetBitrate);
        Assert.Equal(4, capturer.RunFrames(4));
        Assert.True(capturer.Encoder.Drain(TimeSpan.FromSeconds(3)));

        Assert.Equal(40, sink.Frames.Count);
        Assert.Equal(0, sink.ByteMismatches);
        Assert.Equal(0, sink.DroppedFrames);
        Assert.Equal(0, sink.RejectedShards);
        Assert.Equal(Enumerable.Range(1, 40).Select(i => (uint)i).ToList(), sink.ReassembledFrameIds);
        Assert.Equal(0, capturer.SurfacePool.OverflowAllocations);
        Assert.Equal(40, capturer.SurfacePool.TotalReturns);
        Assert.Equal(40, capturer.SurfacePool.TotalAcquires);

        _output.WriteLine($"runtime control: requestKeyframe -> IDR at frame {beforeRequest + 1}, bitrate 8M->6M->9M accepted, reassembled=40/40, poolOverflow=0");
        Metrics.Record("gpu.h264.runtimeControl", "requestKeyframeNextFrameIdr=true bitrateChangeAccepted=true reassembled=40/40 poolOverflow=0");
    }

    [Fact]
    public void HardwareHevc_Request_UsesHardwareHevcOrFallsBackToH264()
    {
        using var capturer = new OffscreenPatternCapturer(new OffscreenPatternOptions
        {
            Width = 1920,
            Height = 1080,
            Fps = 60,
            Bitrate = 8_000_000,
            Codec = VideoCodecKind.Hevc,
        });
        var sink = new CaptureSink();
        capturer.FrameEncoded = sink.OnEncoded;

        Assert.True(capturer.UsesGpuSurface, "Even HEVC/fallback must use DXGI GPU surfaces.");
        Assert.True(capturer.IsHardware);
        Assert.Equal(12, capturer.RunFrames(12));
        Assert.True(capturer.Encoder.Drain(TimeSpan.FromSeconds(3)));
        Assert.Equal(12, sink.Frames.Count);
        Assert.Equal(0, sink.ByteMismatches);
        Assert.Equal(0, sink.DroppedFrames);
        Assert.Equal(12, sink.ReassembledFrameIds.Count);
        Assert.Equal(0, capturer.SurfacePool.OverflowAllocations);

        bool isHevc = capturer.ActualCodec == VideoCodecKind.Hevc;
        if (isHevc)
        {
            Assert.False(capturer.FellBackFromHevc);
            Assert.All(sink.Frames, frame => Assert.True(frame.IsHevc));
            Assert.True(sink.Frames[0].IsKeyFrame);
            AssertHevcKeyframeHasParameterSets(sink.Frames[0]);
        }
        else
        {
            Assert.True(capturer.FellBackFromHevc);
            Assert.All(sink.Frames, frame => Assert.False(frame.IsHevc));
            Assert.True(sink.Frames[0].IsKeyFrame);
            AssertH264KeyframeHasParameterSets(sink.Frames[0]);
        }

        string actual = isHevc ? "HEVC" : "H264 (fallback from HEVC request)";
        _output.WriteLine($"requested=HEVC actual={actual} encoder='{capturer.EncoderName}' gpu='{capturer.GpuName}' usesGpuSurface={capturer.UsesGpuSurface} reassembled=12/12");
        Metrics.Record("gpu.hevc.requested", "HEVC");
        Metrics.Record("gpu.hevc.actual", actual);
        Metrics.Record("gpu.hevc.encoder", capturer.EncoderName);
        Metrics.Record("gpu.hevc.reassembledAllFrames", "true");
    }

    [Fact]
    public void SampleTimeReservation_IsMonotonic64Bit_Across32BitProtocolTimestampWrap()
    {
        const int fps = 60;
        long nextSampleTime = 0;
        long previous = -1;
        bool crossedOldWrapBoundary = false;
        const long totalFrames = 300_000;

        for (long frame = 0; frame < totalFrames; frame++)
        {
            long sampleTime = HardwareVideoEncoder.ReserveSampleTime(ref nextSampleTime, fps);
            if (frame > 0)
                Assert.True(sampleTime > previous, $"64-bit SampleTime went backwards at frame {frame}: {sampleTime} <= {previous}");
            previous = sampleTime;
            // The legacy (long)uintTimestampUs * 10 formula wraps around this boundary (~71.6 min).
            if (sampleTime > (long)uint.MaxValue * 10L)
                crossedOldWrapBoundary = true;
        }

        Assert.True(crossedOldWrapBoundary);
        Assert.True(totalFrames * 1_000_000L / fps > uint.MaxValue);
        Assert.Equal(totalFrames * (10_000_000L / fps), nextSampleTime);
    }

    [Fact]
    public async Task HardwareEncoder_DisposeDuringActiveAsyncEncode_DoesNotCrashOrDeadlock()
    {
        using var capturer = new OffscreenPatternCapturer(new OffscreenPatternOptions
        {
            Width = 640,
            Height = 360,
            Fps = 60,
            Bitrate = 2_000_000,
            Codec = VideoCodecKind.H264,
        });
        Assert.True(capturer.IsHardware, "Hardware encoder was not created.");
        var firstFrame = new ManualResetEventSlim(false);
        int callbacks = 0;
        capturer.FrameEncoded = (ReadOnlySpan<byte> data, bool isKeyFrame, bool isHevc, uint timestampUs, double latencyMs) =>
        {
            Interlocked.Increment(ref callbacks);
            firstFrame.Set();
        };

        using var cancel = new CancellationTokenSource();
        Task<int> encoding = capturer.RunFramesAsync(600, cancel.Token);
        Assert.True(firstFrame.Wait(5000), "Hardware encoder produced no frame before Dispose.");
        Thread.Sleep(20); // keep the async encoder actively working with queued frames

        Task dispose = Task.Run(() => capturer.Encoder.Dispose());
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();

        try
        {
            await encoding.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (ObjectDisposedException)
        {
            // Expected shutdown surfaces ObjectDisposedException for in-flight submissions.
        }
        catch (OperationCanceledException)
        {
            // Cooperative cancellation while waiting for encoder credits.
        }

        Assert.True(callbacks >= 1);
        capturer.Encoder.Dispose(); // idempotent second dispose
        Assert.Equal(0, capturer.Encoder.PendingInputCount);
    }

    [Theory]
    [InlineData(unchecked((int)0x887A0026))] // DXGI_ERROR_ACCESS_LOST
    [InlineData(unchecked((int)0x887A0028))] // DXGI_ERROR_SESSION_DISCONNECTED
    [InlineData(unchecked((int)0x80070005))] // E_ACCESSDENIED (secure desktop)
    [InlineData(unchecked((int)0x887A002B))] // DXGI_ERROR_ACCESS_DENIED
    [InlineData(unchecked((int)0x887A0022))] // DXGI_ERROR_NOT_CURRENTLY_AVAILABLE
    [InlineData(unchecked((int)0x887A0005))] // DXGI_ERROR_DEVICE_REMOVED
    public void RecoverableDxgiFailures_AreClassifiedForAutomaticRebuild(int hresult)
    {
        Assert.True(DxgiDesktopCapturer.IsRecoverableError(hresult));
        Assert.False(DxgiDesktopCapturer.IsRecoverableError(unchecked((int)0x80004005))); // generic E_FAIL is not silently retried
    }
}
