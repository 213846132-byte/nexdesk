using System;
using System.Threading;
using Vortice;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace NexDesk.Stream.Host;

/// <summary>
/// GPU frame pipeline shared by the DXGI desktop capturer and the offscreen pattern capturer:
/// RGB/BGRA source texture -> video processor blt into a pooled NV12 texture -> hardware encoder.
/// </summary>
internal sealed class GpuCapturePipeline : IDisposable
{
    private readonly ID3D11DeviceContext _context;
    private readonly ID3D11VideoDevice? _videoDevice;
    private readonly ID3D11VideoContext? _videoContext;
    private readonly ID3D11VideoProcessorEnumerator? _enumerator;
    private readonly ID3D11VideoProcessor? _processor;
    private readonly ID3D11Texture2D? _rgbTexture;
    private readonly ID3D11VideoProcessorInputView? _inputView;
    private readonly VideoProcessorStream[]? _streams;
    private readonly Nv12SurfacePool? _pool;
    private readonly HardwareVideoEncoder? _encoder;
    private bool _disposed;

    public GpuCapturePipeline(
        ID3D11Device device,
        ID3D11DeviceContext context,
        int sourceWidth,
        int sourceHeight,
        int outputWidth,
        int outputHeight,
        HardwareEncoderOptions encoderOptions,
        int poolCapacity,
        ModeRotation rotation = ModeRotation.Identity)
    {
        if (device is null) throw new ArgumentNullException(nameof(device));
        if (context is null) throw new ArgumentNullException(nameof(context));
        _context = context;
        try
        {
            _videoDevice = device.QueryInterface<ID3D11VideoDevice>();
            _videoContext = context.QueryInterface<ID3D11VideoContext>();
            var rate = new Rational(encoderOptions.Fps, 1);
            _enumerator = _videoDevice.CreateVideoProcessorEnumerator(new VideoProcessorContentDescription
            {
                InputFrameFormat = VideoFrameFormat.Progressive,
                InputFrameRate = rate,
                OutputFrameRate = rate,
                InputWidth = sourceWidth,
                InputHeight = sourceHeight,
                OutputWidth = outputWidth,
                OutputHeight = outputHeight,
                Usage = VideoUsage.PlaybackNormal,
            });
            _processor = _videoDevice.CreateVideoProcessor(_enumerator, 0);
            _videoContext.VideoProcessorSetStreamAutoProcessingMode(_processor, 0, false);
            _videoContext.VideoProcessorSetStreamSourceRect(_processor, 0, true, new RawRect(0, 0, sourceWidth, sourceHeight));
            _videoContext.VideoProcessorSetStreamDestRect(_processor, 0, true, new RawRect(0, 0, outputWidth, outputHeight));
            _videoContext.VideoProcessorSetOutputTargetRect(_processor, true, new RawRect(0, 0, outputWidth, outputHeight));
            if (rotation is ModeRotation.Rotate90 or ModeRotation.Rotate180 or ModeRotation.Rotate270)
            {
                _videoContext.VideoProcessorSetStreamRotation(_processor, 0, true,
                    (Vortice.Direct3D11.VideoProcessorRotation)((int)rotation - 1));
            }

            _rgbTexture = device.CreateTexture2D(new Texture2DDescription(
                Format.B8G8R8A8_UNorm, sourceWidth, sourceHeight, 1, 1, BindFlags.None));
            _inputView = _videoDevice.CreateVideoProcessorInputView(_rgbTexture, _enumerator,
                new VideoProcessorInputViewDescription { ViewDimension = VideoProcessorInputViewDimension.Texture2D });
            _streams = new[] { new VideoProcessorStream { Enable = true, InputSurface = _inputView } };
            _pool = new Nv12SurfacePool(device, _videoDevice, _enumerator, outputWidth, outputHeight, poolCapacity);
            _encoder = new HardwareVideoEncoder(device, encoderOptions);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public ID3D11Texture2D SourceTexture => _rgbTexture ?? throw new ObjectDisposedException(nameof(GpuCapturePipeline));
    public Nv12SurfacePool SurfacePool => _pool ?? throw new ObjectDisposedException(nameof(GpuCapturePipeline));
    public HardwareVideoEncoder Encoder => _encoder ?? throw new ObjectDisposedException(nameof(GpuCapturePipeline));

    /// <summary>Copies a source BGRA texture into the pipeline's input texture (single GPU CopyResource).</summary>
    public void CopySourceFrom(ID3D11Texture2D source)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        if (_disposed || _rgbTexture is null)
            throw new ObjectDisposedException(nameof(GpuCapturePipeline));
        _context.CopyResource(_rgbTexture, source);
    }

    /// <summary>Blt the current RGB input texture into a pooled NV12 surface and submit it to the encoder.</summary>
    public bool SubmitCurrentSource(uint timestampUs, bool forceKeyframe, TimeSpan? acquireTimeout = null)
    {
        if (_disposed || _videoContext is null || _processor is null || _pool is null || _encoder is null || _streams is null)
            throw new ObjectDisposedException(nameof(GpuCapturePipeline));

        Nv12SurfaceLease lease = _pool.Acquire(acquireTimeout ?? Nv12SurfacePool.DefaultAcquireTimeout);
        bool transferred = false;
        try
        {
            _videoContext.VideoProcessorBlt(_processor, lease.OutputView, 0, 1, _streams);
            transferred = _encoder.SubmitFrame(lease, timestampUs, forceKeyframe);
            return transferred;
        }
        finally
        {
            if (!transferred)
                lease.Dispose();
        }
    }

    public void Pump() => _encoder?.Pump();

    public bool Drain(TimeSpan timeout) => _encoder?.Drain(timeout) ?? true;

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _encoder?.Dispose();
        _pool?.Dispose();
        _inputView?.Dispose();
        _rgbTexture?.Dispose();
        _processor?.Dispose();
        _enumerator?.Dispose();
        _videoContext?.Dispose();
        _videoDevice?.Dispose();
    }
}
