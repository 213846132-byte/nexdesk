using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using SharpGen.Runtime;
using Vortice;
using Vortice.Direct3D11;
using Vortice.DXGI;
using MapFlags = Vortice.Direct3D11.MapFlags;

namespace NexDesk.Stream.Viewer;

/// <summary>
/// Zero-copy D3D11 video renderer sharing the decoder's ID3D11Device. NV12 frames are converted to
/// BGRA by ID3D11VideoContext.VideoProcessorBlt straight into a flip-model swap chain back buffer
/// (window mode) or an offscreen BGRA texture (automation/test mode).
/// <list type="bullet">
/// <item>Swap chain: <c>CreateSwapChainForHwnd</c> with <c>FlipDiscard</c>, 2 buffers, DXGI tearing
/// probe (AllowTearing + Present(0, AllowTearing)) and <c>FrameLatencyWaitableObject</c> +
/// <c>MaximumFrameLatency = 1</c> for minimal present latency.</item>
/// <item>Input views are cached per (texture, mip slice, array slice); the decoder's
/// IMFDXGIBuffer SubresourceIndex becomes <c>Texture2D.ArraySlice</c> (FirstArraySlice), never a
/// hardcoded slice 0. Output views and the video processor are rebuilt on resize.</item>
/// <item>Aspect-fit letterboxing: <see cref="ContentRect"/> is the centered destination rectangle
/// (also used for WP-05 mouse mapping) and bars are filled with opaque black.</item>
/// </list>
/// </summary>
public sealed class D3D11VideoRenderer : IDisposable
{
    private readonly object _gate = new();
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private ID3D11VideoDevice _videoDevice = null!;
    private ID3D11VideoContext _videoContext = null!;
    private readonly bool _windowMode;

    private IDXGISwapChain1? _swapChain;
    private IDXGISwapChain2? _swapChain2;
    private IDXGIFactory2? _factory;
    private IntPtr _frameLatencyWaitable;
    private bool _frameLatencyWaitEnabled;
    private bool _tearingSupported;
    private bool _tearingEnabled;

    private ID3D11Texture2D? _outputTexture;
    private ID3D11VideoProcessorOutputView? _outputView;
    private ID3D11VideoProcessorEnumerator? _enumerator;
    private ID3D11VideoProcessor? _processor;
    private int _enumInputWidth;
    private int _enumInputHeight;
    private int _enumOutputWidth;
    private int _enumOutputHeight;

    private readonly Dictionary<InputViewKey, ID3D11VideoProcessorInputView> _inputViews = new();
    private readonly VideoProcessorStream[] _streams = new VideoProcessorStream[1];

    private int _outputWidth;
    private int _outputHeight;
    private int _sourceWidth;
    private int _sourceHeight;
    private ContentRect _contentRect;
    private bool _destRectValid;
    private bool _disposed;
    private long _renderedFrames;
    private double _lastRenderLatencyMs;

    public D3D11VideoRenderer(ID3D11Device device, int width, int height)
    {
        _device = device ?? throw new ArgumentNullException(nameof(device));
        if (width < 1 || height < 1)
            throw new ArgumentOutOfRangeException(nameof(width), "Offscreen output dimensions must be positive.");
        _windowMode = false;
        _context = device.ImmediateContext;
        try
        {
            InitVideoInterfaces();
            _outputWidth = width;
            _outputHeight = height;
            _outputTexture = CreateOffscreenTexture(width, height);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public D3D11VideoRenderer(ID3D11Device device, IntPtr hwnd, int width, int height)
    {
        _device = device ?? throw new ArgumentNullException(nameof(device));
        if (hwnd == IntPtr.Zero)
            throw new ArgumentException("A valid window handle is required for window-mode rendering.", nameof(hwnd));
        _windowMode = true;
        _context = device.ImmediateContext;
        try
        {
            InitVideoInterfaces();
            CreateSwapChain(hwnd, Math.Max(1, width), Math.Max(1, height));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void InitVideoInterfaces()
    {
        using (ID3D11Multithread multithread = _context.QueryInterface<ID3D11Multithread>())
            multithread.SetMultithreadProtected(true);
        _videoDevice = _device.QueryInterface<ID3D11VideoDevice>();
        _videoContext = _context.QueryInterface<ID3D11VideoContext>();
    }

    private ID3D11Texture2D CreateOffscreenTexture(int width, int height) =>
        _device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm, width, height, 1, 1, BindFlags.RenderTarget));

    private void CreateSwapChain(IntPtr hwnd, int width, int height)
    {
        using IDXGIDevice dxgiDevice = _device.QueryInterface<IDXGIDevice>();
        using IDXGIAdapter adapter = dxgiDevice.GetAdapter();
        _factory = adapter.GetParent<IDXGIFactory2>();

        bool allowTearing = false;
        try
        {
            using IDXGIFactory5? factory5 = _factory.QueryInterfaceOrNull<IDXGIFactory5>();
            if (factory5 is not null)
                allowTearing = factory5.PresentAllowTearing;
        }
        catch (SharpGenException)
        {
            allowTearing = false;
        }
        _tearingSupported = allowTearing;

        SwapChainFlags flags = SwapChainFlags.FrameLatencyWaitableObject;
        if (allowTearing)
            flags |= SwapChainFlags.AllowTearing;

        SwapChainDescription1 description = new SwapChainDescription1
        {
            Width = width,
            Height = height,
            Format = Format.B8G8R8A8_UNorm,
            Stereo = false,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput,
            BufferCount = 2,
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipDiscard,
            AlphaMode = AlphaMode.Ignore,
            Flags = flags,
        };

        IDXGISwapChain1? swapChain = null;
        try
        {
            swapChain = _factory.CreateSwapChainForHwnd(_device, hwnd, description, null, null);
        }
        catch (SharpGenException) when ((flags & SwapChainFlags.FrameLatencyWaitableObject) != 0)
        {
            // Some drivers reject FrameLatencyWaitableObject on FlipDiscard; retry without it.
            flags &= ~SwapChainFlags.FrameLatencyWaitableObject;
            description.Flags = flags;
            swapChain = _factory.CreateSwapChainForHwnd(_device, hwnd, description, null, null);
        }
        _swapChain = swapChain;

        try
        {
            _factory.MakeWindowAssociation(hwnd, WindowAssociationFlags.IgnoreAll);
        }
        catch (SharpGenException)
        {
            // Window association is a convenience (suppresses DXGI Alt+Enter handling).
        }

        _swapChain2 = _swapChain.QueryInterface<IDXGISwapChain2>();
        _swapChain2.MaximumFrameLatency = 1;
        if ((flags & SwapChainFlags.FrameLatencyWaitableObject) != 0)
        {
            _frameLatencyWaitable = _swapChain2.FrameLatencyWaitableObject;
            _frameLatencyWaitEnabled = _frameLatencyWaitable != IntPtr.Zero;
        }
        _tearingEnabled = allowTearing;
        _outputWidth = width;
        _outputHeight = height;
        _outputTexture = _swapChain.GetBuffer<ID3D11Texture2D>(0);
    }

    public bool IsWindowMode => _windowMode;
    public bool TearingSupported => _tearingSupported;
    public bool TearingEnabled => _tearingEnabled;
    public bool FrameLatencyWaitEnabled => _frameLatencyWaitEnabled;
    public int OutputWidth => Volatile.Read(ref _outputWidth);
    public int OutputHeight => Volatile.Read(ref _outputHeight);
    public int SourceWidth => Volatile.Read(ref _sourceWidth);
    public int SourceHeight => Volatile.Read(ref _sourceHeight);
    public long RenderedFrames => Interlocked.Read(ref _renderedFrames);
    public double LastRenderLatencyMs => Volatile.Read(ref _lastRenderLatencyMs);

    /// <summary>
    /// Current aspect-fit content rectangle in output pixels. Updated on every rendered frame and
    /// used by WP-05 to map remote video coordinates to client window coordinates.
    /// </summary>
    public ContentRect ContentRect
    {
        get { lock (_gate) return _contentRect; }
    }

    /// <summary>Cached input view count (diagnostics / leak regression).</summary>
    public int CachedInputViewCount
    {
        get { lock (_gate) return _inputViews.Count; }
    }

    // ---------------------------------------------------------------------
    // Rendering
    // ---------------------------------------------------------------------

    /// <summary>Renders and presents one decoded frame. The frame can be disposed right after.</summary>
    public void RenderFrame(DecodedVideoFrame frame)
    {
        if (frame is null)
            throw new ArgumentNullException(nameof(frame));
        RenderFrame(frame.Texture, frame.SubresourceIndex, frame.Width, frame.Height);
    }

    /// <summary>
    /// Blits one NV12 texture slice (SubresourceIndex = array slice for one-mip textures) through
    /// the video processor into the BGRA output and presents it in window mode.
    /// </summary>
    public void RenderFrame(ID3D11Texture2D texture, int subresourceIndex, int sourceWidth, int sourceHeight)
    {
        if (texture is null)
            throw new ArgumentNullException(nameof(texture));

        lock (_gate)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(D3D11VideoRenderer));

            long startTicks = Stopwatch.GetTimestamp();
            Texture2DDescription textureDescription = texture.Description;
            int inputWidth = Math.Max(1, (int)textureDescription.Width);
            int inputHeight = Math.Max(1, (int)textureDescription.Height);
            int visibleWidth = sourceWidth > 0 ? sourceWidth : inputWidth;
            int visibleHeight = sourceHeight > 0 ? sourceHeight : inputHeight;

            EnsurePipeline(inputWidth, inputHeight);

            ContentRect contentRect = ContentRect.Calculate(visibleWidth, visibleHeight, _outputWidth, _outputHeight);
            if (!_destRectValid || contentRect != _contentRect)
            {
                _contentRect = contentRect;
                var destRect = new RawRect(contentRect.X, contentRect.Y, contentRect.Right, contentRect.Bottom);
                _videoContext.VideoProcessorSetStreamDestRect(_processor!, 0, true, destRect);
                _destRectValid = true;
            }

            int mipLevels = Math.Max(1, (int)textureDescription.MipLevels);
            int arraySlice = subresourceIndex / mipLevels;
            int mipSlice = subresourceIndex % mipLevels;
            ID3D11VideoProcessorInputView inputView = GetOrCreateInputViewLocked(texture, mipSlice, arraySlice);

            if (_windowMode && _frameLatencyWaitEnabled)
                WaitForFrameLatency();

            _streams[0] = new VideoProcessorStream
            {
                Enable = true,
                OutputIndex = 0,
                InputFrameOrField = 0,
                InputSurface = inputView,
            };
            _videoContext.VideoProcessorBlt(_processor!, _outputView!, 0, 1, _streams);

            if (_windowMode)
            {
                PresentFlags presentFlags = _tearingEnabled ? PresentFlags.AllowTearing : PresentFlags.None;
                Result presentResult = _swapChain!.Present(0, presentFlags);
                if (presentResult.Failure)
                    presentResult.CheckError();
            }

            _sourceWidth = visibleWidth;
            _sourceHeight = visibleHeight;
            Interlocked.Increment(ref _renderedFrames);
            Volatile.Write(ref _lastRenderLatencyMs, (Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency);
        }
    }

    /// <summary>
    /// Resizes the output (swap chain back buffers in window mode, BGRA texture offscreen) and
    /// rebuilds the output view / video processor on the next frame without pipeline stalls.
    /// </summary>
    public void Resize(int width, int height)
    {
        if (width < 1 || height < 1)
            return;

        lock (_gate)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(D3D11VideoRenderer));
            if (width == _outputWidth && height == _outputHeight && _outputTexture is not null)
                return;

            ReleasePipelineLocked();
            _outputTexture?.Dispose();
            _outputTexture = null;

            if (_windowMode)
            {
                _swapChain!.ResizeBuffers(2, width, height, Format.B8G8R8A8_UNorm).CheckError();
                _outputTexture = _swapChain.GetBuffer<ID3D11Texture2D>(0);
            }
            else
            {
                _outputTexture = CreateOffscreenTexture(width, height);
            }

            Volatile.Write(ref _outputWidth, width);
            Volatile.Write(ref _outputHeight, height);
            _destRectValid = false;
        }
    }

    /// <summary>
    /// Drops all cached input views. Call when the decoder / frame producer is replaced so stale
    /// texture pointers can never alias a recycled address.
    /// </summary>
    public void ClearInputViewCache()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            ClearInputViewsLocked();
        }
    }

    /// <summary>RGB (BGRA byte order) read-back of the offscreen output for tests and automation.</summary>
    public byte[] ReadBackPixels()
    {
        lock (_gate)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(D3D11VideoRenderer));
            if (_windowMode)
                throw new InvalidOperationException("ReadBackPixels is only available in offscreen mode.");
            if (_outputTexture is null)
                throw new InvalidOperationException("No offscreen output texture is allocated.");

            int width = _outputWidth;
            int height = _outputHeight;
            using ID3D11Texture2D staging = _device.CreateTexture2D(new Texture2DDescription(
                Format.B8G8R8A8_UNorm, width, height, 1, 1, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read, 1, 0, ResourceOptionFlags.None));
            _context.CopyResource(staging, _outputTexture);
            var pixels = new byte[width * height * 4];
            _context.Map(staging, 0, MapMode.Read, MapFlags.None, out MappedSubresource mapped).CheckError();
            try
            {
                unsafe
                {
                    byte* source = (byte*)mapped.DataPointer;
                    int rowBytes = width * 4;
                    fixed (byte* destination = pixels)
                    {
                        for (int y = 0; y < height; y++)
                            Buffer.MemoryCopy(source + (long)y * mapped.RowPitch, destination + (long)y * rowBytes, rowBytes, rowBytes);
                    }
                }
            }
            finally
            {
                _context.Unmap(staging, 0);
            }
            return pixels;
        }
    }

    private void EnsurePipeline(int inputWidth, int inputHeight)
    {
        if (_enumerator is not null &&
            _processor is not null &&
            _outputView is not null &&
            _enumInputWidth == inputWidth &&
            _enumInputHeight == inputHeight &&
            _enumOutputWidth == _outputWidth &&
            _enumOutputHeight == _outputHeight)
        {
            return;
        }

        ReleasePipelineLocked();
        if (_outputTexture is null)
            throw new InvalidOperationException("Renderer has no output texture.");

        var rate = new Rational(60, 1);
        var description = new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputFrameRate = rate,
            OutputFrameRate = rate,
            InputWidth = inputWidth,
            InputHeight = inputHeight,
            OutputWidth = _outputWidth,
            OutputHeight = _outputHeight,
            Usage = VideoUsage.PlaybackNormal,
        };

        _enumerator = _videoDevice.CreateVideoProcessorEnumerator(description);
        _processor = _videoDevice.CreateVideoProcessor(_enumerator, 0);
        _videoContext.VideoProcessorSetStreamFrameFormat(_processor, 0, VideoFrameFormat.Progressive);
        _videoContext.VideoProcessorSetStreamAutoProcessingMode(_processor, 0, false);
        _videoContext.VideoProcessorSetStreamSourceRect(_processor, 0, true, new RawRect(0, 0, inputWidth, inputHeight));
        _videoContext.VideoProcessorSetOutputTargetRect(_processor, true, new RawRect(0, 0, _outputWidth, _outputHeight));
        _videoContext.VideoProcessorSetOutputBackgroundColor(_processor, false,
            new VideoColor { Rgba = new VideoColorRgba { R = 0f, G = 0f, B = 0f, A = 1f } });

        _outputView = _videoDevice.CreateVideoProcessorOutputView(_outputTexture, _enumerator,
            new VideoProcessorOutputViewDescription { ViewDimension = VideoProcessorOutputViewDimension.Texture2D });
        _enumInputWidth = inputWidth;
        _enumInputHeight = inputHeight;
        _enumOutputWidth = _outputWidth;
        _enumOutputHeight = _outputHeight;
        _destRectValid = false;
    }

    private ID3D11VideoProcessorInputView GetOrCreateInputViewLocked(ID3D11Texture2D texture, int mipSlice, int arraySlice)
    {
        var key = new InputViewKey(texture.NativePointer, mipSlice, arraySlice);
        if (_inputViews.TryGetValue(key, out ID3D11VideoProcessorInputView? cached))
            return cached;

        if (_inputViews.Count >= 96)
            ClearInputViewsLocked();

        var description = new VideoProcessorInputViewDescription
        {
            FourCC = 0,
            ViewDimension = VideoProcessorInputViewDimension.Texture2D,
            Texture2D = new Texture2DVideoProcessorInputView
            {
                MipSlice = mipSlice,
                ArraySlice = arraySlice,
            },
        };
        ID3D11VideoProcessorInputView view = _videoDevice.CreateVideoProcessorInputView(texture, _enumerator!, description);
        _inputViews[key] = view;
        return view;
    }

    private void ClearInputViewsLocked()
    {
        foreach (KeyValuePair<InputViewKey, ID3D11VideoProcessorInputView> pair in _inputViews)
            pair.Value.Dispose();
        _inputViews.Clear();
    }

    private void ReleasePipelineLocked()
    {
        ClearInputViewsLocked();
        _outputView?.Dispose();
        _outputView = null;
        _processor?.Dispose();
        _processor = null;
        _enumerator?.Dispose();
        _enumerator = null;
        _enumInputWidth = 0;
        _enumInputHeight = 0;
        _enumOutputWidth = 0;
        _enumOutputHeight = 0;
        _destRectValid = false;
    }

    private void WaitForFrameLatency()
    {
        // Returns as soon as the swap chain can accept the next frame; the object is auto-reset.
        WaitForSingleObject(_frameLatencyWaitable, 100);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            ReleasePipelineLocked();
            _outputTexture?.Dispose();
            _outputTexture = null;
            _swapChain2?.Dispose();
            _swapChain2 = null;
            _swapChain?.Dispose();
            _swapChain = null;
            _factory?.Dispose();
            _factory = null;
            if (_frameLatencyWaitable != IntPtr.Zero)
            {
                CloseHandle(_frameLatencyWaitable);
                _frameLatencyWaitable = IntPtr.Zero;
            }
            _frameLatencyWaitEnabled = false;
            _tearingEnabled = false;
            _videoContext?.Dispose();
            _videoDevice?.Dispose();
            // _context is device.ImmediateContext (shared cached wrapper owned by the device);
            // disposing it here would break the decoder and any other consumer on the same device.
        }
    }

    private readonly struct InputViewKey : IEquatable<InputViewKey>
    {
        public InputViewKey(IntPtr texture, int mipSlice, int arraySlice)
        {
            Texture = texture;
            MipSlice = mipSlice;
            ArraySlice = arraySlice;
        }

        public IntPtr Texture { get; }
        public int MipSlice { get; }
        public int ArraySlice { get; }

        public bool Equals(InputViewKey other) =>
            Texture == other.Texture && MipSlice == other.MipSlice && ArraySlice == other.ArraySlice;

        public override bool Equals(object? obj) => obj is InputViewKey other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(Texture, MipSlice, ArraySlice);
    }
}
