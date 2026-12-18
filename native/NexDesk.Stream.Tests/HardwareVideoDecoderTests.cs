using System;
using System.Collections.Generic;
using System.Globalization;
using NexDesk.Stream.Host;
using NexDesk.Stream.Viewer;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Xunit;
using Xunit.Abstractions;
using ViewerCodec = NexDesk.Stream.Viewer.VideoCodecKind;
using HostCodec = NexDesk.Stream.Host.VideoCodecKind;

namespace NexDesk.Stream.Tests;

internal sealed class PixelStats
{
    public int Width;
    public int Height;
    public long TotalPixels;
    public double NonBlackFraction;
    public double MeanR;
    public double MeanG;
    public double MeanB;
    public double MeanLuma;
    public double LumaVariance;
    public long PureBlackPixels;
    public long NonBlackPixels;

    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"{Width}x{Height} nonBlack={NonBlackFraction:P2} meanRGB=({MeanR:F1},{MeanG:F1},{MeanB:F1}) meanLuma={MeanLuma:F1} lumaVar={LumaVariance:F0}");
}

/// <summary>BGRA frame analysis shared by decoder and end-to-end pixel assertions.</summary>
internal static class PixelAnalysis
{
    public static PixelStats Analyze(byte[] bgra, int width, int height)
    {
        if (bgra.Length < width * height * 4)
            throw new ArgumentException("Pixel buffer is smaller than width*height*4.", nameof(bgra));
        long total = (long)width * height;
        double sumR = 0, sumG = 0, sumB = 0, sumLuma = 0, sumLumaSq = 0;
        long nonBlack = 0;
        int stridePixels = Math.Max(1, (int)(total / 1_000_000)); // sample up to ~1M pixels for speed
        long sampled = 0;
        for (long i = 0; i < total; i += stridePixels)
        {
            int offset = (int)(i * 4);
            double b = bgra[offset];
            double g = bgra[offset + 1];
            double r = bgra[offset + 2];
            sumR += r;
            sumG += g;
            sumB += b;
            double luma = 0.114 * b + 0.587 * g + 0.299 * r;
            sumLuma += luma;
            sumLumaSq += luma * luma;
            if (r + g + b > 30)
                nonBlack++;
            sampled++;
        }
        double inv = 1.0 / Math.Max(1, sampled);
        double meanLuma = sumLuma * inv;
        return new PixelStats
        {
            Width = width,
            Height = height,
            TotalPixels = total,
            NonBlackPixels = nonBlack,
            PureBlackPixels = sampled - nonBlack,
            NonBlackFraction = nonBlack * inv,
            MeanR = sumR * inv,
            MeanG = sumG * inv,
            MeanB = sumB * inv,
            MeanLuma = meanLuma,
            LumaVariance = Math.Max(0, sumLumaSq * inv - meanLuma * meanLuma),
        };
    }

    public static long CountNonBlackInRect(byte[] bgra, int width, int height, int x, int y, int w, int h)
    {
        long count = 0;
        for (int py = y; py < y + h && py < height; py++)
        {
            int row = py * width * 4;
            for (int px = x; px < x + w && px < width; px++)
            {
                int offset = row + px * 4;
                if (bgra[offset] + bgra[offset + 1] + bgra[offset + 2] > 30)
                    count++;
            }
        }
        return count;
    }
}

[Trait("Category", "HardwareGpu")]
public sealed class HardwareVideoDecoderTests
{
    private readonly ITestOutputHelper _output;

    public HardwareVideoDecoderTests(ITestOutputHelper output) => _output = output;

    private static string F(double value, string format = "F3") => value.ToString(format, CultureInfo.InvariantCulture);

    private sealed class EncodedFrame
    {
        public byte[] Data = Array.Empty<byte>();
        public bool IsKeyFrame;
        public bool IsHevc;
        public uint TimestampUs;
    }

    private static List<EncodedFrame> EncodeWithRealHardwareEncoder(HostCodec codec, int width, int height, int fps, int frames, Action<OffscreenPatternCapturer>? beforeSecondBatch = null, int secondBatchFrames = 0)
    {
        var list = new List<EncodedFrame>();
        using var capturer = new OffscreenPatternCapturer(new OffscreenPatternOptions
        {
            Width = width,
            Height = height,
            Fps = fps,
            Bitrate = 8_000_000,
            Codec = codec,
        });
        capturer.FrameEncoded = (ReadOnlySpan<byte> data, bool isKeyFrame, bool isHevc, uint timestampUs, double _) =>
        {
            list.Add(new EncodedFrame { Data = data.ToArray(), IsKeyFrame = isKeyFrame, IsHevc = isHevc, TimestampUs = timestampUs });
        };
        Assert.Equal(frames, capturer.RunFrames(frames));
        Assert.True(capturer.Encoder.Drain(TimeSpan.FromSeconds(3)));
        if (beforeSecondBatch is not null)
        {
            beforeSecondBatch(capturer);
            Assert.Equal(secondBatchFrames, capturer.RunFrames(secondBatchFrames));
            Assert.True(capturer.Encoder.Drain(TimeSpan.FromSeconds(3)));
        }
        return list;
    }

    private static (int Decoded, int Rendered) DecodeAndRenderAll(
        HardwareVideoDecoder decoder,
        D3D11VideoRenderer renderer,
        List<EncodedFrame> frames,
        int startIndex = 0,
        int count = -1)
    {
        if (count < 0)
            count = frames.Count - startIndex;
        int decoded = 0;
        int rendered = 0;
        for (int i = startIndex; i < startIndex + count; i++)
        {
            EncodedFrame frame = frames[i];
            DecodedVideoFrame? decodedFrame = decoder.Decode(frame.Data, frame.TimestampUs, frame.IsKeyFrame);
            if (decodedFrame is not null)
            {
                decoded++;
                try
                {
                    renderer.RenderFrame(decodedFrame);
                    rendered++;
                }
                finally
                {
                    decodedFrame.Dispose();
                }
            }
            while (decoder.TryDequeueFrame(out DecodedVideoFrame? extra) && extra is not null)
            {
                decoded++;
                try
                {
                    renderer.RenderFrame(extra);
                    rendered++;
                }
                finally
                {
                    extra.Dispose();
                }
            }
        }
        return (decoded, rendered);
    }

    private static void AssertRealPixels(byte[] pixels, int width, int height, string label)
    {
        PixelStats stats = PixelAnalysis.Analyze(pixels, width, height);
        if (width == 1920 && height == 1080)
        {
            // 1080p has no letterbox bars; every pixel belongs to the moving pattern.
        }
        Assert.True(stats.NonBlackFraction > 0.9, $"{label}: non-black fraction {stats.NonBlackFraction:P2} too low ({stats})");
        Assert.True(stats.LumaVariance > 200, $"{label}: luma variance {stats.LumaVariance:F1} too low ({stats}) - frame looks flat/blank");
        // A green-only corruption (wrong plane / NV12 treated as RGB) would show R and B near zero.
        Assert.True(stats.MeanR > 15, $"{label}: mean R {stats.MeanR:F1} indicates missing red channel (green-screen corruption?) ({stats})");
        Assert.True(stats.MeanG > 15, $"{label}: mean G {stats.MeanG:F1} too low ({stats})");
        Assert.True(stats.MeanB > 15, $"{label}: mean B {stats.MeanB:F1} indicates missing blue channel (green-screen corruption?) ({stats})");
    }

    [Fact]
    public void HardwareH264_RealEncoderStream_DecodesZeroCopyGpuAndRendersRealPixels()
    {
        List<EncodedFrame> frames = EncodeWithRealHardwareEncoder(HostCodec.H264, 1920, 1080, 60, 24);
        Assert.True(frames.Count >= 24);
        Assert.True(frames[0].IsKeyFrame);
        Assert.All(frames, f => Assert.False(f.IsHevc));

        using IDXGIAdapter1 adapter = GpuDeviceHelper.FindBestHardwareAdapter();
        GpuDeviceHelper.CreateDevice(adapter, out ID3D11Device device, out ID3D11DeviceContext context);
        try
        {
            using var decoder = new NexDesk.Stream.Viewer.HardwareVideoDecoder(device, ViewerCodec.H264, new NexDesk.Stream.Viewer.HardwareDecoderOptions { Width = 1920, Height = 1080, Fps = 60 });
            using var renderer = new NexDesk.Stream.Viewer.D3D11VideoRenderer(device, 1920, 1080);

            Assert.True(decoder.IsHardware, $"Expected hardware H.264 decoder, got '{decoder.DecoderName}'.");
            Assert.True(decoder.UsesGpuSurface, "Hardware decoder must output DXGI GPU surfaces (UsesGpuSurface == true).");
            Assert.False(string.IsNullOrWhiteSpace(decoder.DecoderName));

            (int decoded, int rendered) = DecodeAndRenderAll(decoder, renderer, frames);
            byte[] pixels = renderer.ReadBackPixels();
            PixelStats stats = PixelAnalysis.Analyze(pixels, 1920, 1080);

            _output.WriteLine($"decoder='{decoder.DecoderName}' hardware={decoder.IsHardware} gpuSurface={decoder.UsesGpuSurface} async={decoder.IsAsync} lowLatency={decoder.LowLatencyModeApplied} codecApiSupported={decoder.LowLatencyCodecApiSupported} attrWritten={decoder.LowLatencyAttributeWritten} subresourceMax={decoder.MaxSubresourceIndexSeen} errors={decoder.DecodeErrors} skipped={decoder.SkippedNonKeyFrames}");
            _output.WriteLine($"frames={frames.Count} decoded={decoded} rendered={rendered} p50DecodeMs={F(decoder.LastDecodeLatencyMs)} decodeErrors={decoder.DecodeErrors} skipped={decoder.SkippedNonKeyFrames} waiting={decoder.WaitingForKeyframe} pixels: {stats}");

            // CODECAPI_AVLowLatencyMode is applied when the decoder MFT accepts it (logged above).
            // The D3D11 H.264 decoder MFT keeps one frame in its output pipeline: N inputs yield N-1 frames.
            Assert.Equal(frames.Count - 1, decoded);
            Assert.Equal(frames.Count - 1, rendered);
            Assert.Equal(frames.Count - 1, (int)decoder.DecodedFrames);
            Assert.True(decoder.LowLatencyModeApplied, "Low latency attribute/ICodecAPI should be accepted.");
            Assert.True(decoder.MaxSubresourceIndexSeen >= 0);
            Assert.True(decoder.MaxSubresourceIndexSeen >= 1, $"Expected decoder surface array slices beyond slice 0, max seen={decoder.MaxSubresourceIndexSeen}.");
            AssertRealPixels(pixels, 1920, 1080, "H264 hardware decode");

            Metrics.Record("viewer.h264.decoder", decoder.DecoderName);
            Metrics.Record("viewer.h264.isHardware", decoder.IsHardware ? "true" : "false");
            Metrics.Record("viewer.h264.usesGpuSurface", decoder.UsesGpuSurface ? "true" : "false");
            Metrics.Record("viewer.h264.lowLatencyModeApplied", decoder.LowLatencyModeApplied ? "true" : "false");
            Metrics.Record("viewer.h264.maxSubresourceIndexSeen", decoder.MaxSubresourceIndexSeen.ToString(CultureInfo.InvariantCulture));
            Metrics.Record("viewer.h264.pixelNonBlackFraction", stats.NonBlackFraction.ToString("F4", CultureInfo.InvariantCulture));
            Metrics.Record("viewer.h264.pixelLumaVariance", stats.LumaVariance.ToString("F1", CultureInfo.InvariantCulture));
        }
        finally
        {
            context.Dispose();
            device.Dispose();
        }
    }

    [Fact]
    public void HardwareHevc_RealEncoderStream_DecodesZeroCopyGpuAndRendersRealPixels()
    {
        List<EncodedFrame> frames = EncodeWithRealHardwareEncoder(HostCodec.Hevc, 1920, 1080, 60, 20);
        Assert.True(frames.Count >= 20);
        Assert.True(frames[0].IsKeyFrame);
        bool streamIsHevc = frames[0].IsHevc;
        ViewerCodec decoderCodec = streamIsHevc ? ViewerCodec.Hevc : ViewerCodec.H264;

        using IDXGIAdapter1 adapter = GpuDeviceHelper.FindBestHardwareAdapter();
        GpuDeviceHelper.CreateDevice(adapter, out ID3D11Device device, out ID3D11DeviceContext context);
        try
        {
            using var decoder = new NexDesk.Stream.Viewer.HardwareVideoDecoder(device, decoderCodec, new NexDesk.Stream.Viewer.HardwareDecoderOptions { Width = 1920, Height = 1080, Fps = 60 });
            using var renderer = new NexDesk.Stream.Viewer.D3D11VideoRenderer(device, 1920, 1080);

            (int decoded, int rendered) = DecodeAndRenderAll(decoder, renderer, frames);
            byte[] pixels = renderer.ReadBackPixels();
            PixelStats stats = PixelAnalysis.Analyze(pixels, 1920, 1080);

            _output.WriteLine($"requested=HEVC actualStream={(streamIsHevc ? "HEVC" : "H264 fallback")} decoder='{decoder.DecoderName}' hardware={decoder.IsHardware} gpuSurface={decoder.UsesGpuSurface} async={decoder.IsAsync} lowLatency={decoder.LowLatencyModeApplied} subresourceMax={decoder.MaxSubresourceIndexSeen} errors={decoder.DecodeErrors} skipped={decoder.SkippedNonKeyFrames}");
            _output.WriteLine($"frames={frames.Count} decoded={decoded} rendered={rendered} pixels: {stats}");

            Assert.True(decoder.IsHardware, $"Expected hardware decoder for {decoderCodec}, got '{decoder.DecoderName}'.");
            Assert.True(decoder.UsesGpuSurface);
            // HEVC Video Extension emits one frame per input (no one-frame pipeline hold).
            Assert.Equal(frames.Count, decoded);
            Assert.Equal(frames.Count, rendered);
            AssertRealPixels(pixels, 1920, 1080, "HEVC hardware decode");

            string label = streamIsHevc ? "hevc" : "h264";
            Metrics.Record($"viewer.{label}.decoder", decoder.DecoderName);
            Metrics.Record($"viewer.{label}.isHardware", decoder.IsHardware ? "true" : "false");
            Metrics.Record($"viewer.{label}.usesGpuSurface", decoder.UsesGpuSurface ? "true" : "false");
            Metrics.Record($"viewer.{label}.lowLatencyModeApplied", decoder.LowLatencyModeApplied ? "true" : "false");
            Metrics.Record($"viewer.{label}.maxSubresourceIndexSeen", decoder.MaxSubresourceIndexSeen.ToString(CultureInfo.InvariantCulture));
            Metrics.Record($"viewer.{label}.pixelNonBlackFraction", stats.NonBlackFraction.ToString("F4", CultureInfo.InvariantCulture));
            Metrics.Record($"viewer.{label}.pixelLumaVariance", stats.LumaVariance.ToString("F1", CultureInfo.InvariantCulture));
        }
        finally
        {
            context.Dispose();
            device.Dispose();
        }
    }

    [Fact]
    public void Decoder_SkipsNonKeyFramesWhileWaitingForIdr_AndRecoversAfterRequireKeyframe()
    {
        // Batch 1: IDR + P frames. Then force a keyframe: batch 2 starts with a fresh IDR + P frames.
        List<EncodedFrame> frames = EncodeWithRealHardwareEncoder(
            HostCodec.H264, 1920, 1080, 60, frames: 12,
            beforeSecondBatch: capturer => capturer.RequestKeyframe(),
            secondBatchFrames: 12);
        Assert.True(frames.Count >= 24);
        Assert.True(frames[0].IsKeyFrame);
        int secondKeyIndex = -1;
        for (int i = 1; i < frames.Count; i++)
        {
            if (frames[i].IsKeyFrame)
            {
                secondKeyIndex = i;
                break;
            }
        }
        Assert.True(secondKeyIndex >= 10, $"Expected a forced IDR after the first batch; found at {secondKeyIndex}.");

        using IDXGIAdapter1 adapter = GpuDeviceHelper.FindBestHardwareAdapter();
        GpuDeviceHelper.CreateDevice(adapter, out ID3D11Device device, out ID3D11DeviceContext context);
        try
        {
            using var decoder = new NexDesk.Stream.Viewer.HardwareVideoDecoder(device, ViewerCodec.H264, new NexDesk.Stream.Viewer.HardwareDecoderOptions { Width = 1920, Height = 1080, Fps = 60 });
            using var renderer = new NexDesk.Stream.Viewer.D3D11VideoRenderer(device, 1920, 1080);
            Assert.True(decoder.UsesGpuSurface);

            // 1) Before any IDR: a delta frame is skipped, not fed to the decoder.
            DecodedVideoFrame? firstDelta = decoder.Decode(frames[1].Data, frames[1].TimestampUs, isKeyFrame: false);
            Assert.Null(firstDelta);
            Assert.Equal(1, decoder.SkippedNonKeyFrames);
            Assert.True(decoder.WaitingForKeyframe);

            // 2) IDR decodes normally and P frames after it follow. With the MFT's one-frame output
            //    pipeline, 6 inputs produce 5 frames (frames 0..4); frame 5 stays inside the MFT.
            (int decoded1, int rendered1) = DecodeAndRenderAll(decoder, renderer, frames, startIndex: 0, count: 6);
            Assert.Equal(5, decoded1);
            Assert.Equal(5, rendered1);
            Assert.False(decoder.WaitingForKeyframe);
            Assert.Equal(1, decoder.SkippedNonKeyFrames);

            // 3) Simulate a lost frame: RequireKeyframe makes the decoder drop the next P frames
            //    until the next IDR (secondKeyIndex), never feeding broken references to the MFT.
            decoder.RequireKeyframe();
            Assert.True(decoder.WaitingForKeyframe);
            int deltaFramesSent = 0;
            for (int i = 6; i < secondKeyIndex; i++)
            {
                Assert.False(frames[i].IsKeyFrame);
                DecodedVideoFrame? dropped = decoder.Decode(frames[i].Data, frames[i].TimestampUs, isKeyFrame: false);
                Assert.Null(dropped);
                deltaFramesSent++;
            }
            Assert.True(deltaFramesSent >= 4, "Expected multiple P frames between the loss point and the next IDR.");
            Assert.Equal(1 + deltaFramesSent, decoder.SkippedNonKeyFrames);
            Assert.Equal(5, decoder.DecodedFrames);

            // 4) The forced IDR and the P frames after it decode cleanly again. The in-flight frame
            //    from before the loss is still emitted first, so N post-loss inputs yield N outputs.
            (int decoded2, int rendered2) = DecodeAndRenderAll(decoder, renderer, frames, startIndex: secondKeyIndex, count: frames.Count - secondKeyIndex);
            Assert.Equal(frames.Count - secondKeyIndex, decoded2);
            Assert.Equal(frames.Count - secondKeyIndex, rendered2);
            Assert.Equal(5 + decoded2, decoder.DecodedFrames);
            Assert.False(decoder.WaitingForKeyframe);

            byte[] pixels = renderer.ReadBackPixels();
            PixelStats stats = PixelAnalysis.Analyze(pixels, 1920, 1080);
            AssertRealPixels(pixels, 1920, 1080, "H264 after IDR recovery");

            _output.WriteLine($"skippedNonKey={decoder.SkippedNonKeyFrames} secondKeyIndex={secondKeyIndex} decodedTotal={decoder.DecodedFrames} pixels: {stats}");
            Metrics.Record("viewer.decoder.idrRecovery.skippedNonKeyFrames", decoder.SkippedNonKeyFrames.ToString(CultureInfo.InvariantCulture));
            Metrics.Record("viewer.decoder.idrRecovery.decodedTotal", decoder.DecodedFrames.ToString(CultureInfo.InvariantCulture));
            Metrics.Record("viewer.decoder.idrRecovery.secondKeyIndex", secondKeyIndex.ToString(CultureInfo.InvariantCulture));
        }
        finally
        {
            context.Dispose();
            device.Dispose();
        }
    }

    [Fact]
    public void SoftwareFallback_DecodesAndRendersRealPixels_WhenHardwareIsDisabled()
    {
        List<EncodedFrame> frames = EncodeWithRealHardwareEncoder(HostCodec.H264, 1280, 720, 60, 10);
        using IDXGIAdapter1 adapter = GpuDeviceHelper.FindBestHardwareAdapter();
        GpuDeviceHelper.CreateDevice(adapter, out ID3D11Device device, out ID3D11DeviceContext context);
        try
        {
            using var decoder = new NexDesk.Stream.Viewer.HardwareVideoDecoder(
                device, ViewerCodec.H264, new NexDesk.Stream.Viewer.HardwareDecoderOptions { PreferHardware = false, Width = 1280, Height = 720, Fps = 60 });
            using var renderer = new NexDesk.Stream.Viewer.D3D11VideoRenderer(device, 1280, 720);

            Assert.False(decoder.IsHardware);
            Assert.False(decoder.UsesGpuSurface);
            Assert.False(string.IsNullOrWhiteSpace(decoder.DecoderName));

            (int decoded, int rendered) = DecodeAndRenderAll(decoder, renderer, frames);
            byte[] pixels = renderer.ReadBackPixels();
            PixelStats stats = PixelAnalysis.Analyze(pixels, 1280, 720);
            _output.WriteLine($"software decoder='{decoder.DecoderName}' decoded={decoded} rendered={rendered} errors={decoder.DecodeErrors} skipped={decoder.SkippedNonKeyFrames} waiting={decoder.WaitingForKeyframe} lowLat={decoder.LowLatencyModeApplied} lastError='{decoder.LastError}' pixels: {stats}");

            Assert.Equal(frames.Count - 1, decoded);
            Assert.Equal(frames.Count - 1, rendered);
            AssertRealPixels(pixels, 1280, 720, "H264 software fallback");
            Metrics.Record("viewer.softwareFallback.decoder", decoder.DecoderName);
            Metrics.Record("viewer.softwareFallback.pixelNonBlackFraction", stats.NonBlackFraction.ToString("F4", CultureInfo.InvariantCulture));
            Metrics.Record("viewer.softwareFallback.pixelLumaVariance", stats.LumaVariance.ToString("F1", CultureInfo.InvariantCulture));
        }
        finally
        {
            context.Dispose();
            device.Dispose();
        }
    }

    [Fact]
    public void Renderer_OffscreenLetterbox_BlackBarsAndContentRectArePixelExact()
    {
        List<EncodedFrame> frames = EncodeWithRealHardwareEncoder(HostCodec.H264, 1920, 1080, 60, 4);
        using IDXGIAdapter1 adapter = GpuDeviceHelper.FindBestHardwareAdapter();
        GpuDeviceHelper.CreateDevice(adapter, out ID3D11Device device, out ID3D11DeviceContext context);
        try
        {
            using var decoder = new NexDesk.Stream.Viewer.HardwareVideoDecoder(device, ViewerCodec.H264, new NexDesk.Stream.Viewer.HardwareDecoderOptions { Width = 1920, Height = 1080, Fps = 60 });
            using var renderer43 = new NexDesk.Stream.Viewer.D3D11VideoRenderer(device, 1440, 1080);
            using var renderer219 = new NexDesk.Stream.Viewer.D3D11VideoRenderer(device, 2560, 1080);

            DecodedVideoFrame? lastDecoded = null;
            foreach (EncodedFrame frame in frames)
            {
                lastDecoded?.Dispose();
                lastDecoded = null;
                DecodedVideoFrame? df = decoder.Decode(frame.Data, frame.TimestampUs, frame.IsKeyFrame);
                if (df is not null)
                {
                    lastDecoded = df;
                }
                while (decoder.TryDequeueFrame(out DecodedVideoFrame? extra) && extra is not null)
                {
                    lastDecoded?.Dispose();
                    lastDecoded = extra;
                }
            }
            Assert.NotNull(lastDecoded);
            int cachedBefore;
            using (DecodedVideoFrame frame = lastDecoded!)
            {
                renderer43.RenderFrame(frame);
                renderer219.RenderFrame(frame);
                cachedBefore = renderer43.CachedInputViewCount;
                // Second render of the same texture/slice must hit the cached input view (no COM churn).
                renderer43.RenderFrame(frame);
                Assert.Equal(cachedBefore, renderer43.CachedInputViewCount);
            }
            Assert.True(cachedBefore >= 1);
            Assert.True(renderer43.RenderedFrames >= 2);

            // 16:9 into 4:3 (1440x1080): full width, 810 high, centered vertically at y=135.
            Assert.Equal(new NexDesk.Stream.Viewer.ContentRect(0, 135, 1440, 810), renderer43.ContentRect);
            byte[] pixels43 = renderer43.ReadBackPixels();
            long topBar = PixelAnalysis.CountNonBlackInRect(pixels43, 1440, 1080, 0, 0, 1440, 130);
            long bottomBar = PixelAnalysis.CountNonBlackInRect(pixels43, 1440, 1080, 0, 950, 1440, 130);
            long content43 = PixelAnalysis.CountNonBlackInRect(pixels43, 1440, 1080, 0, 140, 1440, 800);
            Assert.Equal(0, topBar);
            Assert.Equal(0, bottomBar);
            Assert.True(content43 > 1440L * 800 / 2, $"Expected non-black pixels in the 4:3 content area, got {content43}.");

            // 16:9 into 21:9 (2560x1080): full height, 1920 wide, pillarbox columns 320 px each side.
            Assert.Equal(new NexDesk.Stream.Viewer.ContentRect(320, 0, 1920, 1080), renderer219.ContentRect);
            byte[] pixels219 = renderer219.ReadBackPixels();
            long leftBar = PixelAnalysis.CountNonBlackInRect(pixels219, 2560, 1080, 0, 0, 310, 1080);
            long rightBar = PixelAnalysis.CountNonBlackInRect(pixels219, 2560, 1080, 2250, 0, 310, 1080);
            long content219 = PixelAnalysis.CountNonBlackInRect(pixels219, 2560, 1080, 325, 0, 1910, 1080);
            Assert.Equal(0, leftBar);
            Assert.Equal(0, rightBar);
            Assert.True(content219 > 1920L * 1080 / 2, $"Expected non-black pixels in the 21:9 content area, got {content219}.");

            _output.WriteLine($"4:3 rect={renderer43.ContentRect} bars=0 content={content43}; 21:9 rect={renderer219.ContentRect} bars=0 content={content219}; cachedInputViews={cachedBefore}");

            Metrics.Record("viewer.renderer.letterbox.4x3ContentRect", renderer43.ContentRect.ToString());
            Metrics.Record("viewer.renderer.letterbox.21x9ContentRect", renderer219.ContentRect.ToString());
            Metrics.Record("viewer.renderer.letterbox.barsNonBlackPixels", (topBar + bottomBar + leftBar + rightBar).ToString(CultureInfo.InvariantCulture));
            Metrics.Record("viewer.renderer.cachedInputViews", cachedBefore.ToString(CultureInfo.InvariantCulture));
        }
        finally
        {
            context.Dispose();
            device.Dispose();
        }
    }

    [Fact]
    public void SameDevice_DecoderDisposeAndRecreate_KeepsImmediateContextAlive_AndRendererContinuesWorking()
    {
        List<EncodedFrame> frames = EncodeWithRealHardwareEncoder(HostCodec.H264, 1920, 1080, 60, 10);
        Assert.True(frames.Count >= 8);
        Assert.True(frames[0].IsKeyFrame);

        using IDXGIAdapter1 adapter = GpuDeviceHelper.FindBestHardwareAdapter();
        GpuDeviceHelper.CreateDevice(adapter, out ID3D11Device device, out ID3D11DeviceContext context);
        try
        {
            using var renderer = new NexDesk.Stream.Viewer.D3D11VideoRenderer(device, 1920, 1080);

            int rendered1 = 0;
            var decoder = new NexDesk.Stream.Viewer.HardwareVideoDecoder(
                device, ViewerCodec.H264, new NexDesk.Stream.Viewer.HardwareDecoderOptions { Width = 1920, Height = 1080, Fps = 60 });
            try
            {
                (int decoded1, rendered1) = DecodeAndRenderAll(decoder, renderer, frames, startIndex: 0, count: 4);
                Assert.True(decoded1 >= 1, $"Expected at least one decoded frame before disposing the first decoder, got {decoded1}.");
                Assert.True(rendered1 >= 1, $"Expected at least one rendered frame before disposing the first decoder, got {rendered1}.");
            }
            finally
            {
                decoder.Dispose();
            }

            // B1 regression: decoder.Dispose() must never dispose the shared device.ImmediateContext wrapper.
            Assert.NotEqual(IntPtr.Zero, device.ImmediateContext.NativePointer);
            renderer.ClearInputViewCache();

            using var secondDecoder = new NexDesk.Stream.Viewer.HardwareVideoDecoder(
                device, ViewerCodec.H264, new NexDesk.Stream.Viewer.HardwareDecoderOptions { Width = 1920, Height = 1080, Fps = 60 });
            (int decoded2, int rendered2) = DecodeAndRenderAll(secondDecoder, renderer, frames, startIndex: 0, count: 8);
            Assert.True(decoded2 >= 1, $"Expected the recreated decoder on the same device to decode frames, got {decoded2}.");
            Assert.True(rendered2 >= 1, $"Expected the renderer on the same device to render frames, got {rendered2}.");
            Assert.NotEqual(IntPtr.Zero, device.ImmediateContext.NativePointer);

            byte[] pixels = renderer.ReadBackPixels();
            Assert.Equal(1920 * 1080 * 4, pixels.Length);
            PixelStats stats = PixelAnalysis.Analyze(pixels, 1920, 1080);
            Assert.True(stats.NonBlackFraction > 0.9, $"Expected real rendered pixels after decoder recreate, got {stats}.");
            _output.WriteLine($"B1 same-device regression: decoder1 rendered={rendered1}, decoder2 rendered={rendered2}, context=0x{device.ImmediateContext.NativePointer.ToInt64():X}, pixels: {stats}");
        }
        finally
        {
            context.Dispose();
            device.Dispose();
        }
    }
}
