using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using SharpGen.Runtime;
using Vortice.Direct3D11;
using Vortice.MediaFoundation;
using static Vortice.MediaFoundation.MediaFactory;

namespace NexDesk.Stream.Host;

/// <summary>
/// Receives one complete Annex-B access unit encoded by <see cref="HardwareVideoEncoder"/>.
/// The data span points into a pooled buffer and is only valid for the duration of the callback.
/// </summary>
public delegate void EncodedFrameHandler(ReadOnlySpan<byte> annexBData, bool isKeyFrame, bool isHevc, uint timestampUs, double encodeLatencyMs);

/// <summary>
/// Hardware low-latency Media Foundation video encoder fed directly with DXGI surfaces
/// (IMFDXGIDeviceManager + MFCreateDXGISurfaceBuffer, GPU zero-copy). Supports H.264 and optional
/// HEVC (automatically falling back to H.264 when no usable hardware HEVC MFT exists).
/// Low latency defaults: CODECAPI_AVLowLatencyMode, zero B-frames, CBR rate control, 2 second GOP
/// with on-demand IDR. Every IDR output is prefixed with the cached SPS/PPS (H.264) or
/// VPS/SPS/PPS (HEVC) parameter sets in Annex-B format so receivers can decode after reconnect or
/// loss at any time.
/// </summary>
public sealed class HardwareVideoEncoder : IDisposable
{
    private const int NoEvents = unchecked((int)0xC00D3E80);
    private const int NeedMoreInput = unchecked((int)0xC00D6D72);
    private const int StreamChange = unchecked((int)0xC00D6D61);
    private const int MaxEncodedBytes = 16 * 1024 * 1024;
    private const int ProvidesOrCanProvideSamples = 0x100 | 0x200;

    private static readonly Guid CodecApiId = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");
    private static readonly Guid LowLatencyKey = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    private static readonly Guid CommonLowLatencyKey = new("9d3ecd55-89e8-490a-970a-0c9548d5a56e");
    private static readonly Guid RateControlKey = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    private static readonly Guid MeanBitRateKey = new("f7222374-2144-4815-b550-a37f8e12ee52");
    private static readonly Guid MaxBitRateKey = new("9651eae4-39b9-4ebf-85ef-d7f444ec7465");
    private static readonly Guid BFramesKey = new("8d390aac-dc5c-4200-b57f-814d04babab2");
    private static readonly Guid GopSizeKey = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    private static readonly Guid ForceKeyFrameKey = new("398c1b98-8353-475a-9ef2-8f265d260345");

    private const ushort VariantBool = 11;
    private const ushort VariantUInt32 = 19;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetCodecValue(IntPtr self, ref Guid property, ref VariantValue value);

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct VariantValue
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public uint Value;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetAllocatedBlob(IntPtr self, ref Guid key, out IntPtr data, out uint size);

    private struct PendingInput
    {
        public long SampleTime;
        public uint TimestampUs;
        public long SubmitTicks;
        public Nv12SurfaceLease Lease;
        public bool HasLease;
    }

    private struct EncodedOutput
    {
        public byte[] Buffer;
        public int Length;
        public bool IsKeyFrame;
        public bool IsHevc;
        public uint TimestampUs;
        public double LatencyMs;
    }

    private readonly object _gate = new();
    private readonly object _flushGate = new();
    private readonly Queue<EncodedOutput> _readyOutputs = new();
    private int _flushingThreadId;
    private readonly VideoCodecKind _requestedCodec;
    private readonly int _width;
    private readonly int _height;
    private readonly int _fps;
    private int[] _nalOffsets = new int[64];
    private int[] _nalLengths = new int[64];
    private readonly List<PendingInput> _pending = new();

    private IMFTransform _transform = null!;
    private string _encoderName = string.Empty;
    private VideoCodecKind _actualCodec;
    private bool _isHardware;
    private IMFMediaEventGenerator? _events;
    private IMFDXGIDeviceManager? _deviceManager;
    private IMFSample? _suppliedOutputSample;
    private IntPtr _codecApi;
    private SetCodecValue? _setCodec;
    private int _credits;
    private int _nalLengthSize = 4;
    private byte[]? _vps;
    private byte[]? _sps;
    private byte[]? _pps;
    private bool _sentKeyframe;
    private bool _streaming;
    private bool _usesGpuSurface;
    private bool _disposed;
    private long _nextSampleTime;
    private int _bitrate;
    private bool _forceKeyframeRequested = true;
    private long _encodedFrames;
    private long _keyFrames;
    private long _droppedFrames;
    private long _keyframeRequestsApplied;
    private double _lastEncodeLatencyMs;
    private bool _lastFrameWasKeyFrame;

    public HardwareVideoEncoder(ID3D11Device device, HardwareEncoderOptions options)
    {
        if (device is null) throw new ArgumentNullException(nameof(device));
        if (options is null) throw new ArgumentNullException(nameof(options));
        ValidateOptions(options);

        _requestedCodec = options.Codec;
        _width = options.Width;
        _height = options.Height;
        _fps = options.Fps;
        _bitrate = options.Bitrate;

        var candidates = new List<(VideoCodecKind Codec, Guid Subtype)>();
        if (options.Codec == VideoCodecKind.Hevc)
        {
            candidates.Add((VideoCodecKind.Hevc, VideoFormatGuids.Hevc));
            candidates.Add((VideoCodecKind.Hevc, VideoFormatGuids.HevcEs));
        }
        candidates.Add((VideoCodecKind.H264, VideoFormatGuids.H264));

        Exception? lastError = null;
        string lastDescription = string.Empty;
        foreach ((VideoCodecKind codec, Guid subtype) in candidates)
        {
            var registerType = new RegisterTypeInfo
            {
                GuidMajorType = MediaTypeGuids.Video,
                GuidSubtype = subtype,
            };
            MFTEnumEx(TransformCategoryGuids.VideoEncoder,
                (uint)(EnumFlag.EnumFlagHardware | EnumFlag.EnumFlagSortandfilter),
                null, registerType, out IntPtr list, out uint count);
            try
            {
                for (int i = 0; i < count; i++)
                {
                    IntPtr activationPointer = Marshal.ReadIntPtr(list, i * IntPtr.Size);
                    Marshal.WriteIntPtr(list, i * IntPtr.Size, IntPtr.Zero);
                    if (activationPointer == IntPtr.Zero)
                        continue;

                    using var activate = new IMFActivate(activationPointer);
                    IMFTransform? transform = null;
                    string name = string.Empty;
                    try
                    {
                        name = activate.GetString(TransformAttributeKeys.MftFriendlyNameAttribute) ?? "Hardware encoder MFT";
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
                        if (!d3d11Aware)
                            throw new InvalidOperationException($"Encoder MFT '{name}' does not support D3D11 GPU surfaces.");

                        _transform = transform;
                        _encoderName = string.IsNullOrWhiteSpace(name) ? "Media Foundation hardware encoder" : name;
                        _actualCodec = codec;
                        _isHardware = true;
                        transform = null; // ownership transferred to this instance

                        try
                        {
                            Initialize(device, options, codec, subtype);
                            return;
                        }
                        catch (Exception error)
                        {
                            lastError = error;
                            lastDescription = $"{codec} '{_encoderName}'";
                            CleanupTransform(sendEndOfStream: false);
                            continue;
                        }
                    }
                    catch (Exception error)
                    {
                        lastError = error;
                        lastDescription = $"{codec} '{name}'";
                        transform?.Dispose();
                    }
                }
            }
            finally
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

        throw new InvalidOperationException(
            $"No Media Foundation hardware encoder could be initialized (last attempt: {lastDescription}).", lastError);
    }

    public string EncoderName => _encoderName;
    public bool IsHardware => _isHardware;
    public bool UsesGpuSurface => _usesGpuSurface;
    public VideoCodecKind RequestedCodec => _requestedCodec;
    public VideoCodecKind Codec => _actualCodec;
    public bool FellBackFromHevc => _requestedCodec == VideoCodecKind.Hevc && _actualCodec == VideoCodecKind.H264;
    public bool IsHevc => _actualCodec == VideoCodecKind.Hevc;
    public bool IsAsync => _events is not null;
    public int Width => _width;
    public int Height => _height;
    public int Fps => _fps;
    public bool LowLatencyModeApplied { get; private set; }
    public bool BFramesDisabled { get; private set; }
    public bool RateControlCbrApplied { get; private set; }
    public bool GopConfigured { get; private set; }

    public long EncodedFrames
    {
        get { lock (_gate) return _encodedFrames; }
    }

    public long KeyFrames
    {
        get { lock (_gate) return _keyFrames; }
    }

    public long DroppedFrames
    {
        get { lock (_gate) return _droppedFrames; }
    }

    public long KeyframeRequestsApplied
    {
        get { lock (_gate) return _keyframeRequestsApplied; }
    }

    public double LastEncodeLatencyMs
    {
        get { lock (_gate) return _lastEncodeLatencyMs; }
    }

    public bool LastFrameWasKeyFrame
    {
        get { lock (_gate) return _lastFrameWasKeyFrame; }
    }

    public int TargetBitrate
    {
        get { lock (_gate) return _bitrate; }
    }

    public int PendingInputCount
    {
        get { lock (_gate) return _pending.Count; }
    }

    public bool CanAcceptInput
    {
        get
        {
            lock (_gate)
                return !_disposed && (_events is null || _credits > 0);
        }
    }

    /// <summary>
    /// Reserves the next monotonic 64-bit Media Foundation sample time (100 ns units). Protocol
    /// frame timestamps are 32-bit microseconds and wrap every ~71.6 minutes, so they must never
    /// be multiplied directly into the MFT sample time.
    /// </summary>
    internal static long ReserveSampleTime(ref long nextSampleTime, int fps)
    {
        long reserved = nextSampleTime;
        long duration = Math.Max(1L, 10_000_000L / Math.Max(1, fps));
        nextSampleTime = unchecked(reserved + duration);
        return reserved;
    }

    /// <summary>
    /// Optional callback invoked for each encoded Annex-B access unit on a pooled buffer.
    /// </summary>
    public EncodedFrameHandler? FrameEncoded { get; set; }

    private static void ValidateOptions(HardwareEncoderOptions options)
    {
        if (options.Width < 2 || options.Width > 8192 || (options.Width & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Width must be an even value in [2, 8192].");
        if (options.Height < 2 || options.Height > 8192 || (options.Height & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Height must be an even value in [2, 8192].");
        if (options.Fps < 1 || options.Fps > 240)
            throw new ArgumentOutOfRangeException(nameof(options), "Fps must be in [1, 240].");
        if (options.Bitrate < 100_000 || options.Bitrate > 100_000_000)
            throw new ArgumentOutOfRangeException(nameof(options), "Bitrate must be in [100000, 100000000] bits per second.");
    }

    private static IMFAttributes? TryGetAttributes(IMFTransform transform)
    {
        try
        {
            return transform.Attributes;
        }
        catch (SharpGenException error) when (error.ResultCode.Code == unchecked((int)0x80004001))
        {
            return null; // A synchronous MFT may omit its global attribute store.
        }
    }

    private static T Method<T>(IntPtr instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));

    private void Initialize(ID3D11Device device, HardwareEncoderOptions options, VideoCodecKind actualCodec, Guid outputSubtype)
    {
        using IMFAttributes? attributes = TryGetAttributes(_transform);
        if (attributes is not null &&
            attributes.GetUInt32(TransformAttributeKeys.TransformAsync, out uint isAsync).Success && isAsync != 0)
        {
            attributes.SetUInt32(TransformAttributeKeys.TransformAsyncUnlock, 1).CheckError();
            _events = _transform.QueryInterface<IMFMediaEventGenerator>();
        }

        _deviceManager = MFCreateDXGIDeviceManager();
        _deviceManager.ResetDevice(device).CheckError();
        _transform.ProcessMessage(TMessageType.MessageSetD3DManager, (UIntPtr)(ulong)_deviceManager.NativePointer.ToInt64());
        _usesGpuSurface = true;

        Guid codecApiId = CodecApiId;
        if (Marshal.QueryInterface(_transform.NativePointer, ref codecApiId, out _codecApi) >= 0)
            _setCodec = Method<SetCodecValue>(_codecApi, 9);

        LowLatencyModeApplied = options.LowLatency && SetCodecValueInternal(LowLatencyKey, 0xFFFF, VariantBool);
        SetCodecValueInternal(CommonLowLatencyKey, 0xFFFF, VariantBool);
        RateControlCbrApplied = SetCodecValueInternal(RateControlKey, 0, VariantUInt32); // eAVEncCommonRateControlMode_CBR
        BFramesDisabled = SetCodecValueInternal(BFramesKey, 0, VariantUInt32);
        SetCodecValueInternal(MeanBitRateKey, (uint)_bitrate, VariantUInt32);
        SetCodecValueInternal(MaxBitRateKey, (uint)_bitrate, VariantUInt32);

        int gopFrames = options.GopFrames < 0 ? options.Fps * 2 : options.GopFrames;
        uint gopValue = gopFrames > 0 ? (uint)gopFrames : 0x7FFFFFFFu;
        GopConfigured = SetCodecValueInternal(GopSizeKey, gopValue, VariantUInt32);

        using (IMFMediaType output = CreateMediaType(outputSubtype))
        {
            output.SetUInt32(MediaTypeAttributeKeys.AvgBitrate, (uint)_bitrate).CheckError();
            if (actualCodec == VideoCodecKind.H264)
                output.SetUInt32(MediaTypeAttributeKeys.Mpeg2Profile, BFramesDisabled ? 77u : 66u).CheckError(); // Main / Baseline
            try
            {
                _transform.SetOutputType(0, output, 0);
            }
            catch (SharpGenException) when (actualCodec == VideoCodecKind.Hevc)
            {
                // Some HEVC encoders require an explicit Main profile on the output type.
                output.SetUInt32(MediaTypeAttributeKeys.Mpeg2Profile, 1u).CheckError();
                _transform.SetOutputType(0, output, 0);
            }
        }

        using (IMFMediaType input = CreateMediaType(VideoFormatGuids.NV12))
        {
            _transform.SetInputType(0, input, 0);
        }

        ReadParameterSets();

        OutputStreamInfo streamInfo = _transform.GetOutputStreamInfo(0);
        if ((streamInfo.Flags & ProvidesOrCanProvideSamples) == 0)
        {
            _suppliedOutputSample = MFCreateSample();
            using IMFMediaBuffer memory = MFCreateMemoryBuffer(Math.Max(streamInfo.Size, Math.Max(_width * _height, 1024 * 1024)));
            _suppliedOutputSample.AddBuffer(memory);
        }

        _transform.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
        _transform.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
        _streaming = true;
        _forceKeyframeRequested = true;
        // Prime the initial METransformNeedInput event so the first submit needs no separate pump.
        PumpInternal();
    }

    private IMFMediaType CreateMediaType(Guid format)
    {
        IMFMediaType type = MFCreateMediaType();
        type.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video).CheckError();
        type.Set(MediaTypeAttributeKeys.Subtype, format).CheckError();
        type.SetUInt64(MediaTypeAttributeKeys.FrameSize, ((ulong)_width << 32) | (uint)_height).CheckError();
        type.SetUInt64(MediaTypeAttributeKeys.FrameRate, ((ulong)_fps << 32) | 1).CheckError();
        type.SetUInt64(MediaTypeAttributeKeys.PixelAspectRatio, (1UL << 32) | 1).CheckError();
        type.SetUInt32(MediaTypeAttributeKeys.InterlaceMode, 2).CheckError(); // Progressive
        return type;
    }

    private bool SetCodecValueInternal(Guid property, uint value, ushort variantType)
    {
        if (_setCodec is null)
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

    /// <summary>
    /// Dynamically changes the encoder target bitrate (for ABR). Returns true when the hardware
    /// encoder accepted the new value. Thread-safe and safe to call from another thread.
    /// </summary>
    public bool TrySetBitrate(int bitsPerSecond)
    {
        if (bitsPerSecond < 100_000 || bitsPerSecond > 100_000_000)
            return false;
        lock (_gate)
        {
            if (_disposed)
                return false;
            bool ok = SetCodecValueInternal(MeanBitRateKey, (uint)bitsPerSecond, VariantUInt32);
            if (ok)
            {
                SetCodecValueInternal(MaxBitRateKey, (uint)bitsPerSecond, VariantUInt32);
                _bitrate = bitsPerSecond;
            }
            return ok;
        }
    }

    /// <summary>
    /// Requests an IDR keyframe on the next submitted frame. Thread-safe.
    /// </summary>
    public void RequestKeyframe()
    {
        lock (_gate)
        {
            if (!_disposed)
                _forceKeyframeRequested = true;
        }
    }

    /// <summary>
    /// Submits a GPU NV12 surface to the hardware encoder. On success (returns true) the encoder
    /// takes ownership of <paramref name="surface"/> and returns it to its pool after the hardware
    /// has produced and released the corresponding output sample. On failure or exception the
    /// caller keeps ownership and must dispose the lease.
    /// </summary>
    public bool SubmitFrame(Nv12SurfaceLease surface, uint timestampUs, bool forceKeyframe = false)
    {
        bool accepted;
        lock (_gate)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(HardwareVideoEncoder));
            if (!surface.IsValid)
                throw new ArgumentException("The surface lease is empty.", nameof(surface));
            if (_events is not null && _credits <= 0)
                return false;

            bool requestKey = forceKeyframe || _forceKeyframeRequested;
            long sampleTime = ReserveSampleTime(ref _nextSampleTime, _fps);
            long submitTicks = Stopwatch.GetTimestamp();
            IMFMediaBuffer? buffer = null;
            IMFSample? sample = null;
            try
            {
                buffer = MFCreateDXGISurfaceBuffer(typeof(ID3D11Texture2D).GUID, surface.Texture, 0, false);
                buffer.CurrentLength = _width * _height * 3 / 2;
                sample = MFCreateSample();
                sample.AddBuffer(buffer);
                buffer.Dispose();
                buffer = null;
                sample.SampleTime = sampleTime;
                sample.SampleDuration = Math.Max(1, 10_000_000L / _fps);

                if (requestKey)
                    SetCodecValueInternal(ForceKeyFrameKey, 1, VariantUInt32);

                _transform.ProcessInput(0, sample, 0);
                sample.Dispose();
                sample = null;

                _pending.Add(new PendingInput
                {
                    SampleTime = sampleTime,
                    TimestampUs = timestampUs,
                    SubmitTicks = submitTicks,
                    Lease = surface,
                    HasLease = true,
                });
                if (requestKey)
                {
                    _forceKeyframeRequested = false;
                    _keyframeRequestsApplied++;
                }
                if (_events is not null)
                    _credits--;
                PumpInternal();
                accepted = true;
            }
            catch
            {
                sample?.Dispose();
                buffer?.Dispose();
                throw;
            }
        }
        // Deliver encoded frames only after _gate is released so external callbacks never run
        // under the encoder lock.
        FlushEncodedOutputs();
        return accepted;
    }

    /// <summary>Drains pending async MFT events and output samples.</summary>
    public void Pump()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            PumpInternal();
        }
        FlushEncodedOutputs();
    }

    /// <summary>
    /// Pumps until every submitted frame has produced its output or the timeout expires.
    /// Returns true when all pending inputs were drained.
    /// </summary>
    public bool Drain(TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            bool drained;
            bool disposedNow;
            lock (_gate)
            {
                disposedNow = _disposed;
                drained = false;
                if (!_disposed)
                {
                    PumpInternal();
                    drained = _pending.Count == 0;
                }
            }
            FlushEncodedOutputs();
            if (disposedNow)
                return false;
            if (drained)
                return true;
            if (watch.Elapsed >= timeout)
                return false;
            Thread.Sleep(1);
        }
    }

    /// <summary>
    /// Invokes FrameEncoded for every completed access unit outside the encoder lock. Frames are
    /// copied into pooled buffers while _gate is held; each buffer is returned in a finally block
    /// after the callback completes.
    /// </summary>
    private void FlushEncodedOutputs()
    {
        int currentThreadId = Environment.CurrentManagedThreadId;
        while (true)
        {
            lock (_flushGate)
            {
                // A callback re-entering Pump/SubmitFrame/Drain on this same thread leaves its
                // outputs queued for the outer drain loop instead of deadlocking on itself.
                if (_flushingThreadId == currentThreadId)
                    return;
                while (_flushingThreadId != 0)
                    Monitor.Wait(_flushGate);
                _flushingThreadId = currentThreadId;
            }

            try
            {
                // Drain outside every lock: the callback must never hold _gate or _flushGate.
                while (true)
                {
                    EncodedOutput output;
                    lock (_gate)
                    {
                        if (_readyOutputs.Count == 0)
                            break;
                        output = _readyOutputs.Dequeue();
                    }
                    try
                    {
                        FrameEncoded?.Invoke(
                            output.Buffer.AsSpan(0, output.Length),
                            output.IsKeyFrame,
                            output.IsHevc,
                            output.TimestampUs,
                            output.LatencyMs);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(output.Buffer);
                    }
                }
            }
            finally
            {
                lock (_flushGate)
                {
                    _flushingThreadId = 0;
                    Monitor.PulseAll(_flushGate);
                }
            }

            lock (_gate)
            {
                if (_readyOutputs.Count == 0)
                    return;
            }
            // An output arrived after the drain loop saw an empty queue; drain it before returning.
        }
    }

    private void PumpInternal()
    {
        if (_events is null)
        {
            while (ReadOutput()) { }
            return;
        }

        while (true)
        {
            IMFMediaEvent mediaEvent;
            try
            {
                mediaEvent = _events.GetEvent(1); // MF_EVENT_FLAG_NO_WAIT
            }
            catch (SharpGenException error) when (error.ResultCode.Code == NoEvents)
            {
                return;
            }

            using (mediaEvent)
            {
                mediaEvent.Status.CheckError();
                if (mediaEvent.Type == MediaEventTypes.TransformNeedInput)
                    _credits++;
                else if (mediaEvent.Type == MediaEventTypes.TransformHaveOutput)
                    ReadOutput();
            }
        }
    }

    private bool ReadOutput()
    {
        IMFSample? supplied = _suppliedOutputSample;
        var result = new OutputDataBuffer { Sample = supplied };
        try
        {
            Result status = _transform.ProcessOutput(0, 1, ref result, out _);
            if (status.Code == NeedMoreInput)
                return false;
            if (status.Code == StreamChange)
            {
                using IMFMediaType type = _transform.GetOutputAvailableType(0, 0);
                _transform.SetOutputType(0, type, 0);
                ReadParameterSets();
                return true;
            }
            status.CheckError();
            if (result.Sample is not null)
                ProcessOutputSample(result.Sample);
            return true;
        }
        finally
        {
            result.Events?.Dispose();
            // SharpGen wraps returned COM pointers again even for a caller-provided sample.
            if (result.Sample is not null && !ReferenceEquals(result.Sample, supplied))
            {
                if (supplied is not null && result.Sample.NativePointer == supplied.NativePointer)
                    result.Sample.NativePointer = IntPtr.Zero;
                result.Sample.Dispose();
            }
        }
    }

    private void ProcessOutputSample(IMFSample sample)
    {
        int matchIndex = -1;
        if (_pending.Count > 0)
        {
            for (int i = 0; i < _pending.Count; i++)
            {
                if (_pending[i].SampleTime == sample.SampleTime)
                {
                    matchIndex = i;
                    break;
                }
            }
            if (matchIndex < 0)
                matchIndex = 0; // encoders preserve frame order; low-latency mode has no B-frames
        }

        bool hasPending = matchIndex >= 0;
        PendingInput pending = default;
        if (hasPending)
        {
            pending = _pending[matchIndex];
            _pending.RemoveAt(matchIndex);
        }

        try
        {
            double latencyMs = hasPending
                ? (Stopwatch.GetTimestamp() - pending.SubmitTicks) * 1000.0 / Stopwatch.Frequency
                : 0.0;
            uint timestampUs = hasPending ? pending.TimestampUs : unchecked((uint)(sample.SampleTime / 10));
            WriteSample(sample, timestampUs, latencyMs);
        }
        finally
        {
            if (hasPending && pending.HasLease)
                pending.Lease.Dispose();
        }
    }

    private void WriteSample(IMFSample sample, uint timestampUs, double latencyMs)
    {
        using IMFMediaBuffer buffer = sample.ConvertToContiguousBuffer();
        int length = buffer.CurrentLength;
        if (length <= 0 || length > MaxEncodedBytes)
        {
            _droppedFrames++;
            return;
        }

        byte[] sourceBuffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            buffer.Lock(out IntPtr data, out _, out _);
            try
            {
                Marshal.Copy(data, sourceBuffer, 0, length);
            }
            finally
            {
                buffer.Unlock();
            }
            ProcessEncodedBuffer(sourceBuffer.AsSpan(0, length), timestampUs, latencyMs);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(sourceBuffer);
        }
    }

    private void ProcessEncodedBuffer(ReadOnlySpan<byte> source, uint timestampUs, double latencyMs)
    {
        int nalCount = ParseNalUnits(source);
        if (nalCount <= 0)
        {
            _droppedFrames++;
            return;
        }

        bool isKeyFrame = false;
        for (int i = 0; i < nalCount; i++)
        {
            ReadOnlySpan<byte> nal = source.Slice(_nalOffsets[i], _nalLengths[i]);
            CacheParameterSet(nal);
            if (IsKeyframeNal(nal))
                isKeyFrame = true;
        }

        if (isKeyFrame && !HasParameterSets())
            ReadParameterSets();

        if (isKeyFrame)
        {
            if (!HasParameterSets())
            {
                _droppedFrames++;
                return;
            }
        }
        else if (!_sentKeyframe)
        {
            _droppedFrames++;
            return;
        }

        int needed = 0;
        if (isKeyFrame)
            needed += ParameterSetsLength();
        for (int i = 0; i < nalCount; i++)
        {
            ReadOnlySpan<byte> nal = source.Slice(_nalOffsets[i], _nalLengths[i]);
            if (isKeyFrame && IsParameterSetNal(nal))
                continue;
            needed += 4 + nal.Length;
        }
        if (needed <= 0)
        {
            _droppedFrames++;
            return;
        }

        byte[] outputBuffer = ArrayPool<byte>.Shared.Rent(needed);
        bool handedOff = false;
        try
        {
            int position = 0;
            if (isKeyFrame)
                WriteParameterSets(outputBuffer, ref position);
            for (int i = 0; i < nalCount; i++)
            {
                int offset = _nalOffsets[i];
                int nalLength = _nalLengths[i];
                ReadOnlySpan<byte> nal = source.Slice(offset, nalLength);
                if (isKeyFrame && IsParameterSetNal(nal))
                    continue;
                WriteStartCode(outputBuffer, ref position);
                nal.CopyTo(outputBuffer.AsSpan(position, nalLength));
                position += nalLength;
            }

            if (isKeyFrame)
            {
                _sentKeyframe = true;
                _keyFrames++;
            }
            _encodedFrames++;
            _lastEncodeLatencyMs = latencyMs;
            _lastFrameWasKeyFrame = isKeyFrame;

            if (FrameEncoded is not null)
            {
                // Queue the pooled Annex-B copy; the callback is invoked after _gate is released
                // and the buffer is returned to the pool in FlushEncodedOutputs' finally block.
                _readyOutputs.Enqueue(new EncodedOutput
                {
                    Buffer = outputBuffer,
                    Length = position,
                    IsKeyFrame = isKeyFrame,
                    IsHevc = _actualCodec == VideoCodecKind.Hevc,
                    TimestampUs = timestampUs,
                    LatencyMs = latencyMs,
                });
                handedOff = true;
            }
        }
        finally
        {
            if (!handedOff)
                ArrayPool<byte>.Shared.Return(outputBuffer);
        }
    }

    private static void WriteStartCode(byte[] destination, ref int position)
    {
        destination[position] = 0;
        destination[position + 1] = 0;
        destination[position + 2] = 0;
        destination[position + 3] = 1;
        position += 4;
    }

    private bool HasParameterSets() => _sps is not null && _pps is not null;

    private int ParameterSetsLength()
    {
        int total = 0;
        if (_actualCodec == VideoCodecKind.Hevc && _vps is not null)
            total += 4 + _vps.Length;
        if (_sps is not null) total += 4 + _sps.Length;
        if (_pps is not null) total += 4 + _pps.Length;
        return total;
    }

    private void WriteParameterSets(byte[] destination, ref int position)
    {
        if (_actualCodec == VideoCodecKind.Hevc && _vps is not null)
            WriteNal(destination, ref position, _vps);
        if (_sps is not null)
            WriteNal(destination, ref position, _sps);
        if (_pps is not null)
            WriteNal(destination, ref position, _pps);
    }

    private static void WriteNal(byte[] destination, ref int position, byte[] nal)
    {
        WriteStartCode(destination, ref position);
        nal.CopyTo(destination.AsSpan(position, nal.Length));
        position += nal.Length;
    }

    private bool IsKeyframeNal(ReadOnlySpan<byte> nal)
    {
        if (nal.IsEmpty)
            return false;
        if (_actualCodec == VideoCodecKind.Hevc)
        {
            if (nal.Length < 2)
                return false;
            int type = (nal[0] >> 1) & 0x3F;
            // IRAP pictures: BLA_W_LP..CRA_NUT. IDR_W_RADL / IDR_N_LP are the usual forced-IDR output.
            return type is >= 16 and <= 21;
        }
        return (nal[0] & 0x1F) == 5;
    }

    private bool IsParameterSetNal(ReadOnlySpan<byte> nal)
    {
        if (nal.IsEmpty)
            return false;
        if (_actualCodec == VideoCodecKind.Hevc)
        {
            int type = (nal[0] >> 1) & 0x3F;
            return type is 32 or 33 or 34;
        }
        int h264Type = nal[0] & 0x1F;
        return h264Type is 7 or 8;
    }

    private void CacheParameterSet(ReadOnlySpan<byte> nal)
    {
        if (nal.IsEmpty)
            return;
        if (_actualCodec == VideoCodecKind.Hevc)
        {
            if (nal.Length < 2)
                return;
            int type = (nal[0] >> 1) & 0x3F;
            switch (type)
            {
                case 32:
                    if (!SameContents(_vps, nal)) _vps = nal.ToArray();
                    break;
                case 33:
                    if (!SameContents(_sps, nal)) _sps = nal.ToArray();
                    break;
                case 34:
                    if (!SameContents(_pps, nal)) _pps = nal.ToArray();
                    break;
            }
            return;
        }

        int h264Type = nal[0] & 0x1F;
        if (h264Type == 7)
        {
            if (!SameContents(_sps, nal)) _sps = nal.ToArray();
        }
        else if (h264Type == 8)
        {
            if (!SameContents(_pps, nal)) _pps = nal.ToArray();
        }
    }

    private static bool SameContents(byte[]? existing, ReadOnlySpan<byte> candidate)
        => existing is not null && existing.AsSpan().SequenceEqual(candidate);

    private void ReadParameterSets()
    {
        using IMFMediaType output = _transform.GetOutputCurrentType(0);
        Guid key = MediaTypeAttributeKeys.MpegSequenceHeader;
        GetAllocatedBlob getBlob = Method<GetAllocatedBlob>(output.NativePointer, 16);
        if (getBlob(output.NativePointer, ref key, out IntPtr data, out uint length) < 0)
            return;
        try
        {
            if (length == 0 || length > MaxEncodedBytes)
                return;
            byte[] bytes = new byte[length];
            Marshal.Copy(data, bytes, 0, bytes.Length);
            if (_actualCodec == VideoCodecKind.Hevc)
            {
                if (bytes[0] == 1)
                    ReadHevcConfig(bytes);
                else
                    CacheAnnexBParameterSets(bytes);
            }
            else
            {
                if (bytes[0] == 1 && bytes.Length >= 7)
                    ReadAvcConfig(bytes);
                else
                    CacheAnnexBParameterSets(bytes);
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(data);
        }
    }

    private void ReadAvcConfig(byte[] bytes)
    {
        _nalLengthSize = (bytes[4] & 3) + 1;
        int offset = 6;
        int count = bytes[5] & 0x1F;
        for (int group = 0; group < 2; group++)
        {
            for (int i = 0; i < count; i++)
            {
                if (offset + 2 > bytes.Length)
                    return;
                int size = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset, 2));
                offset += 2;
                if (size == 0 || size > bytes.Length - offset)
                    return;
                CacheParameterSet(bytes.AsSpan(offset, size));
                offset += size;
            }
            if (offset >= bytes.Length)
                return;
            count = bytes[offset++];
        }
    }

    private void ReadHevcConfig(byte[] bytes)
    {
        if (bytes.Length < 23)
            return;
        _nalLengthSize = (bytes[21] & 3) + 1;
        int arrayCount = bytes[22];
        int offset = 23;
        for (int a = 0; a < arrayCount; a++)
        {
            if (offset + 3 > bytes.Length)
                return;
            offset++; // array completeness flag + NAL unit type
            int nalCount = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset, 2));
            offset += 2;
            for (int i = 0; i < nalCount; i++)
            {
                if (offset + 2 > bytes.Length)
                    return;
                int size = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset, 2));
                offset += 2;
                if (size == 0 || size > bytes.Length - offset)
                    return;
                CacheParameterSet(bytes.AsSpan(offset, size));
                offset += size;
            }
        }
    }

    private void CacheAnnexBParameterSets(ReadOnlySpan<byte> bytes)
    {
        int start = FindStartCode(bytes, 0, out int prefix);
        if (start < 0 || start > 3)
            return;
        while (start >= 0)
        {
            int payload = start + prefix;
            int next = FindStartCode(bytes, payload, out int nextPrefix);
            int end = next < 0 ? bytes.Length : next;
            if (end > payload)
                CacheParameterSet(bytes.Slice(payload, end - payload));
            start = next;
            prefix = nextPrefix;
        }
    }

    // ---------------------------------------------------------------------
    // NAL unit parsing (Annex-B start codes or AVCC length prefixes)
    // ---------------------------------------------------------------------

    private int ParseNalUnits(ReadOnlySpan<byte> data)
    {
        // Try exact AVCC parsing first: for a valid Annex-B stream starting with 00 00 00 01 this
        // almost always fails immediately because the interpreted length is 1 byte. Trying AVCC
        // first avoids misclassifying AVCC payloads whose first length bytes look like 00 00 01.
        if (TryParseAvcc(data, _nalLengthSize, out int count))
            return count;
        if (TryParseAnnexB(data, out count))
            return count;
        // Fallback: some encoders emit AVCC with a 4-byte length prefix even after reporting another
        // length size in the decoder configuration record.
        if (_nalLengthSize != 4 && TryParseAvcc(data, 4, out count))
            return count;
        return 0;
    }

    private bool TryParseAvcc(ReadOnlySpan<byte> data, int lengthSize, out int count)
    {
        count = 0;
        if (lengthSize < 1 || lengthSize > 4 || data.Length <= lengthSize)
            return false;
        int offset = 0;
        int found = 0;
        while (offset < data.Length)
        {
            if (offset + lengthSize > data.Length)
                return false;
            uint size = 0;
            for (int i = 0; i < lengthSize; i++)
                size = (size << 8) | data[offset++];
            if (size == 0 || size > (uint)(data.Length - offset))
                return false;
            AddNal(offset, (int)size, ref found);
            offset += (int)size;
        }
        if (found == 0)
            return false;
        count = found;
        return true;
    }

    private bool TryParseAnnexB(ReadOnlySpan<byte> data, out int count)
    {
        count = 0;
        int start = FindStartCode(data, 0, out int prefix);
        if (start < 0 || start > 3)
            return false;
        for (int i = 0; i < start; i++)
        {
            if (data[i] != 0)
                return false;
        }
        while (start >= 0)
        {
            int payload = start + prefix;
            int next = FindStartCode(data, payload, out int nextPrefix);
            int end = next < 0 ? data.Length : next;
            if (end > payload)
                AddNal(payload, end - payload, ref count);
            start = next;
            prefix = nextPrefix;
        }
        return count > 0;
    }

    private void AddNal(int offset, int length, ref int count)
    {
        if (count >= _nalOffsets.Length)
        {
            int newSize = _nalOffsets.Length * 2;
            Array.Resize(ref _nalOffsets, newSize);
            Array.Resize(ref _nalLengths, newSize);
        }
        _nalOffsets[count] = offset;
        _nalLengths[count] = length;
        count++;
    }

    private static int FindStartCode(ReadOnlySpan<byte> data, int start, out int prefix)
    {
        for (int i = start; i + 2 < data.Length; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0)
                continue;
            if (data[i + 2] == 1)
            {
                prefix = 3;
                return i;
            }
            if (data[i + 2] == 0 && i + 3 < data.Length && data[i + 3] == 1)
            {
                prefix = 4;
                return i;
            }
        }
        prefix = 0;
        return -1;
    }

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

        for (int i = 0; i < _pending.Count; i++)
        {
            if (_pending[i].HasLease)
                _pending[i].Lease.Dispose();
        }
        _pending.Clear();

        while (_readyOutputs.Count > 0)
            ArrayPool<byte>.Shared.Return(_readyOutputs.Dequeue().Buffer);
        _nextSampleTime = 0;

        if (_codecApi != IntPtr.Zero)
        {
            Marshal.Release(_codecApi);
            _codecApi = IntPtr.Zero;
        }
        _setCodec = null;
        _events?.Dispose();
        _events = null;
        _suppliedOutputSample?.Dispose();
        _suppliedOutputSample = null;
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

        _usesGpuSurface = false;
        _credits = 0;
        _nalLengthSize = 4;
        _vps = null;
        _sps = null;
        _pps = null;
        _sentKeyframe = false;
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
    }
}
