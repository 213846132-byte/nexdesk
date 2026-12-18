using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NexDesk.Stream.Core;

namespace NexDesk.Stream.Host;

/// <summary>Capability bits advertised in Ch0 HelloAck.</summary>
[Flags]
public enum NativeHostCapabilities : uint
{
    None = 0,
    CodecH264 = 1u << 0,
    CodecHevc = 1u << 1,
    HardwareEncode = 1u << 2,
    GpuSurfaceZeroCopy = 1u << 3,
    CursorShape = 1u << 4,
    CursorPosition = 1u << 5,
    InputKeyboardScanCode = 1u << 6,
    InputMouseAbsolute = 1u << 7,
    InputMouseRelative = 1u << 8,
    InputMouseButtons = 1u << 9,
    InputMouseWheel = 1u << 10,
    InputLeaseAllRelease = 1u << 11,
    ControlFragmentation = 1u << 12,
    VideoFecXor = 1u << 13,
    AudioPcm16 = 1u << 14,
    AudioImaAdpcm = 1u << 15,
}

/// <summary>Status byte carried by Ch0 HelloAck (0 = accepted).</summary>
public enum HelloAckStatus : byte
{
    Ok = 0,
    UnsupportedProtocolVersion = 1,
    InvalidParameters = 2,
}

/// <summary>Tuning for <see cref="NativeStreamHost"/>.</summary>
public sealed class NativeStreamHostOptions
{
    public int FecMtu { get; init; } = VideoFecPacketizer.DefaultMtu;
    public int FecGroupSize { get; init; } = VideoFecPacketizer.DefaultGroupSize;

    /// <summary>How often the background lease timer checks all sessions (default 20 ms).</summary>
    public int LeaseCheckIntervalMs { get; init; } = 20;
}

/// <summary>Per-session policy registered by <see cref="NativeStreamHost.RegisterSession"/>.</summary>
public sealed class HostSessionOptions
{
    /// <summary>Disconnect lease timeout after which held keys/buttons are all released (default 3000 ms).</summary>
    public long LeaseTimeoutMs { get; init; } = InputStateReconciler.DefaultLeaseTimeoutMs;

    public bool AllowInput { get; init; } = true;
    public bool AllowKeyframeRequests { get; init; } = true;
    public bool AllowBitrateControl { get; init; } = true;

    /// <summary>Whether this session may receive Ch3 audio frames (default true).</summary>
    public bool AllowAudio { get; init; } = true;

    /// <summary>Negotiated/requested audio codec for this session (default <see cref="AudioCodec.Pcm16"/>).</summary>
    public AudioCodec AudioCodec { get; init; } = AudioCodec.Pcm16;

    /// <summary>
    /// Payload security mode for this session (default <see cref="SessionSecurityMode.HmacAuthOnly"/>
    /// for backward compatibility; <see cref="SessionSecurityMode.Aes256Gcm"/> encrypts every packet).
    /// </summary>
    public SessionSecurityMode SecurityMode { get; init; } = SessionSecurityMode.HmacAuthOnly;
}

/// <summary>Diagnostic observer invoked on the capture thread for every encoded frame.</summary>
public delegate void FrameEncodedObserver(
    ReadOnlySpan<byte> annexBData, bool isKeyFrame, bool isHevc, uint timestampUs, uint frameId, double encodeLatencyMs);

/// <summary>
/// Complete native UDP streaming host: binds a <see cref="UdpStreamTransport"/>, drives an
/// <see cref="IVideoCaptureSource"/> through <see cref="VideoFecPacketizer"/> (MTU shards + XOR
/// FEC on Ch2), forwards cursor updates on Ch0 (with automatic <see cref="ControlFragmentation"/>),
/// answers Ch0 handshake/ping/keyframe/bitrate-feedback control messages, and injects Ch1 input on
/// the receive thread through <see cref="IHostInputInjector"/> with reconciler-based lease safety.
/// </summary>
public sealed class NativeStreamHost : IDisposable
{
    public const ushort ProtocolVersion = 1;
    public const int MinBitrateKbps = 500;
    public const int MaxBitrateKbps = 100_000;

    /// <summary>
    /// Maximum raw audio payload accepted from an <see cref="IAudioCaptureSource"/>: the encoded Ch3
    /// packet (11-byte header + payload) must still fit the AES-256-GCM plaintext budget (1384 B),
    /// so payloads above 1373 bytes are rejected before broadcast in every security mode.
    /// </summary>
    public const int MaxAudioCapturePayloadBytes = PacketCodec.MaxEncryptedPayloadLength - AudioPacket.HeaderSize; // 1373
    private const uint MaxHelloDimension = 16384;
    private const uint MaxHelloFps = 240;
    private const uint MaxHelloBitrateKbps = 1_000_000;

    private sealed class HostSession
    {
        public HostSession(uint sessionId, HostSessionOptions options)
        {
            SessionId = sessionId;
            Options = options;
            Reconciler = new InputStateReconciler(options.LeaseTimeoutMs);
            Reconciler.OnDispatch = OnDispatched;
        }

        public uint SessionId { get; }
        public HostSessionOptions Options { get; }
        public InputStateReconciler Reconciler { get; }
        public List<InputEvent> PendingEvents { get; } = new List<InputEvent>(64);
        public object InputGate { get; } = new object();
        public volatile bool Active;
        public volatile bool Closed;
        public bool AwaitingKeyframe;
        public bool KeyFrameSeen;
        public bool KeyFrameShardFailed;
        public int TargetBitrateKbps;

        private void OnDispatched(InputEvent ev) => PendingEvents.Add(ev);
    }

    private readonly IVideoCaptureSource _capture;
    private readonly IHostInputInjector _injector;
    private readonly IAudioCaptureSource? _audioCapture;
    private readonly UdpStreamTransport _transport;
    private readonly VideoFecPacketizer _packetizer;
    private readonly VideoShardSink _shardSink;
    private readonly NativeStreamHostOptions _options;
    private readonly object _gate = new object();
    private readonly object _sessionAdminGate = new object();
    private readonly Dictionary<uint, HostSession> _sessions = new Dictionary<uint, HostSession>();
    private readonly object _cursorGate = new object();
    // Single input ownership, protected by _gate. While an owner is set, only that session's
    // Ch1 packets may reach the injector; every other session is rejected without touching state.
    private uint _inputOwnerSessionId;
    private bool _hasInputOwner;
    private HostSession[] _leaseScratch = Array.Empty<HostSession>();
    [ThreadStatic] private static List<HostSession>? t_broadcastTargets;
    [ThreadStatic] private static List<HostSession>? t_audioTargets;
    private long _audioFrameCounter;
    private long _audioFramesCaptured;
    private long _audioFramesSent;
    private long _audioFramesDropped;
    private int _audioCodecValue = -1;
    private uint _lastAudioSequence;
    private int _pendingBitrateBps;
    private readonly long _originTicks;
    private readonly CancellationTokenSource _captureCts = new CancellationTokenSource();
    private readonly ManualResetEventSlim _leaseStop = new ManualResetEventSlim(false);
    private CursorShapeMessage? _lastCursorShape;
    private CursorPosMessage? _lastCursorPosition;
    private Thread? _leaseThread;
    private Task? _captureTask;
    private int _started;
    private int _disposeState;
    private volatile bool _disposed;
    private volatile FrameEncodedObserver? _frameEncodedObserver;

    private int _targetBitrateKbps;
    private long _frameCounter;
    private int _nextFragmentMessageId;

    private long _framesEncoded;
    private long _videoShardsEmitted;
    private long _videoShardsSent;
    private long _cursorShapesReceived;
    private long _cursorPositionsReceived;
    private long _pingsReceived;
    private long _pongsSent;
    private long _keyframeRequests;
    private int _lastKeyframeRequestReason = -1;
    private long _bitrateFeedbacks;
    private long _bitrateApplications;
    private int _lastBitrateRequestKbps;
    private int _lastBitrateApplied;
    private long _hellosReceived;
    private long _hellosAccepted;
    private long _inputPacketsAccepted;
    private long _inputPacketsRejected;
    private long _inputEventsInjected;
    private long _injectorFailures;
    private long _leaseReleases;
    private long _leaseAllReleases;

    public NativeStreamHost(
        IVideoCaptureSource captureSource,
        IHostInputInjector? inputInjector = null,
        int udpPort = 0,
        NativeStreamHostOptions? options = null,
        IAudioCaptureSource? audioCaptureSource = null)
    {
        _capture = captureSource ?? throw new ArgumentNullException(nameof(captureSource));
        _injector = inputInjector ?? new Win32SendInputInjector();
        _audioCapture = audioCaptureSource;
        _options = options ?? new NativeStreamHostOptions();
        if (_options.LeaseCheckIntervalMs < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "LeaseCheckIntervalMs must be positive.");
        _originTicks = Stopwatch.GetTimestamp();
        _packetizer = new VideoFecPacketizer(_options.FecMtu, _options.FecGroupSize);
        _shardSink = EmitVideoShard;

        int sourceKbps = _capture.TargetBitrate > 0 ? _capture.TargetBitrate / 1000 : 8000;
        _targetBitrateKbps = Math.Clamp(sourceKbps, MinBitrateKbps, MaxBitrateKbps);

        _transport = UdpStreamTransport.CreateHost(udpPort);
        try
        {
            _transport.PacketHandler = OnPacket;
            _capture.FrameEncoded = OnFrameEncoded;
            _capture.OnCursorPosition = OnCursorPosition;
            _capture.OnCursorShape = OnCursorShape;
            _capture.OnCaptureIteration = ApplyPendingBitrateFromCaptureLoop;
            if (_audioCapture is not null)
                _audioCapture.AudioFrameCaptured = OnAudioFrameCaptured;
        }
        catch
        {
            _transport.Dispose();
            throw;
        }
    }

    // ---------------------------------------------------------------------
    // Public surface
    // ---------------------------------------------------------------------

    public UdpStreamTransport Transport => _transport;
    public IVideoCaptureSource CaptureSource => _capture;
    public IHostInputInjector InputInjector => _injector;
    public int Port => _transport.LocalPort;
    public bool IsDisposed => _disposed;
    public bool IsStarted => Volatile.Read(ref _started) != 0;

    public int CaptureWidth => _capture.Width;
    public int CaptureHeight => _capture.Height;
    public int CaptureFps => _capture.Fps;
    public VideoCodecKind ActualCodec => _capture.ActualCodec;
    public VideoCodecKind RequestedCodec => _capture.RequestedCodec;
    public bool IsHardwareEncoder => _capture.IsHardware;
    public bool UsesGpuSurface => _capture.UsesGpuSurface;
    public string GpuName => _capture.GpuName;
    public string EncoderName => _capture.EncoderName;

    public int TargetBitrateKbps => Volatile.Read(ref _targetBitrateKbps);
    public ulong ServerTimestampUs => GetServerTimestampUs();

    public FrameEncodedObserver? FrameEncodedObserver
    {
        get => _frameEncodedObserver;
        set => _frameEncodedObserver = value;
    }

    public long FramesEncoded => Interlocked.Read(ref _framesEncoded);
    public long VideoShardsEmitted => Interlocked.Read(ref _videoShardsEmitted);
    public long VideoShardsSent => Interlocked.Read(ref _videoShardsSent);
    public long CursorShapesReceived => Interlocked.Read(ref _cursorShapesReceived);
    public long CursorPositionsReceived => Interlocked.Read(ref _cursorPositionsReceived);
    public long PingsReceived => Interlocked.Read(ref _pingsReceived);
    public long PongsSent => Interlocked.Read(ref _pongsSent);
    public long KeyframeRequests => Interlocked.Read(ref _keyframeRequests);
    public int LastKeyframeRequestReason => Volatile.Read(ref _lastKeyframeRequestReason);
    public long BitrateFeedbacks => Interlocked.Read(ref _bitrateFeedbacks);
    public long BitrateApplications => Interlocked.Read(ref _bitrateApplications);
    public int LastBitrateRequestKbps => Volatile.Read(ref _lastBitrateRequestKbps);
    public bool LastBitrateApplied => Volatile.Read(ref _lastBitrateApplied) != 0;
    public long HellosReceived => Interlocked.Read(ref _hellosReceived);
    public long HellosAccepted => Interlocked.Read(ref _hellosAccepted);
    public long InputPacketsAccepted => Interlocked.Read(ref _inputPacketsAccepted);
    public long InputPacketsRejected => Interlocked.Read(ref _inputPacketsRejected);
    public long InputEventsInjected => Interlocked.Read(ref _inputEventsInjected);
    public long InjectorFailures => Interlocked.Read(ref _injectorFailures);
    public long LeaseReleases => Interlocked.Read(ref _leaseReleases);
    public long LeaseAllReleases => Interlocked.Read(ref _leaseAllReleases);

    /// <summary>True when an <see cref="IAudioCaptureSource"/> is attached and feeding Ch3.</summary>
    public bool AudioEnabled => _audioCapture is not null;

    /// <summary>Number of captured audio frames received from the source.</summary>
    public long AudioFramesCaptured => Interlocked.Read(ref _audioFramesCaptured);

    /// <summary>Total per-session Ch3 audio datagrams sent (one per active audio-allowed session per frame).</summary>
    public long AudioFramesSent => Interlocked.Read(ref _audioFramesSent);

    /// <summary>Captured frames rejected before broadcast (invalid shape, oversize payload or serialization failure).</summary>
    public long AudioFramesDropped => Interlocked.Read(ref _audioFramesDropped);

    /// <summary>Last sequence number assigned to a captured audio frame.</summary>
    public uint LastAudioSequence => Volatile.Read(ref _lastAudioSequence);

    /// <summary>Codec of the most recently serialized audio frame, or null before the first frame.</summary>
    public AudioCodec? CapturedAudioCodec
    {
        get
        {
            int value = Volatile.Read(ref _audioCodecValue);
            return value < 0 ? null : (AudioCodec)value;
        }
    }

    public int ActiveSessionCount
    {
        get
        {
            lock (_gate)
            {
                int count = 0;
                foreach (HostSession session in _sessions.Values)
                {
                    if (session.Active)
                        count++;
                }
                return count;
            }
        }
    }

    /// <summary>Session that currently owns the single Ch1 input channel, or null when unowned.</summary>
    public uint? InputOwnerSessionId
    {
        get
        {
            lock (_gate)
                return _hasInputOwner ? _inputOwnerSessionId : (uint?)null;
        }
    }

    public CursorShapeMessage? LastCursorShape
    {
        get
        {
            lock (_cursorGate)
            {
                return _lastCursorShape;
            }
        }
    }

    public CursorPosMessage? LastCursorPosition
    {
        get
        {
            lock (_cursorGate)
            {
                return _lastCursorPosition;
            }
        }
    }

    // ---------------------------------------------------------------------
    // Lifecycle
    // ---------------------------------------------------------------------

    /// <summary>Starts the capture loop and the background input lease timer. Idempotent.</summary>
    public void Start()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(NativeStreamHost));
        if (Interlocked.Exchange(ref _started, 1) != 0)
            return;

        _leaseThread = new Thread(LeaseLoop)
        {
            IsBackground = true,
            Name = "NexDesk.Stream.LeaseTimer",
        };
        _leaseThread.Start();
        try
        {
            _captureTask = _capture.RunAsync(_captureCts.Token);
        }
        catch
        {
            _captureCts.Cancel();
            _leaseStop.Set();
            throw;
        }

        if (_audioCapture is not null)
        {
            try
            {
                _audioCapture.Start();
            }
            catch
            {
                // Audio capture failures (for example no sound card in a headless session) must never
                // prevent the video/input stream from starting.
            }
        }
    }

    public void RegisterSession(uint sessionId, ReadOnlySpan<byte> sessionKey, HostSessionOptions options)
    {
        if (options is null)
            throw new ArgumentNullException(nameof(options));
        if (options.LeaseTimeoutMs < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "LeaseTimeoutMs must be positive.");
        if (options.AudioCodec != AudioCodec.Pcm16 && options.AudioCodec != AudioCodec.ImaAdpcm)
            throw new ArgumentOutOfRangeException(nameof(options), "AudioCodec must be Pcm16 or ImaAdpcm.");
        if (options.SecurityMode != SessionSecurityMode.HmacAuthOnly && options.SecurityMode != SessionSecurityMode.Aes256Gcm)
            throw new ArgumentOutOfRangeException(nameof(options), "SecurityMode must be HmacAuthOnly or Aes256Gcm.");
        if (_disposed)
            throw new ObjectDisposedException(nameof(NativeStreamHost));
        if (sessionKey.IsEmpty)
            throw new ArgumentException("Session key must not be empty.", nameof(sessionKey));

        var session = new HostSession(sessionId, options);
        lock (_sessionAdminGate)
        {
            HostSession? replaced;
            lock (_gate)
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(NativeStreamHost));
                _sessions.TryGetValue(sessionId, out replaced);
            }

            // Close and fully release a replaced session (including any input it owns) before the
            // new session is installed, so no in-flight Ch1 packet can outlive the old session.
            if (replaced is not null)
                ResetSessionInputs(replaced);

            lock (_gate)
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(NativeStreamHost));
                // Register the key and swap the session under the same lock so a packet arriving
                // concurrently can never reach the previous session with the new key.
                _transport.RegisterSession(sessionId, sessionKey, options.SecurityMode);
                _sessions[sessionId] = session;
            }
        }
    }

    public bool UnregisterSession(uint sessionId)
    {
        if (_disposed)
            return false;
        HostSession? removed = null;
        bool transportRemoved = false;
        lock (_sessionAdminGate)
        {
            lock (_gate)
            {
                // Remove the session and its transport key atomically: a concurrent register of the
                // same sessionId can never have its fresh key deleted by this unregister.
                if (_sessions.Remove(sessionId, out removed))
                    transportRemoved = _transport.UnregisterSession(sessionId);
            }
            if (removed is not null)
                ResetSessionInputs(removed);
        }
        return removed is not null || transportRemoved;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            return;
        _disposed = true;

        _leaseStop.Set();
        _captureCts.Cancel();

        // Stop and join the audio capture thread before the transport is torn down so a capture
        // callback can never race SendToSession on a disposed socket.
        IAudioCaptureSource? audioCapture = _audioCapture;
        if (audioCapture is not null)
        {
            try
            {
                audioCapture.AudioFrameCaptured = null;
            }
            catch
            {
                // Ignore detach failures during teardown.
            }
            try
            {
                audioCapture.Dispose();
            }
            catch
            {
                // Ignore audio capture teardown errors.
            }
        }

        Task? captureTask = _captureTask;
        if (captureTask is not null)
        {
            try
            {
                captureTask.Wait(3000);
            }
            catch
            {
                // Capture shutdown errors must not block release of injected input.
            }
        }

        Thread? leaseThread = _leaseThread;
        if (leaseThread is not null && leaseThread != Thread.CurrentThread)
        {
            try
            {
                leaseThread.Join(2000);
            }
            catch
            {
                // Ignore thread join failures during teardown.
            }
        }

        HostSession[] sessions;
        lock (_gate)
        {
            sessions = new HostSession[_sessions.Count];
            _sessions.Values.CopyTo(sessions, 0);
            _sessions.Clear();
        }
        for (int i = 0; i < sessions.Length; i++)
        {
            ResetSessionInputs(sessions[i]);
            _transport.UnregisterSession(sessions[i].SessionId);
        }
        lock (_gate)
        {
            _hasInputOwner = false;
            _inputOwnerSessionId = 0;
        }

        try
        {
            _injector.ReleaseAll();
        }
        catch
        {
            // Best effort release before closing resources.
        }

        try
        {
            _transport.Dispose();
        }
        catch
        {
            // Ignore socket teardown errors.
        }

        try
        {
            _capture.Dispose();
        }
        catch
        {
            // Ignore capture teardown errors.
        }

        try
        {
            _injector.Dispose();
        }
        catch
        {
            // Ignore injector teardown errors.
        }

        _leaseStop.Dispose();
        _captureCts.Dispose();
    }

    // ---------------------------------------------------------------------
    // Transport packet dispatch (receive thread)
    // ---------------------------------------------------------------------

    private void OnPacket(in PacketHeader header, ReadOnlySpan<byte> payload, IPAddress remoteAddress, int remotePort)
    {
        if (_disposed)
            return;
        switch (header.Channel)
        {
            case StreamChannel.Control:
                HandleControl(header.SessionId, payload);
                break;
            case StreamChannel.Input:
                HandleInputPacket(header.SessionId, payload);
                break;
            default:
                break;
        }
    }

    private HostSession? FindSession(uint sessionId)
    {
        lock (_gate)
        {
            _sessions.TryGetValue(sessionId, out HostSession? session);
            return session;
        }
    }

    // ---------------------------------------------------------------------
    // Ch0 Control
    // ---------------------------------------------------------------------

    private void HandleControl(uint sessionId, ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
            return;
        var type = (ControlMessageType)payload[0];
        switch (type)
        {
            case ControlMessageType.Hello:
                HandleHello(sessionId, payload);
                break;
            case ControlMessageType.Ping:
                HandlePing(sessionId, payload);
                break;
            case ControlMessageType.KeyframeRequest:
                HandleKeyframeRequest(sessionId, payload);
                break;
            case ControlMessageType.BitrateFeedback:
                HandleBitrateFeedback(sessionId, payload);
                break;
            default:
                break;
        }
    }

    private void HandleHello(uint sessionId, ReadOnlySpan<byte> payload)
    {
        if (!ControlCodec.TryDeserialize(payload, out ControlMessage? decoded) || decoded is not HelloMessage hello)
            return;
        HostSession? session = FindSession(sessionId);
        if (session is null)
            return;

        Interlocked.Increment(ref _hellosReceived);
        HelloAckStatus status = ValidateHello(hello);
        uint capabilities = ComputeCapabilities();
        uint width = (uint)Math.Clamp(_capture.Width, 0, ushort.MaxValue);
        uint height = (uint)Math.Clamp(_capture.Height, 0, ushort.MaxValue);
        uint fps = (uint)Math.Clamp(_capture.Fps, 0, byte.MaxValue);
        int kbps = Volatile.Read(ref _targetBitrateKbps);

        var ack = new HelloAckMessage
        {
            ProtocolVersion = ProtocolVersion,
            Capabilities = capabilities,
            Status = (byte)status,
            Width = (ushort)width,
            Height = (ushort)height,
            Fps = (byte)fps,
            TargetBitrateKbps = (uint)kbps,
        };
        Span<byte> ackBuffer = stackalloc byte[17];
        if (ControlCodec.TrySerialize(ack, ackBuffer, out int ackLength))
            _transport.SendToSession(sessionId, StreamChannel.Control, ackBuffer.Slice(0, ackLength));

        if (status != HelloAckStatus.Ok)
            return;

        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out HostSession? current) || !ReferenceEquals(current, session) || current.Closed)
                return;
            session.Active = true;
            session.AwaitingKeyframe = true;
            session.TargetBitrateKbps = kbps;
        }
        Interlocked.Increment(ref _hellosAccepted);

        _capture.RequestKeyframe();
        SendCachedCursorToSession(sessionId);
    }

    private static HelloAckStatus ValidateHello(HelloMessage hello)
    {
        if (hello.ProtocolVersion != ProtocolVersion)
            return HelloAckStatus.UnsupportedProtocolVersion;
        if (hello.Fps > MaxHelloFps)
            return HelloAckStatus.InvalidParameters;
        if (hello.Width > MaxHelloDimension || hello.Height > MaxHelloDimension)
            return HelloAckStatus.InvalidParameters;
        if (hello.TargetBitrateKbps > MaxHelloBitrateKbps)
            return HelloAckStatus.InvalidParameters;
        return HelloAckStatus.Ok;
    }

    private uint ComputeCapabilities()
    {
        NativeHostCapabilities caps =
            NativeHostCapabilities.CursorShape |
            NativeHostCapabilities.CursorPosition |
            NativeHostCapabilities.InputKeyboardScanCode |
            NativeHostCapabilities.InputMouseAbsolute |
            NativeHostCapabilities.InputMouseRelative |
            NativeHostCapabilities.InputMouseButtons |
            NativeHostCapabilities.InputMouseWheel |
            NativeHostCapabilities.InputLeaseAllRelease |
            NativeHostCapabilities.ControlFragmentation |
            NativeHostCapabilities.VideoFecXor;

        if (_audioCapture is not null)
        {
            // Advertise only the single audio codec the attached capture source actually emits.
            if (_audioCapture.Codec == AudioCodec.ImaAdpcm)
                caps |= NativeHostCapabilities.AudioImaAdpcm;
            else
                caps |= NativeHostCapabilities.AudioPcm16;
        }

        if (_capture.ActualCodec == VideoCodecKind.Hevc)
            caps |= NativeHostCapabilities.CodecHevc;
        else
            caps |= NativeHostCapabilities.CodecH264;
        if (_capture.IsHardware)
            caps |= NativeHostCapabilities.HardwareEncode;
        if (_capture.UsesGpuSurface)
            caps |= NativeHostCapabilities.GpuSurfaceZeroCopy;
        return (uint)caps;
    }

    private void HandlePing(uint sessionId, ReadOnlySpan<byte> payload)
    {
        if (payload.Length != 9)
            return;
        ulong clientTimestampUs = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(1, 8));
        Span<byte> pong = stackalloc byte[17];
        pong[0] = (byte)ControlMessageType.Pong;
        BinaryPrimitives.WriteUInt64LittleEndian(pong.Slice(1, 8), clientTimestampUs);
        BinaryPrimitives.WriteUInt64LittleEndian(pong.Slice(9, 8), GetServerTimestampUs());
        Interlocked.Increment(ref _pingsReceived);
        if (_transport.SendToSession(sessionId, StreamChannel.Control, pong))
            Interlocked.Increment(ref _pongsSent);
    }

    private void HandleKeyframeRequest(uint sessionId, ReadOnlySpan<byte> payload)
    {
        if (payload.Length != 2)
            return;
        HostSession? session = FindSession(sessionId);
        if (session is null || !session.Active || !session.Options.AllowKeyframeRequests)
            return;
        _capture.RequestKeyframe();
        Interlocked.Increment(ref _keyframeRequests);
        Volatile.Write(ref _lastKeyframeRequestReason, payload[1]);
    }

    private void HandleBitrateFeedback(uint sessionId, ReadOnlySpan<byte> payload)
    {
        if (payload.Length != 11)
            return;
        uint requestedKbps = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(1, 4));
        ushort loss = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(5, 2));
        if (loss > BitrateFeedbackMessage.MaxLossPerMyriad)
            return;
        HostSession? session = FindSession(sessionId);
        if (session is null || !session.Active || !session.Options.AllowBitrateControl)
            return;

        int clampedKbps = (int)Math.Clamp((long)requestedKbps, MinBitrateKbps, MaxBitrateKbps);
        // Never touch the hardware encoder from the UDP receive thread: record the target and
        // let the capture/encode loop apply it at the start of its next iteration.
        Interlocked.Exchange(ref _pendingBitrateBps, clampedKbps * 1000);
        session.TargetBitrateKbps = clampedKbps;
        Volatile.Write(ref _lastBitrateRequestKbps, clampedKbps);
        Interlocked.Increment(ref _bitrateFeedbacks);
    }

    private void ApplyPendingBitrateFromCaptureLoop()
    {
        int pending = Interlocked.Exchange(ref _pendingBitrateBps, 0);
        if (pending == 0 || _disposed)
            return;
        bool applied;
        try
        {
            applied = _capture.TrySetBitrate(pending);
        }
        catch
        {
            applied = false;
        }
        int kbps = pending / 1000;
        if (applied)
            Volatile.Write(ref _targetBitrateKbps, kbps);
        Volatile.Write(ref _lastBitrateApplied, applied ? 1 : 0);
        Interlocked.Increment(ref _bitrateApplications);
    }

    private void SendCachedCursorToSession(uint sessionId)
    {
        CursorPosMessage? position;
        CursorShapeMessage? shape;
        lock (_cursorGate)
        {
            position = _lastCursorPosition;
            shape = _lastCursorShape;
        }
        if (position is not null)
        {
            Span<byte> buffer = stackalloc byte[10];
            if (ControlCodec.TrySerialize(position, buffer, out int len))
                _transport.SendToSession(sessionId, StreamChannel.Control, buffer.Slice(0, len));
        }
        if (shape is not null)
            SendCursorShapeCore(shape, sessionId);
    }

    // ---------------------------------------------------------------------
    // Ch0 Cursor updates
    // ---------------------------------------------------------------------

    private void OnCursorPosition(CursorPosMessage message)
    {
        if (message is null || _disposed)
            return;
        lock (_cursorGate)
        {
            _lastCursorPosition = message;
        }
        Interlocked.Increment(ref _cursorPositionsReceived);
        Span<byte> buffer = stackalloc byte[10];
        if (ControlCodec.TrySerialize(message, buffer, out int len))
            BroadcastToActive(StreamChannel.Control, buffer.Slice(0, len), isVideoFrame: false, isKeyFrame: false);
    }

    private void OnCursorShape(CursorShapeMessage message)
    {
        if (message is null || _disposed)
            return;
        lock (_cursorGate)
        {
            _lastCursorShape = message;
        }
        Interlocked.Increment(ref _cursorShapesReceived);
        SendCursorShapeCore(message, sessionFilter: null);
    }

    private void SendCursorShapeCore(CursorShapeMessage shape, uint? sessionFilter)
    {
        if (!ControlFragmentation.RequiresFragmentation(shape))
        {
            Span<byte> buffer = stackalloc byte[PacketCodec.MaxPayloadLength];
            if (ControlCodec.TrySerialize(shape, buffer, out int len))
                SendControl(buffer.Slice(0, len), sessionFilter);
            return;
        }

        uint messageId = unchecked((uint)Interlocked.Increment(ref _nextFragmentMessageId));
        ControlFragmentation.Fragment(shape, messageId, fragment =>
        {
            Span<byte> buffer = stackalloc byte[PacketCodec.MaxPayloadLength];
            if (ControlCodec.TrySerialize(fragment, buffer, out int len))
                SendControl(buffer.Slice(0, len), sessionFilter);
        });
    }

    private void SendControl(ReadOnlySpan<byte> payload, uint? sessionFilter)
    {
        if (sessionFilter is uint sessionId)
        {
            _transport.SendToSession(sessionId, StreamChannel.Control, payload);
            return;
        }
        BroadcastToActive(StreamChannel.Control, payload, isVideoFrame: false, isKeyFrame: false);
    }

    // ---------------------------------------------------------------------
    // Ch2 Video
    // ---------------------------------------------------------------------

    private void OnFrameEncoded(ReadOnlySpan<byte> annexBData, bool isKeyFrame, bool isHevc, uint timestampUs, double encodeLatencyMs)
    {
        if (_disposed)
            return;
        long counter = Interlocked.Increment(ref _frameCounter);
        uint frameId = unchecked((uint)counter);
        if (frameId == 0)
        {
            counter = Interlocked.Increment(ref _frameCounter);
            frameId = unchecked((uint)counter);
        }
        Interlocked.Increment(ref _framesEncoded);

        _frameEncodedObserver?.Invoke(annexBData, isKeyFrame, isHevc, timestampUs, frameId, encodeLatencyMs);

        bool hasActive = false;
        lock (_gate)
        {
            foreach (HostSession session in _sessions.Values)
            {
                if (session.Active)
                {
                    hasActive = true;
                    break;
                }
            }
        }
        if (!hasActive)
            return;

        VideoFrameFlags flags = isKeyFrame ? VideoFrameFlags.KeyFrame : VideoFrameFlags.None;
        if (isHevc)
            flags |= VideoFrameFlags.Hevc;
        if (isKeyFrame)
            BeginKeyFrameBroadcast();
        _packetizer.EmitShards(frameId, flags, timestampUs, annexBData, _shardSink);
        if (isKeyFrame)
            CompleteKeyFrameBroadcast();
    }

    private void BeginKeyFrameBroadcast()
    {
        lock (_gate)
        {
            foreach (HostSession session in _sessions.Values)
            {
                session.KeyFrameSeen = false;
                session.KeyFrameShardFailed = false;
            }
        }
    }

    private void CompleteKeyFrameBroadcast()
    {
        lock (_gate)
        {
            foreach (HostSession session in _sessions.Values)
            {
                // Only stop gating P-frames for sessions that received the complete keyframe
                // (every shard sent successfully), never in the middle of a keyframe.
                if (session.Active && session.KeyFrameSeen && !session.KeyFrameShardFailed)
                    session.AwaitingKeyframe = false;
            }
        }
    }

    private void EmitVideoShard(in VideoShardHeader header, ReadOnlySpan<byte> shardData)
    {
        Span<byte> payload = stackalloc byte[PacketCodec.MaxPayloadLength];
        int length = VideoShardCodec.WritePacketPayload(payload, in header, shardData);
        bool keyFrame = header.IsKeyFrame;
        int sent = BroadcastToActive(StreamChannel.Video, payload.Slice(0, length), isVideoFrame: true, isKeyFrame: keyFrame);
        Interlocked.Increment(ref _videoShardsEmitted);
        if (sent > 0)
            Interlocked.Add(ref _videoShardsSent, sent);
    }

    private int BroadcastToActive(StreamChannel channel, ReadOnlySpan<byte> payload, bool isVideoFrame, bool isKeyFrame)
    {
        List<HostSession> targets = t_broadcastTargets ??= new List<HostSession>(4);
        targets.Clear();
        lock (_gate)
        {
            if (_disposed)
                return 0;
            foreach (HostSession session in _sessions.Values)
            {
                if (!session.Active)
                    continue;
                if (isVideoFrame && session.AwaitingKeyframe && !isKeyFrame)
                    continue;
                targets.Add(session);
            }
        }

        // Send outside _gate so a slow UDP send can never stall hello/hello-ack, lease checks or
        // Ch1 input ownership bookkeeping.
        int sent = 0;
        for (int i = 0; i < targets.Count; i++)
        {
            HostSession session = targets[i];
            bool ok = _transport.SendToSession(session.SessionId, channel, payload);
            if (ok)
            {
                sent++;
                if (isVideoFrame && isKeyFrame)
                    session.KeyFrameSeen = true;
            }
            else if (isVideoFrame && isKeyFrame)
            {
                session.KeyFrameShardFailed = true;
            }
        }
        targets.Clear();
        return sent;
    }

    // ---------------------------------------------------------------------
    // Ch3 Audio (capture thread -> stackalloc AudioPacketCodec -> active sessions)
    // ---------------------------------------------------------------------

    private void OnAudioFrameCaptured(ReadOnlySpan<byte> payload, AudioCodec codec, uint sampleRate, byte channels, byte frameDurationMs)
    {
        if (_disposed)
            return;
        try
        {
            Interlocked.Increment(ref _audioFramesCaptured);
            if (payload.Length > MaxAudioCapturePayloadBytes || !AudioPacketCodec.AreValidFields(codec, sampleRate, channels, frameDurationMs))
            {
                Interlocked.Increment(ref _audioFramesDropped);
                return;
            }

            long counter = Interlocked.Increment(ref _audioFrameCounter);
            uint audioSeq = unchecked((uint)counter);
            Span<byte> wire = stackalloc byte[PacketCodec.MaxEncryptedPayloadLength];
            if (!AudioPacketCodec.TryWrite(wire, audioSeq, codec, sampleRate, channels, frameDurationMs, payload, out int length))
            {
                Interlocked.Increment(ref _audioFramesDropped);
                return;
            }
            Volatile.Write(ref _lastAudioSequence, audioSeq);
            Volatile.Write(ref _audioCodecValue, (int)codec);

            int sent;
            try
            {
                sent = BroadcastAudio(wire.Slice(0, length), codec);
            }
            catch
            {
                // A broadcast failure (e.g. a transient socket/auth error) must never escape into
                // the WASAPI capture loop and abort audio capture.
                Interlocked.Increment(ref _audioFramesDropped);
                return;
            }
            if (sent > 0)
                Interlocked.Add(ref _audioFramesSent, sent);
        }
        catch
        {
            // Defensive outer guard: no audio-processing fault may terminate the capture thread.
            Interlocked.Increment(ref _audioFramesDropped);
        }
    }

    private int BroadcastAudio(ReadOnlySpan<byte> payload, AudioCodec codec)
    {
        List<HostSession> targets = t_audioTargets ??= new List<HostSession>(4);
        targets.Clear();
        lock (_gate)
        {
            if (_disposed)
                return 0;
            foreach (HostSession session in _sessions.Values)
            {
                // Only sessions whose negotiated audio capability matches the advertised/captured
                // codec receive this Ch3 frame.
                if (session.Active && session.Options.AllowAudio && session.Options.AudioCodec == codec)
                    targets.Add(session);
            }
        }

        // Never hold _gate while calling SendToSession: Ch3 sends must not stall hello/lease/Ch1/Ch2.
        int sent = 0;
        for (int i = 0; i < targets.Count; i++)
        {
            HostSession session = targets[i];
            if (_transport.SendToSession(session.SessionId, StreamChannel.Audio, payload))
                sent++;
        }
        targets.Clear();
        return sent;
    }

    // ---------------------------------------------------------------------
    // Ch1 Input (receive-thread direct injection + lease timer)
    // ---------------------------------------------------------------------

    private void HandleInputPacket(uint sessionId, ReadOnlySpan<byte> payload)
    {
        HostSession? session = FindSession(sessionId);
        if (session is null || !session.Active || !session.Options.AllowInput)
        {
            Interlocked.Increment(ref _inputPacketsRejected);
            return;
        }

        long nowMs = NowMs();
        lock (session.InputGate)
        {
            // Must be re-checked under the session input lock: an unregister/replace could have
            // closed this session after the lock-free lookup above.
            if (session.Closed || !session.Active || _disposed)
            {
                Interlocked.Increment(ref _inputPacketsRejected);
                return;
            }

            bool claimedOwnership = false;
            lock (_gate)
            {
                if (_disposed || session.Closed)
                {
                    Interlocked.Increment(ref _inputPacketsRejected);
                    return;
                }
                if (!_hasInputOwner)
                {
                    _hasInputOwner = true;
                    _inputOwnerSessionId = session.SessionId;
                    claimedOwnership = true;
                }
                else if (_inputOwnerSessionId != session.SessionId)
                {
                    // Another active session owns the single input channel; never let a second
                    // session's packets overwrite its reconciler state or injector held state.
                    Interlocked.Increment(ref _inputPacketsRejected);
                    return;
                }
            }

            session.PendingEvents.Clear();
            if (!session.Reconciler.ProcessPacket(payload, nowMs))
            {
                if (claimedOwnership)
                    ClearInputOwnership(session.SessionId);
                Interlocked.Increment(ref _inputPacketsRejected);
                return;
            }
            Interlocked.Increment(ref _inputPacketsAccepted);
            if (session.PendingEvents.Count == 0)
                return;

            int count = session.PendingEvents.Count;
            bool ok = _injector.Inject(CollectionsMarshal.AsSpan(session.PendingEvents));
            session.PendingEvents.Clear();
            if (ok)
                Interlocked.Add(ref _inputEventsInjected, count);
            else
                Interlocked.Increment(ref _injectorFailures);
        }
    }

    private void ClearInputOwnership(uint sessionId)
    {
        lock (_gate)
        {
            if (_hasInputOwner && _inputOwnerSessionId == sessionId)
            {
                _hasInputOwner = false;
                _inputOwnerSessionId = 0;
            }
        }
    }

    private void LeaseLoop()
    {
        int interval = _options.LeaseCheckIntervalMs;
        while (!_disposed)
        {
            try
            {
                if (_leaseStop.Wait(interval))
                    break;
                CheckLeaseTimeouts();
            }
            catch
            {
                // A timer tick must never terminate the lease watchdog thread.
            }
        }
    }

    private void CheckLeaseTimeouts()
    {
        long nowMs = NowMs();
        int count = 0;
        lock (_gate)
        {
            if (_disposed)
                return;
            if (_leaseScratch.Length < _sessions.Count)
                _leaseScratch = new HostSession[_sessions.Count];
            foreach (HostSession session in _sessions.Values)
                _leaseScratch[count++] = session;
        }
        // Never hold _gate while taking a session's InputGate or calling the injector.
        for (int i = 0; i < count; i++)
        {
            HostSession session = _leaseScratch[i];
            _leaseScratch[i] = null!;
            if (session.Active)
                CheckSessionLease(session, nowMs);
        }
    }

    private void CheckSessionLease(HostSession session, long nowMs)
    {
        lock (session.InputGate)
        {
            if (session.Closed || !session.Active || _disposed)
                return;
            if (!session.Reconciler.IsLeaseExpired(nowMs))
                return;

            bool isOwner;
            lock (_gate)
                isOwner = _hasInputOwner && _inputOwnerSessionId == session.SessionId;
            if (!isOwner)
                return;

            try
            {
                session.PendingEvents.Clear();
                int heldKeysBefore = session.Reconciler.HeldKeyCount;
                byte heldMouseBefore = session.Reconciler.HeldMouseButtons;
                bool released = session.Reconciler.CheckLeaseTimeout(nowMs);
                int dispatched = session.PendingEvents.Count;
                if (dispatched > 0)
                {
                    bool ok = _injector.Inject(CollectionsMarshal.AsSpan(session.PendingEvents));
                    session.PendingEvents.Clear();
                    if (ok)
                        Interlocked.Add(ref _inputEventsInjected, dispatched);
                    else
                        Interlocked.Increment(ref _injectorFailures);
                }
                if (released)
                    Interlocked.Increment(ref _leaseReleases);
                // Only the current input owner may release the injector, and only when its own
                // reconciler actually held keys/buttons (or the lease just released them).
                if (heldKeysBefore > 0 || heldMouseBefore != 0 || released)
                {
                    _injector.ReleaseAll();
                    if (released)
                        Interlocked.Increment(ref _leaseAllReleases);
                }
            }
            finally
            {
                // Release ownership only after the injector is clean, so another session cannot
                // claim ownership and inject while this release is still in flight.
                ClearInputOwnership(session.SessionId);
            }
        }
    }

    private void ResetSessionInputs(HostSession session)
    {
        try
        {
            lock (session.InputGate)
            {
                session.Closed = true;
                session.Active = false;
                bool wasOwner;
                lock (_gate)
                    wasOwner = _hasInputOwner && _inputOwnerSessionId == session.SessionId;

                try
                {
                    session.PendingEvents.Clear();
                    session.Reconciler.Reset();
                    if (!wasOwner)
                    {
                        session.PendingEvents.Clear();
                        return;
                    }

                    try
                    {
                        int count = session.PendingEvents.Count;
                        if (count > 0)
                        {
                            bool ok = _injector.Inject(CollectionsMarshal.AsSpan(session.PendingEvents));
                            if (ok)
                                Interlocked.Add(ref _inputEventsInjected, count);
                        }
                    }
                    finally
                    {
                        session.PendingEvents.Clear();
                        try
                        {
                            // A non-owner closing must never release another session's held input.
                            _injector.ReleaseAll();
                        }
                        finally
                        {
                            ClearInputOwnership(session.SessionId);
                        }
                    }
                }
                catch
                {
                    // Teardown must continue even if an injector throws; ownership was cleared above.
                }
            }
        }
        catch
        {
            // Teardown must continue even if an injector throws.
        }
    }

    // ---------------------------------------------------------------------
    // Clock helpers
    // ---------------------------------------------------------------------

    private long NowMs()
    {
        long delta = Stopwatch.GetTimestamp() - _originTicks;
        if (delta <= 0)
            return 0;
        long frequency = Stopwatch.Frequency;
        return (delta / frequency) * 1000L + ((delta % frequency) * 1000L) / frequency;
    }

    private ulong GetServerTimestampUs()
    {
        long delta = Stopwatch.GetTimestamp() - _originTicks;
        if (delta <= 0)
            return 0;
        long frequency = Stopwatch.Frequency;
        long micros = (delta / frequency) * 1_000_000L + ((delta % frequency) * 1_000_000L) / frequency;
        return unchecked((ulong)micros);
    }
}
