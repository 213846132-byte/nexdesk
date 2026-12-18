using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace NexDesk.Stream.Host;

/// <summary>Creation parameters for <see cref="OffscreenPatternCapturer"/>.</summary>
public sealed class OffscreenPatternOptions
{
    public int Width { get; init; } = OffscreenPatternCapturer.DefaultWidth;
    public int Height { get; init; } = OffscreenPatternCapturer.DefaultHeight;
    public int Fps { get; init; } = 60;
    public int Bitrate { get; init; } = 8_000_000;
    public VideoCodecKind Codec { get; init; } = VideoCodecKind.H264;
    public int GopFrames { get; init; } = -1;
    public int SurfacePoolCapacity { get; init; } = Nv12SurfacePool.DefaultCapacity;
}

/// <summary>
/// Pure GPU offscreen moving-pattern source for automated hardware-encoder benchmarks and CI
/// without touching a physical display. Frames are pre-uploaded once, then each frame is a
/// single CopyResource + VideoProcessorBlt into the NV12 pool followed by hardware encode.
/// </summary>
public sealed class OffscreenPatternCapturer : IDisposable
{
    public const int DefaultWidth = 1920;
    public const int DefaultHeight = 1080;
    private const int PhaseCount = 24;

    private readonly OffscreenPatternOptions _options;
    private readonly IDXGIAdapter1 _adapter;
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly ID3D11Multithread _multithread;
    private readonly List<ID3D11Texture2D> _patternFrames;
    private readonly GpuCapturePipeline _pipeline;
    private readonly object _gate = new();
    private int _phase;
    private long _frameCounter;
    private int _forceKeyframe;
    private bool _disposed;

    public OffscreenPatternCapturer(OffscreenPatternOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        if (options.Width < 2 || options.Width > 8192 || (options.Width & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Width must be an even value in [2, 8192].");
        if (options.Height < 2 || options.Height > 8192 || (options.Height & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Height must be an even value in [2, 8192].");
        if (options.Fps < 1 || options.Fps > 240)
            throw new ArgumentOutOfRangeException(nameof(options), "Fps must be in [1, 240].");
        if (options.Bitrate < 100_000 || options.Bitrate > 100_000_000)
            throw new ArgumentOutOfRangeException(nameof(options), "Bitrate must be in [100000, 100000000] bits per second.");
        if (options.SurfacePoolCapacity < 1 || options.SurfacePoolCapacity > 64)
            throw new ArgumentOutOfRangeException(nameof(options), "SurfacePoolCapacity must be in [1, 64].");

        _adapter = GpuDeviceHelper.FindBestHardwareAdapter();
        try
        {
            GpuDeviceHelper.CreateDevice(_adapter, out _device, out _context);
            _multithread = _context.QueryInterface<ID3D11Multithread>();
            _multithread.SetMultithreadProtected(true);
            GpuName = _adapter.Description1.Description;

            var encoderOptions = new HardwareEncoderOptions
            {
                Width = options.Width,
                Height = options.Height,
                Fps = options.Fps,
                Bitrate = options.Bitrate,
                Codec = options.Codec,
                GopFrames = options.GopFrames,
            };
            _pipeline = new GpuCapturePipeline(_device, _context, options.Width, options.Height,
                options.Width, options.Height, encoderOptions, options.SurfacePoolCapacity);
            _patternFrames = CreatePatternFrames(_device, _context, options.Width, options.Height);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public string GpuName { get; } = string.Empty;
    public HardwareVideoEncoder Encoder => _pipeline.Encoder;
    public Nv12SurfacePool SurfacePool => _pipeline.SurfacePool;
    public string EncoderName => _pipeline.Encoder.EncoderName;
    public bool IsHardware => _pipeline.Encoder.IsHardware;
    public bool UsesGpuSurface => _pipeline.Encoder.UsesGpuSurface;
    public VideoCodecKind ActualCodec => _pipeline.Encoder.Codec;
    public VideoCodecKind RequestedCodec => _pipeline.Encoder.RequestedCodec;
    public bool FellBackFromHevc => _pipeline.Encoder.FellBackFromHevc;
    public int Fps => _options.Fps;
    public int Width => _options.Width;
    public int Height => _options.Height;

    public EncodedFrameHandler? FrameEncoded
    {
        get => _pipeline.Encoder.FrameEncoded;
        set => _pipeline.Encoder.FrameEncoded = value;
    }

    /// <summary>
    /// Invoked at the start of every capture loop iteration so deferred host control changes
    /// (such as a pending bitrate target) are applied on the capture thread.
    /// </summary>
    public Action? OnCaptureIteration { get; set; }

    private void InvokeCaptureIteration()
    {
        try
        {
            OnCaptureIteration?.Invoke();
        }
        catch
        {
            // A host control callback must never terminate the capture loop.
        }
    }

    public void RequestKeyframe() => Interlocked.Exchange(ref _forceKeyframe, 1);

    public bool TrySetBitrate(int bitsPerSecond) => _pipeline.Encoder.TrySetBitrate(bitsPerSecond);

    /// <summary>
    /// Produces <paramref name="frameCount"/> offscreen frames paced in real time at the configured
    /// frame rate and submits them to the hardware encoder. Returns the number of submitted frames.
    /// </summary>
    public int RunFrames(int frameCount, CancellationToken cancellationToken = default)
    {
        if (frameCount < 0)
            throw new ArgumentOutOfRangeException(nameof(frameCount));
        if (_disposed)
            throw new ObjectDisposedException(nameof(OffscreenPatternCapturer));

        lock (_gate)
        {
            using var pacer = new HighResolutionFrameTimer();
            var watch = Stopwatch.StartNew();
            long frameTicks = Math.Max(1, Stopwatch.Frequency / _options.Fps);
            long startTicks = watch.ElapsedTicks;
            int submitted = 0;

            for (int i = 0; i < frameCount && !cancellationToken.IsCancellationRequested; i++)
            {
                InvokeCaptureIteration();
                if (i > 0)
                {
                    long due = startTicks + i * frameTicks;
                    while (!cancellationToken.IsCancellationRequested)
                    {
                        long remaining = due - watch.ElapsedTicks;
                        if (remaining <= 0)
                            break;
                        // Wait in short slices and keep draining encoder output so completed frames
                        // are delivered immediately instead of waiting for the next frame tick.
                        double remainingMs = remaining * 1000.0 / Stopwatch.Frequency;
                        pacer.WaitForMilliseconds(Math.Min(remainingMs, 1.0), cancellationToken);
                        _pipeline.Pump();
                    }
                }
                if (cancellationToken.IsCancellationRequested)
                    break;

                while (!_pipeline.Encoder.CanAcceptInput)
                {
                    _pipeline.Pump();
                    if (cancellationToken.IsCancellationRequested)
                        break;
                    pacer.WaitForMilliseconds(0.5, cancellationToken);
                }
                if (cancellationToken.IsCancellationRequested)
                    break;

                CopyNextPatternFrame();
                bool firstFrame = _frameCounter == 0;
                bool requested = Interlocked.Exchange(ref _forceKeyframe, 0) != 0;
                bool forceKey = firstFrame || requested;
                uint timestampUs = unchecked((uint)(_frameCounter * 1_000_000L / _options.Fps));
                bool accepted = _pipeline.SubmitCurrentSource(timestampUs, forceKey, TimeSpan.FromMilliseconds(100));
                if (!accepted)
                {
                    Interlocked.Exchange(ref _forceKeyframe, 1);
                    throw new InvalidOperationException("The hardware encoder rejected a frame that should have been accepted.");
                }
                _frameCounter++;
                submitted++;
                _pipeline.Pump();
            }

            _pipeline.Drain(TimeSpan.FromSeconds(3));
            return submitted;
        }
    }

    public Task<int> RunFramesAsync(int frameCount, CancellationToken cancellationToken = default)
        => Task.Factory.StartNew(() => RunFrames(frameCount, cancellationToken), cancellationToken,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private void CopyNextPatternFrame()
    {
        _context.CopyResource(_pipeline.SourceTexture, _patternFrames[_phase]);
        _phase = (_phase + 1) % PhaseCount;
    }

    private static List<ID3D11Texture2D> CreatePatternFrames(ID3D11Device device, ID3D11DeviceContext context, int width, int height)
    {
        var frames = new List<ID3D11Texture2D>(PhaseCount);
        var pixels = new uint[width * height];
        try
        {
            for (int frame = 0; frame < PhaseCount; frame++)
            {
                FillPattern(pixels, width, height, frame);
                ID3D11Texture2D texture = device.CreateTexture2D(new Texture2DDescription(
                    Format.B8G8R8A8_UNorm, width, height, 1, 1, BindFlags.None));
                frames.Add(texture);
                context.UpdateSubresource(pixels, texture, 0, width * sizeof(uint));
            }
            return frames;
        }
        catch
        {
            foreach (ID3D11Texture2D texture in frames)
                texture.Dispose();
            throw;
        }
    }

    private static void FillPattern(uint[] pixels, int width, int height, int frame)
    {
        int xOffset = frame * Math.Max(1, width / 24);
        int yOffset = frame * Math.Max(1, height / 24);
        int markerX = frame * Math.Max(1, width * 70 / 1920);
        int markerY = Math.Max(1, height / 9) + frame * Math.Max(1, height * 28 / 1080);
        int markerWidth = Math.Max(1, width * 180 / 1920);
        int markerHeight = Math.Max(1, height * 120 / 1080);
        for (int y = 0; y < height; y++)
        {
            int movedY = (y + yOffset) % height;
            int row = y * width;
            for (int x = 0; x < width; x++)
            {
                int movedX = (x + xOffset) % width;
                int checker = ((movedX / 64 + movedY / 48) & 1) * 75;
                uint red = (uint)(32 + movedX * 145 / width + checker);
                uint green = (uint)(25 + movedY * 140 / height + checker);
                uint blue = (uint)(35 + (movedX / 160 % 4) * 38 + checker);
                bool marker = x >= markerX && x < markerX + markerWidth && y >= markerY && y < markerY + markerHeight;
                pixels[row + x] = marker ? 0xFFFFE020u : 0xFF000000u | red << 16 | green << 8 | blue;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _pipeline?.Dispose();
        if (_patternFrames is not null)
        {
            foreach (ID3D11Texture2D texture in _patternFrames)
                texture.Dispose();
        }
        _multithread?.Dispose();
        _context?.Dispose();
        _device?.Dispose();
        _adapter?.Dispose();
    }
}
