using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using SharpGen.Runtime;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;
using static Vortice.MediaFoundation.MediaFactory;
using MapFlags = Vortice.Direct3D11.MapFlags;

namespace NexDesk.Stream.Viewer;

/// <summary>Tuning for <see cref="HardwareVideoDecoder"/>.</summary>
public sealed class HardwareDecoderOptions
{
    /// <summary>Try Media Foundation hardware decoder MFTs first (default true).</summary>
    public bool PreferHardware { get; init; } = true;

    /// <summary>Fall back to a system-memory software decoder MFT when no hardware decoder works.</summary>
    public bool AllowSoftwareFallback { get; init; } = true;

    /// <summary>Enable CODECAPI_AVLowLatencyMode / CODECAPI_AVCommonLowLatencyMode on the decoder MFT.</summary>
    public bool LowLatency { get; init; } = true;

    /// <summary>Upper bound for waiting on one decoded output before giving up on the input frame.</summary>
    public int MaxDecodeLatencyMs { get; init; } = 100;

    /// <summary>Expected stream width in pixels (0 = unknown). Required by some HEVC decoder MFTs
    /// (e.g. the Store HEVC Video Extension) on the input media type; H.264 decoders infer it.</summary>
    public int Width { get; init; }

    /// <summary>Expected stream height in pixels (0 = unknown).</summary>
    public int Height { get; init; }

    /// <summary>Nominal frame rate placed on the input media type.</summary>
    public int Fps { get; init; } = 60;
}

/// <summary>
/// Zero-copy Media Foundation D3D11VA hardware video decoder sharing the renderer's ID3D11Device
/// through IMFDXGIDeviceManager. Supports H.264 and HEVC:
/// <list type="bullet">
/// <item>Low latency: CODECAPI_AVLowLatencyMode = true, one-in-one-out decoding, no internal frame queue.</item>
/// <item>Extracts BOTH the ID3D11Texture2D and the IMFDXGIBuffer SubresourceIndex (array slice) so
/// decoder surface pools with many slices render correctly instead of always reading slice 0.</item>
/// <item>Handles MF_E_TRANSFORM_STREAM_CHANGE by renegotiating the NV12 output media type on first
/// frame / resolution changes.</item>
/// <item>Waits for an IDR/keyframe before decoding and after <see cref="RequireKeyframe"/>:
/// non-key frames are skipped instead of corrupting the reference chain.</item>
/// <item>Graceful software-decoder fallback (system memory NV12 uploaded to a small GPU texture ring).</item>
/// </list>
/// </summary>
public sealed class HardwareVideoDecoder : IDisposable
{
    private const int NoEvents = unchecked((int)0xC00D3E80);
    private const int NeedMoreInput = unchecked((int)0xC00D6D72);
    private const int StreamChange = unchecked((int)0xC00D6D61);
    private const int NotAccepting = unchecked((int)0xC00D36B4);
    private const int ProvidesOrCanProvideSamples = 0x100 | 0x200;
    private const long SampleDuration100Ns = 166_666; // 60 fps nominal sample duration.
    private const int SoftwareRingSize = 6;

    private static readonly Guid CodecApiId = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");
    private static readonly Guid LowLatencyKey = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    private static readonly Guid CommonLowLatencyKey = new("9d3ecd55-89e8-490a-970a-0c9548d5a56e");

    private const ushort VariantBool = 11;
    private const ushort VariantUi4 = 19;

    private static readonly object MediaFoundationGate = new();
    private static bool s_mediaFoundationStarted;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetCodecValue(IntPtr self, ref Guid property, ref VariantValue value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int IsCodecValueSupported(IntPtr self, ref Guid property);

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct VariantValue
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public uint Value;
    }

    private sealed class SoftwareSurfaces
    {
        public int Width;
        public int Height;
        public ID3D11Texture2D Staging = null!;
        public ID3D11Texture2D[] Targets = Array.Empty<ID3D11Texture2D>();
        public int NextSlot;
    }

    private readonly object _gate = new();
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly VideoCodecKind _requestedCodec;
    private readonly HardwareDecoderOptions _options;

    private IMFTransform _transform = null!;
    private IMFDXGIDeviceManager? _deviceManager;
    private IMFMediaEventGenerator? _events;
    private int _suppliedOutputBufferSize;
    private bool _suppliesOutputBuffers;
    private IntPtr _codecApi;
    private SetCodecValue? _setCodec;
    private IsCodecValueSupported? _isCodecSupported;
    private string _decoderName = string.Empty;
    private VideoCodecKind _codec;
    private bool _isHardware;
    private bool _usesGpuSurface;
    private bool _isAsync;
    private bool _streaming;
    private bool _disposed;
    private bool _waitingForKeyframe = true;
    private int _width;
    private int _height;
    private int _credits;
    private long _nextSampleTime;
    private uint _lastSubmittedTimestampUs;
    private readonly Queue<(long SampleTime, uint TimestampUs)> _submitted = new();
    private readonly Queue<DecodedVideoFrame> _ready = new();
    private SoftwareSurfaces? _software;

    private long _decodedFrames;
    private long _skippedNonKeyFrames;
    private long _decodeErrors;
    private long _maxSubresourceIndexSeen;
    private double _lastDecodeLatencyMs;

    public HardwareVideoDecoder(ID3D11Device device, VideoCodecKind codec, HardwareDecoderOptions? options = null)
    {
        _device = device ?? throw new ArgumentNullException(nameof(device));
        _options = options ?? new HardwareDecoderOptions();
        if (!Enum.IsDefined(typeof(VideoCodecKind), codec))
            throw new ArgumentOutOfRangeException(nameof(codec));
        if (_options.MaxDecodeLatencyMs < 1 || _options.MaxDecodeLatencyMs > 5000)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxDecodeLatencyMs must be in [1, 5000].");
        _requestedCodec = codec;
        _codec = codec;

        EnsureMediaFoundationStarted();
        _context = device.ImmediateContext;
        try
        {
            using (ID3D11Multithread multithread = _context.QueryInterface<ID3D11Multithread>())
                multithread.SetMultithreadProtected(true);

            bool hardwareInitialized = false;
            Exception? lastError = null;
            string lastDescription = string.Empty;

            if (_options.PreferHardware)
            {
                hardwareInitialized = TryCreateDecoder(hardware: true, ref lastError, ref lastDescription);
            }
            if (!hardwareInitialized && _options.AllowSoftwareFallback)
            {
                hardwareInitialized = TryCreateDecoder(hardware: false, ref lastError, ref lastDescription);
            }
            if (!hardwareInitialized)
            {
                throw new InvalidOperationException(
                    $"No Media Foundation {codec} decoder could be initialized (last attempt: {lastDescription}).", lastError);
            }
        }
        catch
        {
            CleanupTransform(sendEndOfStream: false);
            // device.ImmediateContext is a shared, lazily cached wrapper owned by the device.
            // Never dispose it here: other consumers on the same device still use it.
            throw;
        }
    }

    public VideoCodecKind RequestedCodec => _requestedCodec;
    public VideoCodecKind Codec => _codec;
    public string DecoderName => _decoderName;
    public bool IsHardware => _isHardware;
    public bool UsesGpuSurface => _usesGpuSurface;
    public bool IsAsync => _isAsync;
    public bool LowLatencyModeApplied { get; private set; }
    /// <summary>True only when the decoder MFT's ICodecAPI reports CODECAPI_AVLowLatencyMode as supported.</summary>
    public bool LowLatencyCodecApiSupported { get; private set; }
    /// <summary>Best-effort note that MF_LOW_LATENCY was written to the transform attribute store
    /// (writing any attribute succeeds; this alone does not prove the MFT honours it).</summary>
    public bool LowLatencyAttributeWritten { get; private set; }
    public int Width => VisibleDimension(Volatile.Read(ref _width), _options.Width);
    public int Height => VisibleDimension(Volatile.Read(ref _height), _options.Height);

    // The MFT output media type reports the coded/alignment-padded size (for example 1920x1088 for
    // a 1080p stream). When the caller negotiated the visible size, report that instead so HUD and
    // stats show 1920x1080 rather than the macroblock padding.
    private static int VisibleDimension(int coded, int requested)
        => requested > 0 && (coded <= 0 || requested <= coded) ? requested : coded;
    public bool WaitingForKeyframe { get { lock (_gate) return _waitingForKeyframe; } }
    public long DecodedFrames => Interlocked.Read(ref _decodedFrames);
    public long SkippedNonKeyFrames => Interlocked.Read(ref _skippedNonKeyFrames);
    public long DecodeErrors => Interlocked.Read(ref _decodeErrors);
    public long MaxSubresourceIndexSeen => Interlocked.Read(ref _maxSubresourceIndexSeen);
    public double LastDecodeLatencyMs => Volatile.Read(ref _lastDecodeLatencyMs);
    public string? LastError { get; private set; }

    private static void EnsureMediaFoundationStarted()
    {
        lock (MediaFoundationGate)
        {
            if (s_mediaFoundationStarted)
                return;
            Result result = MFStartup(false);
            if (result.Failure)
                result.CheckError();
            s_mediaFoundationStarted = true;
        }
    }

    // ---------------------------------------------------------------------
    // Decoder MFT discovery and initialization
    // ---------------------------------------------------------------------

    private bool TryCreateDecoder(bool hardware, ref Exception? lastError, ref string lastDescription)
    {
        var candidates = new List<Guid>();
        if (_requestedCodec == VideoCodecKind.Hevc)
        {
            candidates.Add(VideoFormatGuids.Hevc);
            candidates.Add(VideoFormatGuids.HevcEs);
        }
        else
        {
            candidates.Add(VideoFormatGuids.H264);
        }

        if (hardware)
        {
            // 1) GPU-vendor hardware decoder MFTs ("AMD D3D11 Hardware MFT Playback Decoder", etc.).
            //    These are generic playback transforms returned by MFTEnumEx only when the codec
            //    input type is NOT supplied as an enumeration filter; the codec is negotiated later
            //    through SetInputType. On drivers where the vendor MFT activation is missing, fall
            //    through to the D3D11-aware system decoder below.
            const uint hardwareFlags = (uint)(EnumFlag.EnumFlagHardware | EnumFlag.EnumFlagSortandfilter);
            if (TryEnumerateAndActivate(hardwareFlags, null, null, hardware: true, candidates, ref lastError, ref lastDescription))
                return true;

            // 2) D3D11-aware system decoders (e.g. "Microsoft H264 Video Decoder MFT" exposes
            //    MF_SA_D3D11_AWARE on the transform and decodes into DXGI surfaces when a D3D
            //    manager is attached, even though vendor-flagged enumeration does not list it).
            foreach (Guid subtype in candidates)
            {
                var inputType = new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = subtype };
                RegisterTypeInfo? outputType = new RegisterTypeInfo
                {
                    GuidMajorType = MediaTypeGuids.Video,
                    GuidSubtype = VideoFormatGuids.NV12,
                };
                const uint filterFlags = (uint)EnumFlag.EnumFlagSortandfilter;
                bool ok;
                try
                {
                    ok = TryEnumerateAndActivate(filterFlags, inputType, outputType, hardware: true, candidates, ref lastError, ref lastDescription);
                }
                catch (SharpGenException)
                {
                    ok = false;
                }
                if (!ok)
                    ok = TryEnumerateAndActivate(filterFlags, inputType, null, hardware: true, candidates, ref lastError, ref lastDescription);
                if (ok)
                    return true;
            }
            return false;
        }

        // Software fallback pass: no D3D manager is attached and the MFT outputs system memory.
        foreach (Guid subtype in candidates)
        {
            var inputType = new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = subtype };
            RegisterTypeInfo? outputType = new RegisterTypeInfo
            {
                GuidMajorType = MediaTypeGuids.Video,
                GuidSubtype = VideoFormatGuids.NV12,
            };
            const uint softwareFlags = (uint)EnumFlag.EnumFlagSortandfilter;
            bool ok;
            try
            {
                ok = TryEnumerateAndActivate(softwareFlags, inputType, outputType, hardware: false, candidates, ref lastError, ref lastDescription);
            }
            catch (SharpGenException)
            {
                ok = false;
            }
            if (!ok)
                ok = TryEnumerateAndActivate(softwareFlags, inputType, null, hardware: false, candidates, ref lastError, ref lastDescription);
            if (ok)
                return true;
        }
        return false;
    }

    private bool TryEnumerateAndActivate(
        uint flags,
        RegisterTypeInfo? inputType,
        RegisterTypeInfo? outputType,
        bool hardware,
        List<Guid> subtypes,
        ref Exception? lastError,
        ref string lastDescription)
    {
        IntPtr list = IntPtr.Zero;
        uint count = 0;
        try
        {
            try
            {
                MFTEnumEx(TransformCategoryGuids.VideoDecoder, flags, inputType, outputType, out list, out count);
            }
            catch (Exception error)
            {
                lastError = error;
                lastDescription = $"{_requestedCodec} MFTEnumEx: {error.Message}";
                return false;
            }
            if (list == IntPtr.Zero || count == 0)
                return false;

            for (int i = 0; i < count; i++)
            {
                IntPtr activationPointer = Marshal.ReadIntPtr(list, i * IntPtr.Size);
                Marshal.WriteIntPtr(list, i * IntPtr.Size, IntPtr.Zero);
                if (activationPointer == IntPtr.Zero)
                    continue;

                using var activate = new IMFActivate(activationPointer);
                string fallbackName = hardware ? "Hardware decoder MFT" : "Software decoder MFT";
                string name = fallbackName;
                IMFTransform? transform = null;
                try
                {
                    name = activate.GetString(TransformAttributeKeys.MftFriendlyNameAttribute) ?? fallbackName;

                    // Probe the first activation for MF_SA_D3D11_AWARE. When several input subtypes
                    // are tried, every retry activates a fresh transform: a failed InitializeDecoder
                    // calls CleanupTransform which disposes the COM wrapper it was given.
                    transform = activate.ActivateObject<IMFTransform>();
                    bool d3d11Aware = false;
                    using (IMFAttributes? attributes = TryGetAttributes(transform))
                    {
                        if (attributes is not null &&
                            attributes.GetUInt32(TransformAttributeKeys.D3D11Aware, out uint aware).Success && aware != 0)
                        {
                            d3d11Aware = true;
                        }
                    }
                    if (hardware && !d3d11Aware)
                    {
                        transform.Dispose();
                        transform = null;
                        continue;
                    }

                    foreach (Guid subtype in subtypes)
                    {
                        if (transform is null)
                            transform = activate.ActivateObject<IMFTransform>();
                        _transform = transform;
                        _decoderName = string.IsNullOrWhiteSpace(name) ? fallbackName : name;
                        try
                        {
                            InitializeDecoder(hardware, subtype);
                            transform = null; // ownership transferred to this decoder (_transform)
                            return true;
                        }
                        catch (Exception error)
                        {
                            lastError = error;
                            lastDescription = $"{_requestedCodec} '{_decoderName}' ({subtype}): {error.Message}";
                            CleanupTransform(sendEndOfStream: false);
                            transform = null;
                        }
                    }
                }
                catch (Exception error)
                {
                    lastError = error;
                    lastDescription = $"{_requestedCodec} '{name}': {error.Message}";
                    transform?.Dispose();
                }
            }
            return false;
        }
        finally
        {
            if (list != IntPtr.Zero)
            {
                for (int i = 0; i < count; i++)
                {
                    IntPtr activationPointer = Marshal.ReadIntPtr(list, i * IntPtr.Size);
                    if (activationPointer != IntPtr.Zero)
                        Marshal.Release(activationPointer);
                }
                Marshal.FreeCoTaskMem(list);
            }
        }
    }
    private static IMFAttributes? TryGetAttributes(IMFTransform transform)
    {
        try
        {
            return transform.Attributes;
        }
        catch (SharpGenException)
        {
            return null;
        }
        catch (NullReferenceException)
        {
            // Vortice's IMFTransform.Attributes getter can throw NullReferenceException when an MFT
            // (for example the Store HEVC decoder extension) fails the GetAttributes call.
            return null;
        }
    }

    private static T Method<T>(IntPtr instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));

    private void InitializeDecoder(bool hardware, Guid inputSubtype)
    {
        using (IMFAttributes? attributes = TryGetAttributes(_transform))
        {
            if (attributes is not null &&
                attributes.GetUInt32(TransformAttributeKeys.TransformAsync, out uint isAsync).Success && isAsync != 0)
            {
                attributes.SetUInt32(TransformAttributeKeys.TransformAsyncUnlock, 1).CheckError();
                _events = _transform.QueryInterface<IMFMediaEventGenerator>();
                _isAsync = true;
            }
        }

        if (hardware)
        {
            _deviceManager = MFCreateDXGIDeviceManager();
            _deviceManager.ResetDevice(_device).CheckError();
            _transform.ProcessMessage(TMessageType.MessageSetD3DManager, (UIntPtr)(ulong)_deviceManager.NativePointer.ToInt64());
        }

        Guid codecApiId = CodecApiId;
        if (Marshal.QueryInterface(_transform.NativePointer, ref codecApiId, out _codecApi) >= 0)
        {
            _setCodec = Method<SetCodecValue>(_codecApi, 9); // ICodecAPI::SetValue (after GetValue at slot 8)
            _isCodecSupported = Method<IsCodecValueSupported>(_codecApi, 3); // ICodecAPI::IsSupported
        }

        if (_options.LowLatency)
        {
            bool codecApiSupported = false;
            bool codecApiApplied = false;
            if (CodecValueIsSupported(LowLatencyKey))
            {
                codecApiSupported = true;
                // Most MFTs take VT_BOOL for CODECAPI_AVLowLatencyMode. The inbox Microsoft H.264
                // decoder is documented as using VT_UI4 instead; try VT_BOOL first, then VT_UI4.
                codecApiApplied =
                    SetCodecValueInternal(LowLatencyKey, 0xFFFF, VariantBool)
                    || SetCodecValueInternal(LowLatencyKey, 1, VariantUi4);
            }
            if (CodecValueIsSupported(CommonLowLatencyKey))
            {
                _ = SetCodecValueInternal(CommonLowLatencyKey, 0xFFFF, VariantBool)
                    || SetCodecValueInternal(CommonLowLatencyKey, 1, VariantUi4);
            }

            // MF_LOW_LATENCY shares the CODECAPI_AVLowLatencyMode GUID. Writing it into the generic
            // IMFAttributes store always succeeds even when the MFT ignores the key, so that write
            // is tracked separately and never flips LowLatencyModeApplied on its own.
            bool attributeWritten = false;
            using (IMFAttributes? transformAttributes = TryGetAttributes(_transform))
            {
                if (transformAttributes is not null && transformAttributes.SetUInt32(LowLatencyKey, 1).Success)
                    attributeWritten = true;
            }
            LowLatencyCodecApiSupported = codecApiSupported;
            LowLatencyAttributeWritten = attributeWritten;
            LowLatencyModeApplied = codecApiApplied;
        }

        using (IMFMediaType input = MFCreateMediaType())
        {
            input.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video).CheckError();
            input.Set(MediaTypeAttributeKeys.Subtype, inputSubtype).CheckError();
            int fps = Math.Clamp(_options.Fps, 1, 240);
            input.SetUInt64(MediaTypeAttributeKeys.FrameRate, ((ulong)fps << 32) | 1).CheckError();
            input.SetUInt64(MediaTypeAttributeKeys.PixelAspectRatio, (1UL << 32) | 1).CheckError();
            input.SetUInt32(MediaTypeAttributeKeys.InterlaceMode, 2).CheckError(); // progressive
            // Some decoder MFTs (e.g. the Store HEVC Video Extension) reject SetOutputType with
            // MF_E_ATTRIBUTENOTFOUND unless the compressed input type carries an explicit frame size.
            if (_options.Width > 0 && _options.Height > 0)
                input.SetUInt64(MediaTypeAttributeKeys.FrameSize, ((ulong)_options.Width << 32) | (uint)_options.Height).CheckError();
            _transform.SetInputType(0, input, 0);
        }

        if (!TrySelectOutputType(allowPartial: true))
            throw new InvalidOperationException("Decoder rejected every available NV12 output media type.");

        OutputStreamInfo streamInfo = _transform.GetOutputStreamInfo(0);
        _suppliesOutputBuffers = (streamInfo.Flags & ProvidesOrCanProvideSamples) == 0;
        RefreshSuppliedOutputBufferSize(streamInfo);

        _transform.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
        _transform.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
        _streaming = true;

        _isHardware = hardware;
        _usesGpuSurface = hardware;
        _nextSampleTime = 0;
        _credits = 0;
        _waitingForKeyframe = true;

        // Prime the async event queue (hardware decoders post METransformNeedInput after start).
        if (_events is not null)
        {
            try
            {
                DrainEvents();
                if (_credits == 0)
                {
                    // Some MFTs only post the first NeedInput once streaming starts pumping; wait briefly.
                    long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 50 / 1000;
                    while (_credits == 0 && Stopwatch.GetTimestamp() < deadline)
                    {
                        Thread.SpinWait(32);
                        DrainEvents();
                    }
                }
            }
            catch (SharpGenException)
            {
                // Non-fatal: Decode retries event pumping before each submission.
            }
        }
    }

    private static int ComputeNv12Size(int width, int height) => width * height + width * ((height + 1) / 2);

    /// <summary>
    /// Recomputes the system-memory sample size for MFTs that do not allocate their own output
    /// samples. Must be called again after MF_E_TRANSFORM_STREAM_CHANGE renegotiation so a
    /// resolution change is not forced into the old handshake buffer size.
    /// </summary>
    private void RefreshSuppliedOutputBufferSize(OutputStreamInfo? streamInfo = null)
    {
        if (!_suppliesOutputBuffers)
        {
            _suppliedOutputBufferSize = 0;
            return;
        }
        OutputStreamInfo info = streamInfo ?? _transform.GetOutputStreamInfo(0);
        int width = Volatile.Read(ref _width);
        int height = Volatile.Read(ref _height);
        int nv12Size = ComputeNv12Size(width > 0 ? width : 1920, height > 0 ? height : 1088);
        _suppliedOutputBufferSize = info.Size > 0 ? Math.Max(info.Size, nv12Size) : nv12Size;
    }

    private bool CodecValueIsSupported(Guid property)
    {
        if (_isCodecSupported is null || _codecApi == IntPtr.Zero)
            return false;
        Guid key = property;
        try
        {
            return _isCodecSupported(_codecApi, ref key) == 0;
        }
        catch
        {
            return false;
        }
    }

    private bool SetCodecValueInternal(Guid property, uint value, ushort variantType)
    {
        if (_setCodec is null || _codecApi == IntPtr.Zero)
            return false;
        var variant = new VariantValue { Type = variantType, Value = value };
        try
        {
            return _setCodec(_codecApi, ref property, ref variant) >= 0;
        }
        catch
        {
            return false;
        }
    }

    private static Guid GetSubtype(IMFMediaType type)
    {
        object? value = type.Get(MediaTypeAttributeKeys.Subtype);
        return value is Guid guid ? guid : Guid.Empty;
    }

    private bool TrySelectOutputType(bool allowPartial)
    {
        for (int i = 0; i < 128; i++)
        {
            IMFMediaType? candidate;
            try
            {
                candidate = _transform.GetOutputAvailableType(0, i);
            }
            catch (SharpGenException)
            {
                break;
            }
            if (candidate is null)
                break;

            using (candidate)
            {
                Guid subtype;
                try
                {
                    subtype = GetSubtype(candidate);
                }
                catch (SharpGenException)
                {
                    continue;
                }
                if (subtype != VideoFormatGuids.NV12)
                    continue;

                try
                {
                    _transform.SetOutputType(0, candidate, 0);
                    ReadOutputSize(candidate);
                    return true;
                }
                catch (SharpGenException)
                {
                    // Try the next NV12 candidate.
                }
            }
        }

        if (!allowPartial)
            return false;

        try
        {
            using IMFMediaType partial = MFCreateMediaType();
            partial.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video).CheckError();
            partial.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.NV12).CheckError();
            _transform.SetOutputType(0, partial, 0);
            ReadOutputSize(partial);
            return true;
        }
        catch (SharpGenException)
        {
            return false;
        }
    }

    private void ReadOutputSize(IMFMediaType type)
    {
        if (type.GetUInt64(MediaTypeAttributeKeys.FrameSize, out ulong packed).Success)
        {
            int width = (int)(packed >> 32);
            int height = (int)(packed & 0xFFFFFFFF);
            if (width > 0 && height > 0)
            {
                Volatile.Write(ref _width, width);
                Volatile.Write(ref _height, height);
            }
        }
    }

    private void ReadCurrentOutputSize()
    {
        try
        {
            using IMFMediaType? current = _transform.GetOutputCurrentType(0);
            if (current is not null)
                ReadOutputSize(current);
        }
        catch (SharpGenException)
        {
            // Output type not negotiated yet; dimensions will be taken from the decoded texture.
        }
    }

    // ---------------------------------------------------------------------
    // Decoding
    // ---------------------------------------------------------------------

    /// <summary>
    /// Forces the decoder to skip non-key frames until the next IDR / IRAP keyframe arrives.
    /// Call after a network drop (reference chain broken) or a decoder error.
    /// </summary>
    public void RequireKeyframe()
    {
        lock (_gate)
        {
            _waitingForKeyframe = true;
        }
    }

    /// <summary>
    /// Feeds one complete Annex-B access unit and returns at most one decoded frame. Any extra
    /// output can be pulled with <see cref="TryDequeueFrame"/>. Returns null when the input was
    /// skipped (waiting for a keyframe) or the decoder produced no picture. The caller owns the
    /// returned frame and must dispose it as soon as it has been rendered.
    /// </summary>
    public DecodedVideoFrame? Decode(ReadOnlySpan<byte> annexB, uint timestampUs, bool isKeyFrame)
    {
        lock (_gate)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(HardwareVideoDecoder));

            if (annexB.IsEmpty)
                return DequeueReadyLocked();

            try
            {
                if (_events is not null)
                    DrainEvents();
            }
            catch (SharpGenException error)
            {
                RecoverFromDecodeError(error);
                return DequeueReadyLocked();
            }

            bool key = isKeyFrame || AnnexBContainsKeyFrame(annexB, _codec);
            if (_waitingForKeyframe)
            {
                if (!key)
                {
                    Interlocked.Increment(ref _skippedNonKeyFrames);
                    return DequeueReadyLocked();
                }
                _waitingForKeyframe = false;
            }

            int readyBefore = _ready.Count;
            long startTicks = Stopwatch.GetTimestamp();
            try
            {
                if (!SubmitInputLocked(annexB, timestampUs))
                {
                    // Dropping an input breaks the reference chain: wait for the next IDR.
                    _waitingForKeyframe = true;
                    Interlocked.Increment(ref _skippedNonKeyFrames);
                    return DequeueReadyLocked();
                }
                PumpForOutputLocked(startTicks, readyBefore);
            }
            catch (SharpGenException error)
            {
                RecoverFromDecodeError(error);
                return DequeueReadyLocked();
            }

            DecodedVideoFrame? frame = DequeueReadyLocked();
            if (frame is not null)
                Volatile.Write(ref _lastDecodeLatencyMs, ElapsedMs(startTicks));
            return frame;
        }
    }

    /// <summary>Pulls a decoded frame produced earlier but not yet returned (never blocks).</summary>
    public bool TryDequeueFrame(out DecodedVideoFrame? frame)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                frame = null;
                return false;
            }
            if (_ready.Count > 0)
            {
                frame = _ready.Dequeue();
                return true;
            }
            frame = null;
            return false;
        }
    }

    private DecodedVideoFrame? DequeueReadyLocked()
    {
        if (_ready.Count == 0)
            return null;
        DecodedVideoFrame frame = _ready.Dequeue();
        // Cover any frames decoded extra in this call with a representative latency sample.
        return frame;
    }

    private bool SubmitInputLocked(ReadOnlySpan<byte> annexB, uint timestampUs)
    {
        if (_events is not null)
        {
            if (_credits <= 0)
                DrainEvents();
            if (_credits <= 0)
            {
                long waitDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 20 / 1000;
                while (_credits <= 0 && Stopwatch.GetTimestamp() < waitDeadline)
                {
                    Thread.SpinWait(48);
                    DrainEvents();
                }
            }
            if (_credits <= 0)
                return false;
        }

        long sampleTime = _nextSampleTime;
        _nextSampleTime = unchecked(_nextSampleTime + SampleDuration100Ns);

        using IMFSample sample = MFCreateSample();
        using (IMFMediaBuffer buffer = MFCreateMemoryBuffer(Math.Max(1, annexB.Length)))
        {
            buffer.Lock(out IntPtr destination, out _, out _);
            try
            {
                unsafe
                {
                    annexB.CopyTo(new Span<byte>((void*)destination, annexB.Length));
                }
            }
            finally
            {
                buffer.Unlock();
            }
            buffer.CurrentLength = annexB.Length;
            sample.AddBuffer(buffer);
        }
        sample.SampleTime = sampleTime;
        sample.SampleDuration = SampleDuration100Ns;

        try
        {
            _transform.ProcessInput(0, sample, 0);
        }
        catch (SharpGenException error) when (error.ResultCode.Code == NotAccepting)
        {
            DrainEvents();
            if (_credits <= 0)
                return false;
            _transform.ProcessInput(0, sample, 0);
        }

        _submitted.Enqueue((sampleTime, timestampUs));
        _lastSubmittedTimestampUs = timestampUs;
        if (_events is not null)
            _credits--;
        // Bound the sample-time map if a decoder stops echoing sample times.
        while (_submitted.Count > 64)
            _submitted.Dequeue();
        return true;
    }

    private void PumpForOutputLocked(long startTicks, int readyBefore)
    {
        if (_events is null)
        {
            ReadOutputs();
            return;
        }

        long deadline = startTicks + _options.MaxDecodeLatencyMs * Stopwatch.Frequency / 1000;
        bool sawNeedInput = false;
        while (true)
        {
            IMFMediaEvent? mediaEvent = TryGetEventNoWait();
            if (mediaEvent is not null)
            {
                using (mediaEvent)
                {
                    if (HandleEvent(mediaEvent))
                        sawNeedInput = true;
                }
                if (_ready.Count > readyBefore)
                    return;
                // Keep draining every already-queued event before deciding to stop.
                continue;
            }

            if (_ready.Count > readyBefore)
                return;
            if (sawNeedInput)
                return;
            if (Stopwatch.GetTimestamp() >= deadline)
                return;
            Thread.SpinWait(64);
        }
    }

    private IMFMediaEvent? TryGetEventNoWait()
    {
        if (_events is null)
            return null;
        try
        {
            return _events.GetEvent(1); // MF_EVENT_FLAG_NO_WAIT
        }
        catch (SharpGenException error) when (error.ResultCode.Code == NoEvents)
        {
            return null;
        }
    }

    /// <summary>Consumes every currently queued MFT event. Returns true when a NeedInput event was seen.</summary>
    private bool DrainEvents()
    {
        bool any = false;
        if (_events is null)
        {
            ReadOutputs();
            return false;
        }
        while (true)
        {
            IMFMediaEvent? mediaEvent = TryGetEventNoWait();
            if (mediaEvent is null)
                return any;
            using (mediaEvent)
            {
                if (HandleEvent(mediaEvent))
                    any = true;
            }
        }
    }

    private bool HandleEvent(IMFMediaEvent mediaEvent)
    {
        mediaEvent.Status.CheckError();
        if (mediaEvent.Type == MediaEventTypes.TransformNeedInput)
        {
            _credits++;
            return true;
        }
        if (mediaEvent.Type == MediaEventTypes.TransformHaveOutput)
        {
            ReadOutputs();
            return false;
        }
        if (mediaEvent.Type == MediaEventTypes.Error)
            throw new SharpGenException(mediaEvent.Status, "The video decoder reported an error event.");
        return false;
    }

    private void ReadOutputs()
    {
        for (int guard = 0; guard < 64; guard++)
        {
            IMFSample? supplied = null;
            if (_suppliedOutputBufferSize > 0)
            {
                supplied = MFCreateSample();
                using IMFMediaBuffer suppliedMemory = MFCreateMemoryBuffer(_suppliedOutputBufferSize);
                supplied.AddBuffer(suppliedMemory);
            }
            var output = new OutputDataBuffer { StreamID = 0, Sample = supplied };
            Result status;
            try
            {
                status = _transform.ProcessOutput(ProcessOutputFlags.None, 1, ref output, out _);
            }
            catch
            {
                supplied?.Dispose();
                throw;
            }
            IMFSample? resultSample = output.Sample;
            bool transferred = false;
            try
            {
                if (status.Code == NeedMoreInput)
                    return;
                if (status.Code == StreamChange)
                {
                    if (!TrySelectOutputType(allowPartial: true))
                        throw new SharpGenException(status, "Decoder failed to renegotiate an NV12 output type after MF_E_TRANSFORM_STREAM_CHANGE.");
                    ReadCurrentOutputSize();
                    RefreshSuppliedOutputBufferSize();
                    continue;
                }
                if (status.Failure)
                    status.CheckError();
                if (resultSample is not null)
                    transferred = ProcessOutputSample(resultSample, supplied);
            }
            finally
            {
                output.Events?.Dispose();
                if (resultSample is not null && !transferred && !ReferenceEquals(resultSample, supplied))
                {
                    if (supplied is not null && resultSample.NativePointer == supplied.NativePointer)
                        resultSample.NativePointer = IntPtr.Zero;
                    resultSample.Dispose();
                }
                supplied?.Dispose();
            }
        }
    }

    /// <summary>Returns true when the sample wrapper ownership was transferred to a DecodedVideoFrame.</summary>
    private bool ProcessOutputSample(IMFSample sample, IMFSample? supplied)
    {
        bool mftProvided = supplied is null;
        uint timestampUs = ResolveOutputTimestamp(sample.SampleTime);

        using IMFMediaBuffer buffer = sample.GetBufferByIndex(0);

        if (_usesGpuSurface)
        {
            using IMFDXGIBuffer? dxgiBuffer = buffer.QueryInterfaceOrNull<IMFDXGIBuffer>();
            if (dxgiBuffer is not null)
            {
                IntPtr resourcePointer = dxgiBuffer.GetResource(typeof(ID3D11Texture2D).GUID);
                if (resourcePointer != IntPtr.Zero)
                {
                    var texture = new ID3D11Texture2D(resourcePointer);
                    try
                    {
                        int subresourceIndex = dxgiBuffer.SubresourceIndex;
                        Texture2DDescription description = texture.Description;
                        // The decoder texture is padded to macroblock/alignment height (for example
                        // 1920x1088 for a 1080p stream); the visible picture size comes from the output
                        // media type negotiated above. Fall back to the texture size only if unknown.
                        int visibleWidth = Volatile.Read(ref _width);
                        int visibleHeight = Volatile.Read(ref _height);
                        if (_options.Width > 0 && _options.Width <= (int)description.Width)
                            visibleWidth = _options.Width;
                        if (_options.Height > 0 && _options.Height <= (int)description.Height)
                            visibleHeight = _options.Height;
                        if (visibleWidth <= 0 || visibleWidth > (int)description.Width)
                            visibleWidth = (int)description.Width;
                        if (visibleHeight <= 0 || visibleHeight > (int)description.Height)
                            visibleHeight = (int)description.Height;
                        RecordSubresourceIndex(subresourceIndex);

                        IMFSample? keepSample = mftProvided ? sample : null;
                        var frame = new DecodedVideoFrame(
                            texture,
                            ownsTexture: true,
                            keepSample,
                            subresourceIndex,
                            visibleWidth,
                            visibleHeight,
                            timestampUs,
                            usesGpuSurface: true,
                            isHardware: _isHardware);
                        _ready.Enqueue(frame);
                        Interlocked.Increment(ref _decodedFrames);
                        return mftProvided;
                    }
                    catch
                    {
                        texture.Dispose();
                        throw;
                    }
                }
            }
        }

        // System-memory NV12 (software decoder or a hardware MFT that returned a CPU buffer).
        ExtractSystemMemoryFrame(buffer, timestampUs);
        return false;
    }

    private void RecordSubresourceIndex(int subresourceIndex)
    {
        long current = Interlocked.Read(ref _maxSubresourceIndexSeen);
        while (subresourceIndex > current)
        {
            long previous = Interlocked.CompareExchange(ref _maxSubresourceIndexSeen, subresourceIndex, current);
            if (previous == current)
                break;
            current = previous;
        }
    }

    private uint ResolveOutputTimestamp(long sampleTime)
    {
        if (_submitted.Count == 0)
            return unchecked((uint)(sampleTime / 10));
        int index = 0;
        uint resolved = 0;
        bool found = false;
        foreach ((long queuedTime, uint timestampUs) in _submitted)
        {
            resolved = timestampUs;
            if (queuedTime == sampleTime)
            {
                found = true;
                break;
            }
            index++;
            if (index >= 8)
                break;
        }
        if (found)
        {
            for (int i = 0; i <= index && _submitted.Count > 0; i++)
                resolved = _submitted.Dequeue().TimestampUs;
            return resolved;
        }
        // Decoder did not echo our sample time: fall back to FIFO order, then to the last submitted time.
        if (_submitted.Count > 0)
            return _submitted.Dequeue().TimestampUs;
        return _lastSubmittedTimestampUs;
    }

    // ---------------------------------------------------------------------
    // Software fallback upload path
    // ---------------------------------------------------------------------

    private unsafe void ExtractSystemMemoryFrame(IMFMediaBuffer buffer, uint timestampUs)
    {
        int width = Volatile.Read(ref _width);
        int height = Volatile.Read(ref _height);
        if (width <= 0 || height <= 0)
        {
            ReadCurrentOutputSize();
            width = Volatile.Read(ref _width);
            height = Volatile.Read(ref _height);
        }
        if (width <= 0 || height <= 0)
            throw new InvalidOperationException("Decoder did not report output dimensions for the software decode path.");

        SoftwareSurfaces surfaces = EnsureSoftwareSurfaces(width, height);

        using IMF2DBuffer? twoD = buffer.QueryInterfaceOrNull<IMF2DBuffer>();
        if (twoD is not null)
        {
            twoD.Lock2D(out IntPtr scanline0, out int pitch);
            try
            {
                UploadNv12ToStaging(surfaces, scanline0, pitch, width, height);
            }
            finally
            {
                twoD.Unlock2D();
            }
        }
        else
        {
            buffer.Lock(out IntPtr source, out _, out _);
            try
            {
                UploadNv12ToStaging(surfaces, source, width, width, height);
            }
            finally
            {
                buffer.Unlock();
            }
        }

        int slot = surfaces.NextSlot;
        surfaces.NextSlot = (slot + 1) % surfaces.Targets.Length;
        ID3D11Texture2D target = surfaces.Targets[slot];
        _context.CopyResource(target, surfaces.Staging);
        var frame = new DecodedVideoFrame(
            target,
            ownsTexture: false,
            sample: null,
            subresourceIndex: 0,
            VisibleDimension(width, _options.Width),
            VisibleDimension(height, _options.Height),
            timestampUs,
            usesGpuSurface: false,
            isHardware: _isHardware);
        _ready.Enqueue(frame);
        Interlocked.Increment(ref _decodedFrames);
    }

    private unsafe void UploadNv12ToStaging(SoftwareSurfaces surfaces, IntPtr source, int sourcePitch, int width, int height)
    {
        _context.Map(surfaces.Staging, 0, MapMode.Write, MapFlags.None, out MappedSubresource mapped).CheckError();
        try
        {
            byte* destinationY = (byte*)mapped.DataPointer;
            byte* destinationUv = destinationY + (mapped.DepthPitch > 0 ? mapped.DepthPitch : (long)mapped.RowPitch * height);
            byte* sourceBase = (byte*)source;
            long sourceUvOffset = (long)sourcePitch * height;
            for (int y = 0; y < height; y++)
            {
                Buffer.MemoryCopy(sourceBase + (long)y * sourcePitch, destinationY + (long)y * mapped.RowPitch, width, width);
            }
            int chromaHeight = height / 2;
            for (int y = 0; y < chromaHeight; y++)
            {
                Buffer.MemoryCopy(sourceBase + sourceUvOffset + (long)y * sourcePitch, destinationUv + (long)y * mapped.RowPitch, width, width);
            }
        }
        finally
        {
            _context.Unmap(surfaces.Staging, 0);
        }
    }

    private SoftwareSurfaces EnsureSoftwareSurfaces(int width, int height)
    {
        if (_software is not null && _software.Width == width && _software.Height == height)
            return _software;

        ReleaseSoftwareSurfaces();
        var surfaces = new SoftwareSurfaces { Width = width, Height = height };
        try
        {
            surfaces.Staging = _device.CreateTexture2D(new Texture2DDescription(
                Format.NV12, width, height, 1, 1, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Write, 1, 0, ResourceOptionFlags.None));
            surfaces.Targets = new ID3D11Texture2D[SoftwareRingSize];
            for (int i = 0; i < surfaces.Targets.Length; i++)
            {
                surfaces.Targets[i] = _device.CreateTexture2D(new Texture2DDescription(
                    Format.NV12, width, height, 1, 1, BindFlags.Decoder, ResourceUsage.Default, CpuAccessFlags.None, 1, 0, ResourceOptionFlags.None));
            }
            _software = surfaces;
            return surfaces;
        }
        catch
        {
            DisposeSoftwareSurfaces(surfaces);
            throw;
        }
    }

    private void ReleaseSoftwareSurfaces()
    {
        if (_software is not null)
        {
            DisposeSoftwareSurfaces(_software);
            _software = null;
        }
    }

    private static void DisposeSoftwareSurfaces(SoftwareSurfaces surfaces)
    {
        foreach (ID3D11Texture2D target in surfaces.Targets)
            target?.Dispose();
        surfaces.Targets = Array.Empty<ID3D11Texture2D>();
        surfaces.Staging?.Dispose();
        surfaces.Staging = null!;
    }

    // ---------------------------------------------------------------------
    // Keyframe detection and error recovery
    // ---------------------------------------------------------------------

    internal static bool AnnexBContainsKeyFrame(ReadOnlySpan<byte> data, VideoCodecKind codec)
    {
        int index = 0;
        while (index + 3 < data.Length)
        {
            if (data[index] == 0 && data[index + 1] == 0 && data[index + 2] == 1)
            {
                int payload = index + 3;
                if (payload < data.Length)
                {
                    if (codec == VideoCodecKind.Hevc)
                    {
                        if (payload + 1 < data.Length)
                        {
                            int nalType = (data[payload] >> 1) & 0x3F;
                            // IRAP pictures: BLA_W_LP..CRA_NUT (includes IDR_W_RADL / IDR_N_LP).
                            if (nalType is >= 16 and <= 21)
                                return true;
                        }
                    }
                    else
                    {
                        int nalType = data[payload] & 0x1F;
                        if (nalType == 5)
                            return true;
                    }
                }
                index = payload;
            }
            else
            {
                index++;
            }
        }
        return false;
    }

    private void RecoverFromDecodeError(Exception error)
    {
        LastError = error.ToString();
        Interlocked.Increment(ref _decodeErrors);
        _waitingForKeyframe = true;
    }

    private static double ElapsedMs(long startTicks) =>
        (Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency;

    // ---------------------------------------------------------------------
    // Teardown
    // ---------------------------------------------------------------------

    private void CleanupTransform(bool sendEndOfStream)
    {
        try
        {
            if (sendEndOfStream && _streaming)
            {
                _transform.ProcessMessage(TMessageType.MessageNotifyEndOfStream, UIntPtr.Zero);
                _transform.ProcessMessage(TMessageType.MessageCommandFlush, UIntPtr.Zero);
                _transform.ProcessMessage(TMessageType.MessageNotifyEndStreaming, UIntPtr.Zero);
            }
        }
        catch (SharpGenException)
        {
            // The transform may have failed during initialization or teardown.
        }
        _streaming = false;

        while (_ready.Count > 0)
            _ready.Dequeue().Dispose();
        _submitted.Clear();

        if (_codecApi != IntPtr.Zero)
        {
            Marshal.Release(_codecApi);
            _codecApi = IntPtr.Zero;
        }
        _setCodec = null;
        _isCodecSupported = null;
        _events?.Dispose();
        _events = null;
        _suppliedOutputBufferSize = 0;
        _suppliesOutputBuffers = false;
        if (_transform is not null)
        {
            try
            {
                MFShutdownObject(_transform);
            }
            catch (SharpGenException)
            {
                // Best-effort shutdown; the wrapper is still released below.
            }
            _transform.Dispose();
            _transform = null!;
        }
        _deviceManager?.Dispose();
        _deviceManager = null;
        ReleaseSoftwareSurfaces();
        _usesGpuSurface = false;
        _isAsync = false;
        _credits = 0;
        _nextSampleTime = 0;
        LowLatencyModeApplied = false;
        LowLatencyCodecApiSupported = false;
        LowLatencyAttributeWritten = false;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            CleanupTransform(sendEndOfStream: true);
        }
        // _context / _device are borrowed from the owning ID3D11Device (device.ImmediateContext
        // returns one cached shared wrapper). Never dispose them here; the outermost device owner
        // releases the device and its immediate context.
    }
}
