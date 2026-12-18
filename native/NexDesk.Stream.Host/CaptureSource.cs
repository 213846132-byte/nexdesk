using System;
using System.Threading;
using System.Threading.Tasks;
using NexDesk.Stream.Core;

namespace NexDesk.Stream.Host;

/// <summary>
/// Hardware-accelerated capture source feeding <see cref="NativeStreamHost"/>: encoded Annex-B
/// frames plus cursor shape/position updates. Implemented by <see cref="DxgiCaptureSource"/>
/// (real desktop) and <see cref="OffscreenCaptureSource"/> (test/CI pattern source).
/// </summary>
public interface IVideoCaptureSource : IDisposable
{
    int Width { get; }
    int Height { get; }
    int Fps { get; }
    VideoCodecKind RequestedCodec { get; }
    VideoCodecKind ActualCodec { get; }
    bool IsHardware { get; }
    bool UsesGpuSurface { get; }
    string GpuName { get; }
    string EncoderName { get; }

    /// <summary>Current target bitrate in bits per second.</summary>
    int TargetBitrate { get; }

    EncodedFrameHandler? FrameEncoded { get; set; }
    Action<CursorPosMessage>? OnCursorPosition { get; set; }
    Action<CursorShapeMessage>? OnCursorShape { get; set; }

    /// <summary>
    /// Optional host callback invoked at the start of every capture-loop iteration so deferred
    /// control changes (such as a new target bitrate) are applied on the capture thread instead of
    /// the UDP receive thread.
    /// </summary>
    Action? OnCaptureIteration { get; set; }

    void RequestKeyframe();
    bool TrySetBitrate(int bitsPerSecond);
    Task RunAsync(CancellationToken cancellationToken);
}

/// <summary>Adapts <see cref="DxgiDesktopCapturer"/> to <see cref="IVideoCaptureSource"/>.</summary>
public sealed class DxgiCaptureSource : IVideoCaptureSource
{
    public DxgiCaptureSource(DxgiDesktopCapturerOptions options)
    {
        if (options is null)
            throw new ArgumentNullException(nameof(options));
        Capturer = new DxgiDesktopCapturer(options);
        Fps = options.Fps;
    }

    public DxgiDesktopCapturer Capturer { get; }
    public int Width => Capturer.OutputWidth;
    public int Height => Capturer.OutputHeight;
    public int Fps { get; }
    public VideoCodecKind RequestedCodec => Capturer.RequestedCodec;
    public VideoCodecKind ActualCodec => Capturer.ActualCodec;
    public bool IsHardware => Capturer.IsHardware;
    public bool UsesGpuSurface => Capturer.UsesGpuSurface;
    public string GpuName => Capturer.GpuName;
    public string EncoderName => Capturer.EncoderName;
    public int TargetBitrate => Capturer.TargetBitrate;

    public EncodedFrameHandler? FrameEncoded
    {
        get => Capturer.FrameEncoded;
        set => Capturer.FrameEncoded = value;
    }

    public Action<CursorPosMessage>? OnCursorPosition
    {
        get => Capturer.OnCursorPosition;
        set => Capturer.OnCursorPosition = value;
    }

    public Action<CursorShapeMessage>? OnCursorShape
    {
        get => Capturer.OnCursorShape;
        set => Capturer.OnCursorShape = value;
    }

    public Action? OnCaptureIteration
    {
        get => Capturer.OnCaptureIteration;
        set => Capturer.OnCaptureIteration = value;
    }

    public void RequestKeyframe() => Capturer.RequestKeyframe();
    public bool TrySetBitrate(int bitsPerSecond) => Capturer.TrySetBitrate(bitsPerSecond);
    public Task RunAsync(CancellationToken cancellationToken) => Capturer.RunAsync(cancellationToken);
    public void Dispose() => Capturer.Dispose();
}

/// <summary>
/// Adapts <see cref="OffscreenPatternCapturer"/> to <see cref="IVideoCaptureSource"/>. Runs the
/// moving pattern continuously until cancelled; cursor updates can be injected with
/// <see cref="EmitCursorPosition"/> / <see cref="EmitCursorShape"/> for automated tests.
/// </summary>
public sealed class OffscreenCaptureSource : IVideoCaptureSource
{
    public OffscreenCaptureSource(OffscreenPatternOptions options)
    {
        if (options is null)
            throw new ArgumentNullException(nameof(options));
        Capturer = new OffscreenPatternCapturer(options);
        Width = options.Width;
        Height = options.Height;
        Fps = options.Fps;
    }

    public OffscreenPatternCapturer Capturer { get; }
    public int Width { get; }
    public int Height { get; }
    public int Fps { get; }
    public VideoCodecKind RequestedCodec => Capturer.RequestedCodec;
    public VideoCodecKind ActualCodec => Capturer.ActualCodec;
    public bool IsHardware => Capturer.IsHardware;
    public bool UsesGpuSurface => Capturer.UsesGpuSurface;
    public string GpuName => Capturer.GpuName;
    public string EncoderName => Capturer.EncoderName;
    public int TargetBitrate => Capturer.Encoder.TargetBitrate;

    public EncodedFrameHandler? FrameEncoded
    {
        get => Capturer.FrameEncoded;
        set => Capturer.FrameEncoded = value;
    }

    public Action<CursorPosMessage>? OnCursorPosition { get; set; }
    public Action<CursorShapeMessage>? OnCursorShape { get; set; }

    public Action? OnCaptureIteration
    {
        get => Capturer.OnCaptureIteration;
        set => Capturer.OnCaptureIteration = value;
    }

    public void EmitCursorPosition(CursorPosMessage message)
    {
        if (message is null) throw new ArgumentNullException(nameof(message));
        OnCursorPosition?.Invoke(message);
    }

    public void EmitCursorShape(CursorShapeMessage message)
    {
        if (message is null) throw new ArgumentNullException(nameof(message));
        OnCursorShape?.Invoke(message);
    }

    public void RequestKeyframe() => Capturer.RequestKeyframe();
    public bool TrySetBitrate(int bitsPerSecond) => Capturer.TrySetBitrate(bitsPerSecond);

    public Task RunAsync(CancellationToken cancellationToken)
        => Task.Factory.StartNew(
            () =>
            {
                try
                {
                    Capturer.RunFrames(int.MaxValue, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Normal shutdown.
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

    public void Dispose() => Capturer.Dispose();
}
