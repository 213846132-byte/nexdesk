using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NexDesk.Stream.Core;
using NexDesk.Stream.Host;
using NexDesk.Stream.Viewer;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Xunit;
using Xunit.Abstractions;
using HostCodec = NexDesk.Stream.Host.VideoCodecKind;
using ViewerCodec = NexDesk.Stream.Viewer.VideoCodecKind;

namespace NexDesk.Stream.Tests;

[Trait("Category", "HardwareGpu")]
public sealed class EndToEndNativeStreamTests
{
    private readonly ITestOutputHelper _output;

    public EndToEndNativeStreamTests(ITestOutputHelper output) => _output = output;

    private static readonly byte[] SessionKey =
    {
        0x4E, 0x58, 0x53, 0x54, 0x52, 0x45, 0x41, 0x4D, 0x2D, 0x4B, 0x45, 0x59, 0x2D, 0x30, 0x34, 0x21,
        0x5A, 0xA5, 0x3C, 0xC3, 0x69, 0x96, 0x0F, 0xF0, 0x34, 0x12, 0x78, 0x56, 0xBC, 0x9A, 0xF1, 0xDE,
    };

    private const uint SessionId = 0x56503034; // "VP04"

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

    private sealed class NullHostInjector : IHostInputInjector
    {
        public bool Inject(ReadOnlySpan<InputEvent> events) => true;
        public void ReleaseAll() { }
        public int HeldInputCount => 0;
        public void Dispose() { }
    }

    private sealed class RecordingInjector : IHostInputInjector
    {
        private readonly object _gate = new object();
        private readonly List<InputEvent> _events = new List<InputEvent>();

        public bool Inject(ReadOnlySpan<InputEvent> events)
        {
            lock (_gate)
            {
                for (int i = 0; i < events.Length; i++)
                    _events.Add(events[i]);
            }
            return true;
        }

        public InputEvent[] Snapshot()
        {
            lock (_gate)
                return _events.ToArray();
        }

        public void ReleaseAll() { }
        public int HeldInputCount => 0;
        public void Dispose() { }
    }

    [Theory]
    [InlineData("H264", 60, 64)]
    [InlineData("H264", 120, 100)]
    [InlineData("HEVC", 120, 100)]
    public void EndToEnd_RealHardwareHost_LoopbackUdpFec_ViewerClient_DecoderAndRenderer_ShowsFrames(string codecName, int fps, int targetRendered)
    {
        HostCodec requestedCodec = codecName == "HEVC" ? HostCodec.Hevc : HostCodec.H264;
        string label = $"{codecName.ToLowerInvariant()}.{fps}fps";
        const int width = 1920;
        const int height = 1080;
        const int bitrate = 12_000_000;

        var hostEmitTicksByTimestamp = new ConcurrentDictionary<uint, long>();
        IVideoCaptureSource? source = null;
        NativeStreamHost? host = null;
        NativeStreamViewerClient? client = null;
        ID3D11Device? device = null;
        ID3D11DeviceContext? context = null;
        HardwareVideoDecoder? decoder = null;
        D3D11VideoRenderer? renderer = null;

        try
        {
            source = new OffscreenCaptureSource(new OffscreenPatternOptions
            {
                Width = width,
                Height = height,
                Fps = fps,
                Bitrate = bitrate,
                Codec = requestedCodec,
            });
            host = new NativeStreamHost(source, new NullHostInjector(), udpPort: 0);
            source = null; // ownership transferred to host

            // Capture the instant each encoded access unit leaves the host encoder (before packetization).
            host.FrameEncodedObserver = (ReadOnlySpan<byte> data, bool isKeyFrame, bool isHevc, uint timestampUs, uint frameId, double encodeLatencyMs) =>
            {
                hostEmitTicksByTimestamp[timestampUs] = Stopwatch.GetTimestamp();
            };
            host.RegisterSession(SessionId, SessionKey, new HostSessionOptions());
            host.Start();

            ViewerCodec streamCodec = host.ActualCodec == HostCodec.Hevc ? ViewerCodec.Hevc : ViewerCodec.H264;
            if (requestedCodec == HostCodec.Hevc)
            {
                Assert.True(host.ActualCodec == HostCodec.Hevc, "Expected AMD hardware HEVC encoder on this machine.");
            }
            Assert.True(host.IsHardwareEncoder && host.UsesGpuSurface);

            using (IDXGIAdapter1 adapter = GpuDeviceHelper.FindBestHardwareAdapter())
                GpuDeviceHelper.CreateDevice(adapter, out device, out context);

            decoder = new HardwareVideoDecoder(device, streamCodec, new HardwareDecoderOptions { Width = width, Height = height, Fps = fps });
            renderer = new D3D11VideoRenderer(device, width, height);
            Assert.True(decoder.IsHardware, $"Expected hardware decoder, got '{decoder.DecoderName}'.");
            Assert.True(decoder.UsesGpuSurface, "Decoder must output D3D11 GPU surfaces.");

            var decodeLatencies = new List<double>();
            var renderLatencies = new List<double>();
            var totalLatencies = new List<double>();
            var hostToViewerRecvLatencies = new List<double>();
            var latencyGate = new object();
            int received = 0;
            int rendered = 0;
            Exception? callbackError = null;
            var renderedEvent = new ManualResetEventSlim(false);

            var clientLocal = new NativeStreamViewerClient(
                new IPEndPoint(IPAddress.Loopback, host.Port), SessionId, SessionKey,
                new ViewerClientOptions
                {
                    Width = (ushort)width,
                    Height = (ushort)height,
                    Fps = (byte)fps,
                    TargetBitrateKbps = (uint)(bitrate / 1000),
                    PingIntervalMs = 200,
                    FrameMaxAgeMs = 50.0,
                });
            client = clientLocal;

            // Runs synchronously on the client transport receive thread: reassembled Annex-B frame ->
            // HardwareVideoDecoder -> D3D11VideoRenderer (offscreen BGRA target).
            clientLocal.OnVideoFrame = (ReadOnlySpan<byte> annexB, bool isKeyFrame, bool isHevc, uint timestampUs, uint frameId) =>
            {
                try
                {
                    Interlocked.Increment(ref received);
                    long recvTicks = Stopwatch.GetTimestamp();
                    DecodedVideoFrame? frame = decoder.Decode(annexB, timestampUs, isKeyFrame);
                    while (frame is not null)
                    {
                        uint frameTimestamp = frame.TimestampUs;
                        double decodeMs = decoder.LastDecodeLatencyMs;
                        try
                        {
                            renderer.RenderFrame(frame);
                        }
                        finally
                        {
                            frame.Dispose();
                        }
                        long doneTicks = Stopwatch.GetTimestamp();
                        double renderMs = renderer.LastRenderLatencyMs;
                        int renderedIndex = Interlocked.Increment(ref rendered);
                        if (renderedIndex > 4) // skip warm-up (stream change / pipeline fill)
                        {
                            double totalMs = -1;
                            double networkMs = -1;
                            if (hostEmitTicksByTimestamp.TryGetValue(frameTimestamp, out long emitTicks))
                            {
                                totalMs = (doneTicks - emitTicks) * 1000.0 / Stopwatch.Frequency;
                                networkMs = (recvTicks - emitTicks) * 1000.0 / Stopwatch.Frequency;
                            }
                            lock (latencyGate)
                            {
                                decodeLatencies.Add(decodeMs);
                                renderLatencies.Add(renderMs);
                                if (totalMs >= 0)
                                    totalLatencies.Add(totalMs);
                                if (networkMs >= 0)
                                    hostToViewerRecvLatencies.Add(networkMs);
                            }
                        }
                        if (renderedIndex >= targetRendered)
                            renderedEvent.Set();
                        if (!decoder.TryDequeueFrame(out DecodedVideoFrame? next) || next is null)
                            break;
                        frame = next;
                    }
                    clientLocal.ReportPipelineStats(
                        decoder.DecoderName,
                        decoder.UsesGpuSurface,
                        decoder.LastDecodeLatencyMs,
                        renderer.LastRenderLatencyMs,
                        decoder.Width,
                        decoder.Height,
                        decoder.SkippedNonKeyFrames);
                }
                catch (Exception error)
                {
                    callbackError = error;
                    renderedEvent.Set();
                }
            };

            clientLocal.Connect(TimeSpan.FromSeconds(10));
            Assert.True(clientLocal.Connected);
            Assert.Equal(width, clientLocal.NegotiatedWidth);
            Assert.Equal(height, clientLocal.NegotiatedHeight);
            Assert.Equal(fps, clientLocal.NegotiatedFps);
            Assert.True(clientLocal.HostUsesHardwareEncode);
            Assert.True(clientLocal.HostUsesGpuSurface);
            Assert.True(streamCodec == ViewerCodec.Hevc ? clientLocal.HostSupportsHevc : clientLocal.HostSupportsH264);

            bool reached = renderedEvent.Wait(TimeSpan.FromSeconds(20));
            if (!reached || callbackError is not null)
            {
                throw new Xunit.Sdk.XunitException(
                    $"E2E [{label}] failed before reaching {targetRendered} rendered frames: reach={reached}, rendered={Volatile.Read(ref rendered)}, received={Volatile.Read(ref received)}, " +
                    $"dropped={clientLocal.DroppedFrames}, rejectedShards={clientLocal.RejectedVideoShards}, decodeErrors={decoder.DecodeErrors}, lastError={decoder.LastError}, callbackError={callbackError}");
            }
            Assert.Null(callbackError);

            // Freeze the measurement window: detach callback, let any in-flight callback finish.
            clientLocal.OnVideoFrame = null;
            Thread.Sleep(60);

            int receivedCount = Volatile.Read(ref received);
            int renderedCount = Volatile.Read(ref rendered);
            ViewerStats stats = clientLocal.GetStats();
            byte[] pixels = renderer.ReadBackPixels();
            PixelStats pixelStats = PixelAnalysis.Analyze(pixels, width, height);

            List<double> decodeSorted;
            List<double> renderSorted;
            List<double> totalSorted;
            List<double> networkSorted;
            lock (latencyGate)
            {
                decodeSorted = decodeLatencies.OrderBy(v => v).ToList();
                renderSorted = renderLatencies.OrderBy(v => v).ToList();
                totalSorted = totalLatencies.OrderBy(v => v).ToList();
                networkSorted = hostToViewerRecvLatencies.OrderBy(v => v).ToList();
            }
            double decodeP50 = Percentile(decodeSorted, 50);
            double decodeP99 = Percentile(decodeSorted, 99);
            double renderP50 = Percentile(renderSorted, 50);
            double renderP99 = Percentile(renderSorted, 99);
            double totalP50 = Percentile(totalSorted, 50);
            double totalP99 = Percentile(totalSorted, 99);
            double networkP50 = Percentile(networkSorted, 50);
            double networkP99 = Percentile(networkSorted, 99);

            // 100% end-to-end: every frame handed from reassembler to decoder was rendered with real pixels,
            // except at most the one frame held inside the decoder's one-frame output pipeline (H.264 MFT).
            Assert.True(renderedCount >= targetRendered, $"Only rendered {renderedCount}/{targetRendered} frames.");
            Assert.InRange(receivedCount - renderedCount, 0, 1);
            Assert.Equal(0, (int)clientLocal.DroppedFrames);
            Assert.Equal(0, (int)clientLocal.RejectedVideoShards);
            Assert.Equal(0, (int)decoder.DecodeErrors);
            Assert.True(stats.Connected);
            Assert.True(stats.CompletedFrames >= renderedCount, $"completed={stats.CompletedFrames} rendered={renderedCount}");
            Assert.Equal(decoder.DecoderName, stats.DecoderName);
            Assert.True(stats.UsesGpuSurface);
            Assert.Equal(width, stats.Width);
            Assert.Equal(height, stats.Height);
            Assert.Equal(streamCodec == ViewerCodec.Hevc ? "hevc" : "h264", stats.Codec);
            Assert.Equal(0, stats.DroppedFrames);

            // Real picture proof: non-black, high luminance variance, all colour channels alive.
            Assert.True(pixelStats.NonBlackFraction > 0.9, $"E2E frame is mostly black ({pixelStats}).");
            Assert.True(pixelStats.LumaVariance > 200, $"E2E frame is flat/blank ({pixelStats}).");
            Assert.True(pixelStats.MeanR > 15 && pixelStats.MeanG > 15 && pixelStats.MeanB > 15, $"E2E frame colour channels look corrupted ({pixelStats}).");

            // Sanity bounds for real GPU metrics (measured values are logged and written to stream-metrics.txt).
            Assert.True(decodeP50 < 10.0 && decodeP99 < 40.0, $"Decode latency too high: P50={decodeP50:F2}ms P99={decodeP99:F2}ms.");
            Assert.True(renderP50 < 10.0 && renderP99 < 40.0, $"Render latency too high: P50={renderP50:F2}ms P99={renderP99:F2}ms.");
            Assert.True(totalP50 > 0 && totalP50 < 120.0, $"End-to-end latency out of expected range: P50={totalP50:F2}ms P99={totalP99:F2}ms.");

            string summary =
                $"[{label}] hostEncoder='{host.EncoderName}' decoder='{decoder.DecoderName}' usesGpuSurface={decoder.UsesGpuSurface} lowLatency={decoder.LowLatencyModeApplied} " +
                $"frames received={receivedCount} rendered={renderedCount} completed={stats.CompletedFrames} dropped={stats.DroppedFrames} rejectedShards={clientLocal.RejectedVideoShards} rtt={F(stats.RttMs, "F2")}ms fps={F(stats.Fps, "F1")} " +
                $"decodeP50={F(decodeP50)}ms decodeP99={F(decodeP99)}ms renderP50={F(renderP50)}ms renderP99={F(renderP99)}ms " +
                $"hostEmitToViewerRecvP50={F(networkP50)}ms P99={F(networkP99)}ms totalP50={F(totalP50)}ms totalP99={F(totalP99)}ms " +
                $"pixels: nonBlack={F(pixelStats.NonBlackFraction, "F4")} lumaVar={F(pixelStats.LumaVariance, "F1")} meanRGB=({F(pixelStats.MeanR, "F1")},{F(pixelStats.MeanG, "F1")},{F(pixelStats.MeanB, "F1")}) maxSubresource={decoder.MaxSubresourceIndexSeen}";
            _output.WriteLine(summary);

            string prefix = $"viewer.e2e.{label}";
            Metrics.Record("viewer.e2e.metricsFile", Metrics.FilePath);
            Metrics.Record($"{prefix}.hostEncoder", host.EncoderName);
            Metrics.Record($"{prefix}.decoder", decoder.DecoderName);
            Metrics.Record($"{prefix}.usesGpuSurface", decoder.UsesGpuSurface ? "true" : "false");
            Metrics.Record($"{prefix}.isHardware", decoder.IsHardware ? "true" : "false");
            Metrics.Record($"{prefix}.lowLatencyModeApplied", decoder.LowLatencyModeApplied ? "true" : "false");
            Metrics.Record($"{prefix}.framesReceived", receivedCount.ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"{prefix}.framesRendered", renderedCount.ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"{prefix}.completedFrames", stats.CompletedFrames.ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"{prefix}.droppedFrames", stats.DroppedFrames.ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"{prefix}.rejectedVideoShards", clientLocal.RejectedVideoShards.ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"{prefix}.rttMs", F(stats.RttMs, "F3"));
            Metrics.Record($"{prefix}.clientFps", F(stats.Fps, "F1"));
            Metrics.Record($"{prefix}.decodeLatencyP50Ms", F(decodeP50, "F3"));
            Metrics.Record($"{prefix}.decodeLatencyP99Ms", F(decodeP99, "F3"));
            Metrics.Record($"{prefix}.renderLatencyP50Ms", F(renderP50, "F3"));
            Metrics.Record($"{prefix}.renderLatencyP99Ms", F(renderP99, "F3"));
            Metrics.Record($"{prefix}.hostEmitToViewerRecvP50Ms", F(networkP50, "F3"));
            Metrics.Record($"{prefix}.hostEmitToViewerRecvP99Ms", F(networkP99, "F3"));
            Metrics.Record($"{prefix}.endToEndTotalP50Ms", F(totalP50, "F3"));
            Metrics.Record($"{prefix}.endToEndTotalP99Ms", F(totalP99, "F3"));
            Metrics.Record($"{prefix}.samples", totalSorted.Count.ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"{prefix}.pixelNonBlackFraction", F(pixelStats.NonBlackFraction, "F4"));
            Metrics.Record($"{prefix}.pixelLumaVariance", F(pixelStats.LumaVariance, "F1"));
            Metrics.Record($"{prefix}.clientCodec", stats.Codec);
            Metrics.Record($"{prefix}.resolution", $"{width}x{height}@{fps}");
        }
        finally
        {
            try { client?.Dispose(); } catch { }
            try { decoder?.Dispose(); } catch { }
            try { renderer?.Dispose(); } catch { }
            try { context?.Dispose(); } catch { }
            try { device?.Dispose(); } catch { }
            try { host?.Dispose(); } catch { }
            try { source?.Dispose(); } catch { }
        }
    }

    [Fact]
    public async Task ViewerClient_ControlChannel_PingRtt_KeyframeBitrateCursorFragmentsAndInput_WorkWithRealHost()
    {
        var injector = new RecordingInjector();
        OffscreenCaptureSource? source = null;
        NativeStreamHost? host = null;
        NativeStreamViewerClient? client = null;
        try
        {
            source = new OffscreenCaptureSource(new OffscreenPatternOptions
            {
                Width = 640,
                Height = 360,
                Fps = 60,
                Bitrate = 4_000_000,
                Codec = HostCodec.H264,
            });
            host = new NativeStreamHost(source, injector, udpPort: 0);
            host.RegisterSession(SessionId, SessionKey, new HostSessionOptions());
            host.Start();

            client = new NativeStreamViewerClient(
                new IPEndPoint(IPAddress.Loopback, host.Port), SessionId, SessionKey,
                new ViewerClientOptions
                {
                    Width = 640,
                    Height = 360,
                    Fps = 60,
                    TargetBitrateKbps = 4000,
                    PingIntervalMs = 100,
                    KeyframeRequestMinIntervalMs = 200,
                    FrameMaxAgeMs = 100.0,
                });

            var cursorPosEvent = new ManualResetEventSlim(false);
            var cursorShapeEvent = new ManualResetEventSlim(false);
            var frameEvent = new ManualResetEventSlim(false);
            CursorPosMessage? lastPosition = null;
            CursorShapeMessage? lastShape = null;
            int frames = 0;
            client.OnVideoFrame = (ReadOnlySpan<byte> data, bool isKey, bool isHevc, uint ts, uint frameId) =>
            {
                if (Interlocked.Increment(ref frames) >= 5)
                    frameEvent.Set();
            };
            client.OnCursorPosition = position =>
            {
                lastPosition = position;
                cursorPosEvent.Set();
            };
            client.OnCursorShape = shape =>
            {
                lastShape = shape;
                cursorShapeEvent.Set();
            };

            await client.ConnectAsync();
            Assert.True(client.Connected);
            Assert.Equal(640, client.NegotiatedWidth);
            Assert.Equal(360, client.NegotiatedHeight);
            Assert.Equal(60, client.NegotiatedFps);
            Assert.Equal(4000u, client.NegotiatedBitrateKbps);
            Assert.True(client.HostSupportsH264);
            Assert.True(client.HostUsesHardwareEncode);
            Assert.True(client.HostUsesGpuSurface);
            Assert.True((client.HostCapabilities & (1u << 4)) != 0); // CursorShape
            Assert.True((client.HostCapabilities & (1u << 12)) != 0); // ControlFragmentation

            Assert.True(frameEvent.Wait(TimeSpan.FromSeconds(5)), $"Expected 5 video frames, got {Volatile.Read(ref frames)}.");
            WaitUntil(() => client.PongsReceived >= 2, 3000, "Expected at least two Pong replies for the 100 ms ping loop");
            Assert.True(client.RttMs >= 0 && client.RttMs < 1000, $"Unexpected RTT {client.RttMs} ms.");

            // Cursor position.
            var position = new CursorPosMessage { X = 321, Y = 123, Visible = true };
            source.EmitCursorPosition(position);
            Assert.True(cursorPosEvent.Wait(2000), "CursorPos not received.");
            Assert.NotNull(lastPosition);
            Assert.Equal(321, lastPosition!.X);
            Assert.Equal(123, lastPosition.Y);
            Assert.True(lastPosition.Visible);
            WaitUntil(() => client.CursorPositionsReceived >= 1, 1000, "CursorPos counter not incremented");

            // Cursor shape large enough to require ControlFragmentation (96x96x4 = 36864 bytes -> many fragments).
            var pixels = new byte[96 * 96 * 4];
            new Random(42).NextBytes(pixels);
            var shape = new CursorShapeMessage
            {
                CursorHash = 0x1234ABCD,
                Width = 96,
                Height = 96,
                HotspotX = 3,
                HotspotY = 4,
                Format = CursorFormat.Color,
                Visible = true,
                PixelData = pixels,
            };
            source.EmitCursorShape(shape);
            Assert.True(cursorShapeEvent.Wait(3000), $"Fragmented cursor shape not reassembled (fragments={client.FragmentMessagesReceived}).");
            Assert.NotNull(lastShape);
            Assert.Equal(0x1234ABCDu, lastShape!.CursorHash);
            Assert.Equal(96, lastShape.Width);
            Assert.Equal(96, lastShape.Height);
            Assert.Equal(3, lastShape.HotspotX);
            Assert.Equal(4, lastShape.HotspotY);
            Assert.Equal(CursorFormat.Color, lastShape.Format);
            Assert.True(lastShape.Visible);
            Assert.Equal(pixels, lastShape.PixelData);
            Assert.True(client.FragmentMessagesReceived >= 2, $"Expected fragmented control messages, saw {client.FragmentMessagesReceived}.");
            Assert.True(client.CursorShapesReceived >= 1);

            // KeyframeRequest + throttling.
            long keyframesBefore = host.KeyframeRequests;
            Assert.True(client.RequestKeyframe());
            WaitUntil(() => host.KeyframeRequests >= keyframesBefore + 1, 2000, "Host did not receive KeyframeRequest");
            Assert.Equal((int)KeyframeRequestReason.ClientRequest, host.LastKeyframeRequestReason);
            long throttledBefore = client.ThrottledKeyframeRequests;
            Assert.False(client.RequestKeyframeThrottled(KeyframeRequestReason.PacketLoss));
            Assert.Equal(throttledBefore + 1, client.ThrottledKeyframeRequests);

            // Bitrate feedback reaches the host and is applied on the capture loop.
            long bitrateBefore = host.BitrateFeedbacks;
            Assert.True(client.SendBitrateFeedback(6000, 0));
            WaitUntil(() => host.BitrateFeedbacks >= bitrateBefore + 1 && host.LastBitrateRequestKbps == 6000, 2000, "Host did not receive BitrateFeedback");
            WaitUntil(() => host.BitrateApplications >= 1 && host.TargetBitrateKbps == 6000, 3000, "Host did not apply the requested bitrate");
            Assert.True(host.LastBitrateApplied);

            // Ch1 input packet (raw InputProtocol bytes via SendInputPacket).
            byte[] inputPayload = InputProtocol.Serialize(new InputPacket
            {
                InputSeq = 1,
                HeldMouseButtons = 0,
                HeldScanCodes = Array.Empty<ushort>(),
                Events = new[] { InputEvent.MouseMoveRel(12, -7) },
            });
            Assert.True(client.SendInputPacket(inputPayload));
            WaitUntil(() => injector.Snapshot().Length >= 1, 2000, "Host injector did not receive the input packet");
            InputEvent injected = injector.Snapshot()[0];
            Assert.Equal(InputEventType.MouseMoveRel, injected.Type);
            Assert.Equal((short)12, injected.Dx);
            Assert.Equal((short)-7, injected.Dy);
            Assert.True(client.InputPacketsSent >= 1);

            // Pipeline telemetry can be published by the owner and appears in the stats snapshot.
            client.ReportPipelineStats("UnitTestDecoder", true, 1.25, 0.5, 640, 360, 3);
            ViewerStats stats = client.GetStats();
            Assert.True(stats.Connected);
            Assert.Equal("UnitTestDecoder", stats.DecoderName);
            Assert.True(stats.UsesGpuSurface);
            Assert.Equal(1.25, stats.DecodeLatencyMs);
            Assert.Equal(0.5, stats.RenderLatencyMs);
            Assert.Equal(640, stats.Width);
            Assert.Equal(360, stats.Height);
            Assert.Equal("h264", stats.Codec);
            Assert.True(stats.CompletedFrames >= 5);
            Assert.Equal(0, stats.DroppedFrames);
            Assert.Equal(3, stats.SkippedNonKeyFrames);
            Assert.True(stats.KeyframeRequests >= 1);
            Assert.True(stats.PongsReceived >= 2);
            Assert.True(stats.RttMs >= 0);

            _output.WriteLine($"control channel: frames={frames} rtt={F(stats.RttMs, "F2")}ms fragments={client.FragmentMessagesReceived} pongs={stats.PongsReceived} keyframeRequests={stats.KeyframeRequests} bitrateFeedback={host.BitrateFeedbacks} targetKbps={host.TargetBitrateKbps} injected={injector.Snapshot().Length}");
            Metrics.Record("viewer.client.controlChannel", $"frames={frames} rttMs={F(stats.RttMs, "F2")} fragments={client.FragmentMessagesReceived} pongs={stats.PongsReceived} keyframeRequests={stats.KeyframeRequests} hostTargetKbps={host.TargetBitrateKbps} injectedEvents={injector.Snapshot().Length}");

            client.Dispose();
            client = null;
            host.Dispose();
            host = null;
            source = null;
        }
        finally
        {
            try { client?.Dispose(); } catch { }
            try { host?.Dispose(); } catch { }
            try { source?.Dispose(); } catch { }
        }
    }

    [Fact]
    public async Task ViewerClient_DroppedFrames_RequestKeyframeViaCh0_WithThrottle()
    {
        using var hostTransport = UdpStreamTransport.CreateHost(0);
        hostTransport.RegisterSession(SessionId, SessionKey);
        byte[] helloAckBytes = ControlCodec.Serialize(new HelloAckMessage
        {
            ProtocolVersion = 1,
            Capabilities = (1u << 0) | (1u << 1),
            Status = 0,
            Width = 1920,
            Height = 1080,
            Fps = 60,
            TargetBitrateKbps = 8000,
        });
        int keyframeRequests = 0;
        hostTransport.PacketHandler = (in PacketHeader header, ReadOnlySpan<byte> payload, IPAddress address, int port) =>
        {
            if (header.Channel != StreamChannel.Control)
                return;
            if (!ControlCodec.TryDeserialize(payload, out ControlMessage? message) || message is null)
                return;
            if (message is HelloMessage)
            {
                hostTransport.SendToSession(SessionId, StreamChannel.Control, helloAckBytes);
            }
            else if (message is KeyframeRequestMessage)
            {
                Interlocked.Increment(ref keyframeRequests);
            }
        };

        using var client = new NativeStreamViewerClient(
            new IPEndPoint(IPAddress.Loopback, hostTransport.LocalPort), SessionId, SessionKey,
            new ViewerClientOptions
            {
                HelloIntervalMs = 100,
                HelloTimeoutMs = 2000,
                PingIntervalMs = 5000,
                FrameMaxAgeMs = 20.0,
                KeyframeRequestMinIntervalMs = 250,
            });
        await client.ConnectAsync();
        Assert.True(client.Connected);

        byte[] shardData = new byte[1000];
        Array.Fill(shardData, (byte)0x5A);
        void SendIncompleteFrame(uint frameId)
        {
            // 4 data shards of 1000 bytes + 1 XOR parity shard; only data shard 0 is sent, so the frame
            // stays incomplete and will be abandoned when a newer FrameId arrives after FrameMaxAgeMs.
            var header = new VideoShardHeader
            {
                FrameId = frameId,
                Flags = VideoFrameFlags.KeyFrame,
                DataShardCount = 4,
                FecShardCount = 1,
                ShardIndex = 0,
                GroupSize = 4,
                CodecTimestampUs = frameId * 16667u,
                OriginalFrameBytes = 4000,
            };
            var payload = new byte[VideoShardCodec.HeaderSize + shardData.Length];
            int length = VideoShardCodec.WritePacketPayload(payload, in header, shardData);
            Assert.True(hostTransport.SendToSession(SessionId, StreamChannel.Video, payload.AsSpan(0, length)));
        }

        SendIncompleteFrame(1);
        Thread.Sleep(40); // > FrameMaxAgeMs (20 ms)
        SendIncompleteFrame(2); // abandons frame 1 -> needsKeyframe -> KeyframeRequest #1
        WaitUntil(() => Volatile.Read(ref keyframeRequests) >= 1, 1500, "First dropped frame did not produce a KeyframeRequest");
        Assert.Equal(1, Volatile.Read(ref keyframeRequests));
        Assert.Equal(1, (int)client.KeyframeRequests);

        Thread.Sleep(40);
        SendIncompleteFrame(3); // abandons frame 2 within the 250 ms throttle window -> suppressed
        WaitUntil(() => client.DroppedFrames >= 2, 1500, "Second frame drop not observed by client");
        Thread.Sleep(30);
        Assert.Equal(1, Volatile.Read(ref keyframeRequests));
        Assert.True(client.ThrottledKeyframeRequests >= 1, "Expected the second KeyframeRequest to be throttled");

        Thread.Sleep(260); // throttle window elapsed
        SendIncompleteFrame(4); // abandons frame 3 -> KeyframeRequest #2 allowed
        WaitUntil(() => Volatile.Read(ref keyframeRequests) >= 2, 2000, "KeyframeRequest was not re-sent after the throttle interval");
        Assert.True(client.KeyframeRequests >= 2);
        Assert.Equal(0, client.CompletedFrames);
        Assert.Equal(0, client.RejectedVideoShards);
        Assert.True(client.FragmentMessagesReceived == 0);

        Metrics.Record("viewer.client.dropThrottle", $"dropped={client.DroppedFrames} keyframeRequests={client.KeyframeRequests} throttled={client.ThrottledKeyframeRequests}");
    }
}
