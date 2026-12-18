using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NexDesk.Stream.Core;
using SharpGen.Runtime;
using Vortice;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace NexDesk.Stream.Host;

/// <summary>Creation parameters for <see cref="DxgiDesktopCapturer"/>.</summary>
public sealed class DxgiDesktopCapturerOptions
{
    /// <summary>Zero-based index among desktop-attached DXGI outputs.</summary>
    public int DisplayIndex { get; init; }

    public int Fps { get; init; } = 60;

    /// <summary>Initial target bitrate in bits per second.</summary>
    public int Bitrate { get; init; } = 8_000_000;

    public VideoCodecKind Codec { get; init; } = VideoCodecKind.H264;

    /// <summary>Optional maximum encoded width; 0 = native display size. Height keeps aspect ratio.</summary>
    public int MaxWidth { get; init; }

    public int SurfacePoolCapacity { get; init; } = Nv12SurfacePool.DefaultCapacity;

    public int GopFrames { get; init; } = -1;

    /// <summary>Initial backoff before recreating a lost duplication; doubles up to 1 second.</summary>
    public TimeSpan RecoveryBackoff { get; init; } = TimeSpan.FromMilliseconds(100);
}

/// <summary>
/// DXGI Desktop Duplication desktop capture with a single AcquireNextFrame per frame handling both
/// the desktop image and the hardware cursor. Changed desktop frames are blitted on the GPU into
/// the fixed NV12 pool and submitted to the hardware encoder; cursor-only updates never encode a
/// video frame. Frame pacing uses a high resolution waitable timer (30/60/120/144 fps supported).
/// Recoverable DXGI failures (access lost, session disconnect, secure desktop, mode switch) tear down
/// the duplication and rebuild it with exponential backoff instead of crashing the process.
/// </summary>
public sealed class DxgiDesktopCapturer : IDisposable
{
    private readonly DxgiDesktopCapturerOptions _options;
    private readonly object _lifecycleGate = new();
    private CancellationTokenSource? _disposeCts = new();
    private DesktopSession? _session;
    private int _bitrate;
    private int _pendingKeyframe;
    private volatile bool _disposed;
    private long _capturedFrames;
    private long _encodedFrames;
    private long _recoveryCount;
    private volatile string _lastRecoveryReason = string.Empty;
    private volatile string _encoderName = string.Empty;
    private volatile string _gpuName = string.Empty;
    private volatile bool _usesGpuSurface;
    private volatile bool _isHardware;
    private volatile bool _fallbackFromHevc;
    private int _actualCodecValue;
    private int _outputWidth;
    private int _outputHeight;

    public DxgiDesktopCapturer(DxgiDesktopCapturerOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        if (options.DisplayIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "DisplayIndex must be non-negative.");
        if (options.Fps < 1 || options.Fps > 240)
            throw new ArgumentOutOfRangeException(nameof(options), "Fps must be in [1, 240].");
        if (options.Bitrate < 100_000 || options.Bitrate > 100_000_000)
            throw new ArgumentOutOfRangeException(nameof(options), "Bitrate must be in [100000, 100000000] bits per second.");
        if (options.SurfacePoolCapacity < 1 || options.SurfacePoolCapacity > 64)
            throw new ArgumentOutOfRangeException(nameof(options), "SurfacePoolCapacity must be in [1, 64].");
        if (options.MaxWidth < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxWidth must be non-negative.");
        _bitrate = options.Bitrate;
    }

    /// <summary>Encoded Annex-B H.264/HEVC access units (forwarded from the current hardware encoder).</summary>
    public EncodedFrameHandler? FrameEncoded { get; set; }

    /// <summary>Hardware cursor position/visibility updates (aligned with CursorPosMessage).</summary>
    public Action<CursorPosMessage>? OnCursorPosition { get; set; }

    /// <summary>Hardware cursor shape changes after CRC32 deduplication (aligned with CursorShapeMessage).</summary>
    public Action<CursorShapeMessage>? OnCursorShape { get; set; }

    /// <summary>Notified whenever the duplication is being rebuilt (diagnostics only).</summary>
    public Action<string>? OnRecovering { get; set; }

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

    public long CapturedFrames => Interlocked.Read(ref _capturedFrames);
    public long EncodedFrames => Interlocked.Read(ref _encodedFrames);
    public long RecoveryCount => Interlocked.Read(ref _recoveryCount);
    public string LastRecoveryReason => _lastRecoveryReason;
    public string EncoderName => _encoderName;
    public string GpuName => _gpuName;
    public bool UsesGpuSurface => _usesGpuSurface;
    public bool IsHardware => _isHardware;
    public bool FellBackFromHevc => _fallbackFromHevc;
    public VideoCodecKind ActualCodec => (VideoCodecKind)Volatile.Read(ref _actualCodecValue);
    public VideoCodecKind RequestedCodec => _options.Codec;
    public int TargetBitrate => Volatile.Read(ref _bitrate);
    public int OutputWidth => Volatile.Read(ref _outputWidth);
    public int OutputHeight => Volatile.Read(ref _outputHeight);
    public CursorShapeTracker? CursorTracker => _session?.Tracker;

    /// <summary>
    /// Requests an IDR keyframe. If the desktop is static the last captured frame is re-submitted
    /// as an IDR on the next frame interval without waiting for desktop movement.
    /// </summary>
    public void RequestKeyframe()
    {
        Interlocked.Exchange(ref _pendingKeyframe, 1);
        _session?.RequestKeyframe();
    }

    /// <summary>
    /// Dynamically adjusts the encoder bitrate (ABR hook). The new value is remembered across
    /// duplication recovery and applied to the current encoder immediately.
    /// </summary>
    public bool TrySetBitrate(int bitsPerSecond)
    {
        if (bitsPerSecond < 100_000 || bitsPerSecond > 100_000_000)
            return false;
        Volatile.Write(ref _bitrate, bitsPerSecond);
        HardwareVideoEncoder? encoder = _session?.Pipeline.Encoder;
        return encoder is null || encoder.TrySetBitrate(bitsPerSecond);
    }

    /// <summary>Blocking capture loop. Returns when cancelled or disposed (recoverable errors are retried).</summary>
    public void Run(CancellationToken cancellationToken = default)
    {
        CancellationTokenSource linked;
        lock (_lifecycleGate)
        {
            if (_disposed || _disposeCts is null)
                throw new ObjectDisposedException(nameof(DxgiDesktopCapturer));
            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        }

        using (linked)
        {
            CancellationToken ct = linked.Token;
            int initialBackoffMs = Math.Max(25, (int)_options.RecoveryBackoff.TotalMilliseconds);
            int backoffMs = initialBackoffMs;

            while (!ct.IsCancellationRequested)
            {
                DesktopSession? session = null;
                bool hadContact = false;
                try
                {
                    session = new DesktopSession(this, _options);
                    UpdateSnapshot(session);
                    Volatile.Write(ref _session, session);
                    if (Interlocked.Exchange(ref _pendingKeyframe, 0) != 0)
                        session.RequestKeyframe();
                    session.Run(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (SharpGenException error) when (IsRecoverableError(error.ResultCode.Code))
                {
                    // Only classified recoverable DXGI/access failures rebuild the duplication;
                    // every other failure is surfaced to the caller instead of being retried forever.
                    hadContact = session?.HadContact == true;
                    RecordRecovery($"0x{error.ResultCode.Code:X8} {error.Message}");
                }
                finally
                {
                    Volatile.Write(ref _session, null);
                    session?.Dispose();
                }

                if (ct.IsCancellationRequested)
                    break;
                if (hadContact)
                    backoffMs = initialBackoffMs;
                WaitBackoff(backoffMs, ct);
                backoffMs = Math.Min(backoffMs * 2, Math.Max(initialBackoffMs, 1000));
            }
        }
    }

    /// <summary>Starts the blocking capture loop on a dedicated long-running thread.</summary>
    public Task RunAsync(CancellationToken cancellationToken = default)
        => Task.Factory.StartNew(() => Run(cancellationToken), cancellationToken,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private void WaitBackoff(int milliseconds, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return;
        try
        {
            ct.WaitHandle.WaitOne(milliseconds);
        }
        catch (ObjectDisposedException)
        {
            // Linked token source was disposed during shutdown.
        }
    }

    private void RecordRecovery(string reason)
    {
        Interlocked.Increment(ref _recoveryCount);
        _lastRecoveryReason = reason;
        try
        {
            OnRecovering?.Invoke(reason);
        }
        catch
        {
            // Diagnostic callbacks must never break recovery.
        }
    }

    private void UpdateSnapshot(DesktopSession session)
    {
        HardwareVideoEncoder encoder = session.Pipeline.Encoder;
        _encoderName = encoder.EncoderName;
        _gpuName = session.GpuName;
        _usesGpuSurface = encoder.UsesGpuSurface;
        _isHardware = encoder.IsHardware;
        _fallbackFromHevc = encoder.FellBackFromHevc;
        Volatile.Write(ref _actualCodecValue, (int)encoder.Codec);
        Volatile.Write(ref _outputWidth, encoder.Width);
        Volatile.Write(ref _outputHeight, encoder.Height);
    }

    internal void InvokeFrameEncoded(ReadOnlySpan<byte> data, bool isKeyFrame, bool isHevc, uint timestampUs, double latencyMs)
    {
        Interlocked.Increment(ref _encodedFrames);
        FrameEncoded?.Invoke(data, isKeyFrame, isHevc, timestampUs, latencyMs);
    }

    internal void InvokeCursorPosition(CursorPosMessage message)
    {
        try
        {
            OnCursorPosition?.Invoke(message);
        }
        catch
        {
            // A UI callback must not kill the capture loop.
        }
    }

    internal void InvokeCursorShape(CursorShapeMessage message)
    {
        try
        {
            OnCursorShape?.Invoke(message);
        }
        catch
        {
            // A UI callback must not kill the capture loop.
        }
    }

    internal int CurrentBitrate => Volatile.Read(ref _bitrate);

    public void Dispose()
    {
        CancellationTokenSource? cts;
        lock (_lifecycleGate)
        {
            if (_disposed)
                return;
            _disposed = true;
            cts = _disposeCts;
            _disposeCts = null;
        }
        if (cts is not null)
        {
            // The capture loop owns and disposes the live session in its finally block; Dispose only
            // signals cancellation so it can never race with GPU resources in active use.
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already cancelled/disposed during shutdown.
            }
            cts.Dispose();
        }
    }

    private const int InvalidCall = unchecked((int)0x887A0001);
    private const int DeviceRemoved = unchecked((int)0x887A0005);
    private const int DeviceReset = unchecked((int)0x887A0007);
    private const int NotCurrentlyAvailable = unchecked((int)0x887A0022);
    private const int AccessLost = unchecked((int)0x887A0026);
    private const int WaitTimeout = unchecked((int)0x887A0027);
    private const int SessionDisconnected = unchecked((int)0x887A0028);
    private const int DxgiAccessDenied = unchecked((int)0x887A002B);
    private const int Win32AccessDenied = unchecked((int)0x80070005);

    /// <summary>True for DXGI/HRESULT codes after which recreating the duplication can recover.</summary>
    public static bool IsRecoverableError(int hresult) => hresult is
        AccessLost or SessionDisconnected or Win32AccessDenied or DxgiAccessDenied or
        NotCurrentlyAvailable or DeviceRemoved or DeviceReset or InvalidCall;

    private sealed class DesktopSession : IDisposable
    {
        private const int MoreData = unchecked((int)0x887A0003);
        private const int MaxCursorBufferBytes = 1024 * 1024;

        private readonly DxgiDesktopCapturer _owner;
        private readonly DxgiDesktopCapturerOptions _options;
        private readonly IDXGIAdapter1? _adapter;
        private readonly IDXGIOutput1? _output;
        private readonly ID3D11Device? _device;
        private readonly ID3D11DeviceContext? _context;
        private readonly ID3D11Multithread? _multithread;
        private readonly IDXGIOutputDuplication? _duplication;
        private readonly GpuCapturePipeline? _pipeline;
        private readonly CursorShapeTracker _tracker;
        private readonly Stopwatch _watch = Stopwatch.StartNew();
        private readonly int _fps;
        private IntPtr _cursorBuffer;
        private int _cursorBufferSize;
        private bool _cursorVisible = true;
        private bool _needsKeyframe = true;
        private int _forceKeyframe = 1;
        private bool _disposed;

        public bool HadContact { get; private set; }
        public string GpuName { get; } = string.Empty;
        public GpuCapturePipeline Pipeline => _pipeline ?? throw new ObjectDisposedException(nameof(DesktopSession));
        public CursorShapeTracker Tracker => _tracker;

        public DesktopSession(DxgiDesktopCapturer owner, DxgiDesktopCapturerOptions options)
        {
            _owner = owner;
            _options = options;
            _fps = options.Fps;
            _tracker = new CursorShapeTracker();
            _tracker.OnCursorShape = message => _owner.InvokeCursorShape(message);

            (IDXGIAdapter1 adapter, IDXGIOutput1 output) = GpuDeviceHelper.FindAttachedOutput(options.DisplayIndex);
            _adapter = adapter;
            _output = output;
            try
            {
                GpuDeviceHelper.CreateDevice(adapter, out ID3D11Device device, out ID3D11DeviceContext context);
                _device = device;
                _context = context;
                _multithread = context.QueryInterface<ID3D11Multithread>();
                _multithread.SetMultithreadProtected(true);
                GpuName = adapter.Description1.Description;

                _duplication = output.DuplicateOutput(device);
                OutduplDescription duplicationDescription = _duplication.Description;
                ModeDescription mode = duplicationDescription.ModeDescription;
                RawRect bounds = output.Description.DesktopCoordinates;

                int sourceWidth = mode.Width > 0 ? mode.Width : Math.Max(2, bounds.Right - bounds.Left);
                int sourceHeight = mode.Height > 0 ? mode.Height : Math.Max(2, bounds.Bottom - bounds.Top);
                int displayWidth = Math.Max(2, bounds.Right - bounds.Left);
                int displayHeight = Math.Max(2, bounds.Bottom - bounds.Top);
                int outputWidth = GpuDeviceHelper.AlignToEven(options.MaxWidth > 0 ? Math.Min(displayWidth, options.MaxWidth) : displayWidth);
                int outputHeight = Math.Max(2, GpuDeviceHelper.AlignToEven((int)Math.Round(displayHeight * (double)outputWidth / displayWidth)));
                if (outputWidth < 2 || outputWidth > ushort.MaxValue || outputHeight < 2 || outputHeight > ushort.MaxValue)
                    throw new InvalidOperationException("Display dimensions cannot be encoded.");

                var encoderOptions = new HardwareEncoderOptions
                {
                    Width = outputWidth,
                    Height = outputHeight,
                    Fps = options.Fps,
                    Bitrate = _owner.CurrentBitrate,
                    Codec = options.Codec,
                    GopFrames = options.GopFrames,
                };
                _pipeline = new GpuCapturePipeline(device, context, sourceWidth, sourceHeight,
                    outputWidth, outputHeight, encoderOptions, options.SurfacePoolCapacity, duplicationDescription.Rotation);
                _pipeline.Encoder.FrameEncoded = (data, isKey, isHevc, timestampUs, latencyMs) =>
                    _owner.InvokeFrameEncoded(data, isKey, isHevc, timestampUs, latencyMs);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void RequestKeyframe() => Interlocked.Exchange(ref _forceKeyframe, 1);

        public void Run(CancellationToken ct)
        {
            if (_duplication is null || _pipeline is null || _context is null)
                throw new InvalidOperationException("Capture session is not initialized.");

            using var pacer = new HighResolutionFrameTimer();
            long frameTicks = Math.Max(1, Stopwatch.Frequency / _fps);
            long nextFrameTicks = 0;
            bool hasDesktop = false;

            while (!ct.IsCancellationRequested)
            {
                _owner.InvokeCaptureIteration();
                _pipeline.Pump();
                long now = _watch.ElapsedTicks;
                if (!_pipeline.Encoder.CanAcceptInput)
                {
                    // Hardware encoder has no free input credit yet; keep pumping without acquiring
                    // new desktop frames so DXGI coalesces updates instead of us building a queue.
                    pacer.WaitForMilliseconds(1.0, ct);
                    continue;
                }
                if (now < nextFrameTicks)
                {
                    // Wait in <=1 ms slices; the next loop iteration pumps the encoder so finished
                    // frames are delivered with sub-millisecond latency rather than at the next tick.
                    double remainingMs = (nextFrameTicks - now) * 1000.0 / Stopwatch.Frequency;
                    pacer.WaitForMilliseconds(Math.Min(remainingMs, 1.0), ct);
                    continue;
                }

                bool forceKey = Volatile.Read(ref _forceKeyframe) != 0;
                Result acquired = _duplication.AcquireNextFrame(0, out OutduplFrameInfo frameInfo, out IDXGIResource? resource);
                if (acquired.Success)
                {
                    HadContact = true;
                    try
                    {
                        ProcessCursor(frameInfo);
                        bool hasNewDesktop = frameInfo.AccumulatedFrames > 0 && resource is not null;
                        if (hasNewDesktop)
                        {
                            using ID3D11Texture2D source = resource!.QueryInterface<ID3D11Texture2D>();
                            _pipeline.CopySourceFrom(source);
                            hasDesktop = true;
                        }

                        // Encode only real desktop changes or an explicitly requested keyframe
                        // (re-encoding the last desktop image); cursor-only frames never encode.
                        bool shouldEncode = hasNewDesktop || (forceKey && hasDesktop);
                        if (shouldEncode && _pipeline.Encoder.CanAcceptInput)
                        {
                            bool key = forceKey || _needsKeyframe;
                            if (key)
                            {
                                Interlocked.Exchange(ref _forceKeyframe, 0);
                                _needsKeyframe = false;
                            }
                            uint timestampUs = unchecked((uint)(_watch.ElapsedTicks * 1_000_000L / Stopwatch.Frequency));
                            bool submitted = _pipeline.SubmitCurrentSource(timestampUs, key);
                            if (submitted)
                                Interlocked.Increment(ref _owner._capturedFrames);
                            else if (key)
                            {
                                Interlocked.Exchange(ref _forceKeyframe, 1);
                                _needsKeyframe = true;
                            }
                        }
                    }
                    finally
                    {
                        // Always release the acquired resource before releasing the duplication frame,
                        // even when cursor processing or the GPU copy throws.
                        resource?.Dispose();
                        _duplication.ReleaseFrame();
                    }
                }
                else if (acquired.Code == WaitTimeout)
                {
                    HadContact = true;
                }
                else
                {
                    acquired.CheckError();
                }

                long after = _watch.ElapsedTicks;
                nextFrameTicks = Math.Max(nextFrameTicks + frameTicks, after);
            }
        }

        private unsafe void ProcessCursor(in OutduplFrameInfo info)
        {
            bool visible = info.PointerPosition.Visible;
            if (info.LastMouseUpdateTime != 0)
            {
                _cursorVisible = visible;
                var position = new CursorPosMessage
                {
                    X = info.PointerPosition.Position.X,
                    Y = info.PointerPosition.Position.Y,
                    Visible = visible,
                };
                _owner.InvokeCursorPosition(position);
            }
            else
            {
                visible = _cursorVisible;
            }

            int shapeBufferSize = info.PointerShapeBufferSize;
            if (shapeBufferSize <= 0 || _duplication is null)
                return;

            if (shapeBufferSize > MaxCursorBufferBytes)
                return;
            EnsureCursorBuffer(shapeBufferSize);
            if (_cursorBuffer == IntPtr.Zero)
                return;

            Result result = _duplication.GetFramePointerShape(_cursorBufferSize, _cursorBuffer, out int requiredSize, out OutduplPointerShapeInfo shapeInfo);
            if (result.Failure && result.Code == MoreData && requiredSize > _cursorBufferSize && requiredSize <= MaxCursorBufferBytes)
            {
                EnsureCursorBuffer(requiredSize);
                result = _duplication.GetFramePointerShape(_cursorBufferSize, _cursorBuffer, out requiredSize, out shapeInfo);
            }
            if (result.Failure)
            {
                if (result.Code != MoreData)
                    result.CheckError();
                return;
            }
            if (requiredSize <= 0)
                return;

            int bytes = Math.Min(requiredSize, _cursorBufferSize);
            var raw = new ReadOnlySpan<byte>((void*)_cursorBuffer, bytes);
            _tracker.ProcessDxgiShape(shapeInfo.Type, shapeInfo.Width, shapeInfo.Height, shapeInfo.Pitch,
                shapeInfo.HotSpot.X, shapeInfo.HotSpot.Y, visible, raw);
        }

        private void EnsureCursorBuffer(int requestedBytes)
        {
            int target = Math.Max(requestedBytes, 64 * 1024);
            if (target > MaxCursorBufferBytes)
                target = MaxCursorBufferBytes;
            if (target <= _cursorBufferSize && _cursorBuffer != IntPtr.Zero)
                return;
            if (_cursorBuffer != IntPtr.Zero)
                Marshal.FreeHGlobal(_cursorBuffer);
            _cursorBuffer = Marshal.AllocHGlobal(target);
            _cursorBufferSize = target;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            if (_cursorBuffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_cursorBuffer);
                _cursorBuffer = IntPtr.Zero;
                _cursorBufferSize = 0;
            }
            _pipeline?.Dispose();
            _duplication?.Dispose();
            _multithread?.Dispose();
            _context?.Dispose();
            _device?.Dispose();
            _output?.Dispose();
            _adapter?.Dispose();
        }
    }
}
