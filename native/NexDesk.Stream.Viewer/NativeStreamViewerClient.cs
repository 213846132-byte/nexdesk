using System;
using System.Diagnostics;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NexDesk.Stream.Core;

namespace NexDesk.Stream.Viewer;

/// <summary>
/// Receives one complete Annex-B video access unit. The span aliases the reassembler's pooled
/// buffer and is only valid for the duration of the callback, which runs synchronously on the
/// transport receive thread right after reassembly completes (no extra queue).
/// </summary>
public delegate void ViewerVideoFrameHandler(ReadOnlySpan<byte> annexBData, bool isKeyFrame, bool isHevc, uint timestampUs, uint frameId);

/// <summary>
/// Receives one decoded Ch3 audio frame as interleaved signed 16-bit little-endian PCM. The span
/// aliases a reusable decode buffer owned by the client and is only valid for the duration of the
/// callback, which runs synchronously on the transport receive thread.
/// </summary>
public delegate void ViewerAudioFrameHandler(ReadOnlySpan<byte> pcm16Bytes, uint sampleRate, byte channels, uint audioSeq);

/// <summary>Tuning for <see cref="NativeStreamViewerClient"/>.</summary>
public sealed class ViewerClientOptions
{
    public ushort Width { get; init; } = 1920;
    public ushort Height { get; init; } = 1080;
    public byte Fps { get; init; } = 60;
    public uint TargetBitrateKbps { get; init; } = 8000;
    public uint Capabilities { get; init; }

    /// <summary>Process incoming Ch3 audio frames (default true; false discards Ch3 at the transport).</summary>
    public bool AudioEnabled { get; init; } = true;

    /// <summary>Interval between Hello retries while waiting for HelloAck.</summary>
    public int HelloIntervalMs { get; init; } = 200;

    /// <summary>Total time budget for the Hello/HelloAck handshake before ConnectAsync times out.</summary>
    public int HelloTimeoutMs { get; init; } = 5000;

    /// <summary>Ch0 Ping period used for RTT probing (default 1 second).</summary>
    public int PingIntervalMs { get; init; } = 1000;

    /// <summary>Minimum spacing between automatic KeyframeRequest messages triggered by frame loss.</summary>
    public int KeyframeRequestMinIntervalMs { get; init; } = 250;

    /// <summary>Reassembler max age for incomplete frames (ms).</summary>
    public double FrameMaxAgeMs { get; init; } = 25.0;

    /// <summary>
    /// Payload security mode (default <see cref="SessionSecurityMode.HmacAuthOnly"/> for backward
    /// compatibility; <see cref="SessionSecurityMode.Aes256Gcm"/> encrypts every packet payload).
    /// </summary>
    public SessionSecurityMode SecurityMode { get; init; } = SessionSecurityMode.HmacAuthOnly;

    /// <summary>Enable the M3 adaptive bitrate controller and automatic Ch0 BitrateFeedback (default true).</summary>
    public bool EnableAbr { get; init; } = true;

    /// <summary>ABR minimum target bitrate floor in kbps (default 1000).</summary>
    public int MinBitrateKbps { get; init; } = AdaptiveBitrateOptions.DefaultMinBitrateKbps;

    /// <summary>ABR maximum target bitrate ceiling in kbps (default 20000).</summary>
    public int MaxBitrateKbps { get; init; } = AdaptiveBitrateOptions.DefaultMaxBitrateKbps;

    /// <summary>Periodic ABR sampling period in ms (default 250 ms).</summary>
    public int AbrIntervalMs { get; init; } = 250;
}

/// <summary>
/// Native UDP viewer session: wraps UdpStreamTransport.CreateClient, VideoFrameReassembler and
/// ControlReassembler. Provides Hello retry handshake, 1 Hz Ping/Pong smoothed RTT, synchronous
/// video frame delivery, throttled KeyframeRequest on loss, cursor position/shape callbacks (with
/// control fragment reassembly), input packet sending (Ch1) and bitrate feedback (Ch0).
/// </summary>
public sealed class NativeStreamViewerClient : IDisposable
{
    public const ushort ProtocolVersion = 1;

    private readonly ViewerClientOptions _options;
    private readonly UdpStreamTransport _transport;
    private readonly VideoFrameReassembler _reassembler;
    private readonly ControlReassembler _controls;
    private readonly AudioJitterBuffer _audioJitter = new AudioJitterBuffer();
    private readonly bool _audioEnabled;
    private readonly long _originTicks;
    private readonly object _statsGate = new();
    private readonly CancellationTokenSource _lifetimeCts = new();

    private TaskCompletionSource<bool>? _ackTcs;
    private CancellationTokenSource? _pingCts;
    private Task? _pingTask;
    private int _connected;
    private int _disposed;
    private volatile bool _disposedFlag;

    // Handshake results.
    private uint _hostCapabilities;
    private ushort _negotiatedWidth;
    private ushort _negotiatedHeight;
    private byte _negotiatedFps;
    private uint _negotiatedBitrateKbps;
    private ushort _protocolVersion;

    // Control / RTT telemetry.
    private long _smoothedRttUs;
    private long _lastRttUs;
    private long _pongsReceived;
    private long _pingsSent;
    private long _lastPingSentUs;
    private long _keyframeRequests;
    private long _throttledKeyframeRequests;
    private long _lastKeyframeRequestTicks;
    private long _bitrateFeedbacks;
    private long _inputPacketsSent;
    private long _fragmentMessages;
    private long _cursorPositions;
    private long _cursorShapes;
    private long _rejectedControl;
    private long _rejectedVideoShards;

    // Video pipeline telemetry.
    private long _completedFrames;
    private long _droppedFrames;
    private double _fps;
    private long _fpsWindowStartTicks;
    private int _fpsWindowFrames;
    private string _codec = "h264";
    private string _decoderName = string.Empty;
    private bool _usesGpuSurface;
    private double _decodeLatencyMs;
    private double _renderLatencyMs;
    private int _videoWidth;
    private int _videoHeight;
    private long _skippedNonKeyFrames;

    // Ch3 Audio pipeline telemetry / state (receive thread owns jitter/decode scratch).
    private byte[] _audioDecodeScratch = Array.Empty<byte>();
    private bool _audioStarted;
    private long _audioPacketsReceived;
    private long _audioRejectedPackets;
    private long _audioFramesDelivered;
    private long _audioDecodeErrors;
    private long _audioCallbackErrors;
    private long _audioUnderruns;
    private long _audioPcmBytesDelivered;
    private int _lastAudioCodecValue = -1;
    private uint _lastAudioSeq;
    private uint _lastAudioSampleRate;
    private byte _lastAudioChannels;
    private byte _lastAudioFrameDurationMs;
    private int _lastAudioWirePayloadBytes;

    // WP-07: ABR controller state (guarded by _abrGate) and cached telemetry for lock-free HUD reads.
    private readonly object _abrGate = new object();
    private AdaptiveBitrateController? _abr;
    private Task? _abrTask;
    private int _abrLoopStarted;
    private int _currentTargetBitrateKbps;
    private int _estimatedLossPerMyriad;
    private long _totalVideoShards;

    public NativeStreamViewerClient(IPEndPoint remoteEndPoint, uint sessionId, ReadOnlySpan<byte> sessionKey, ViewerClientOptions? options = null)
    {
        if (remoteEndPoint is null)
            throw new ArgumentNullException(nameof(remoteEndPoint));
        _options = options ?? new ViewerClientOptions();
        ValidateOptions(_options);
        _audioEnabled = _options.AudioEnabled;
        _originTicks = Stopwatch.GetTimestamp();
        Volatile.Write(ref _currentTargetBitrateKbps, (int)Math.Min(_options.TargetBitrateKbps, int.MaxValue));

        _reassembler = new VideoFrameReassembler(VideoFrameReassembler.DefaultMaxActiveFrames, _options.FrameMaxAgeMs, VideoShardCodec.MaxFrameBytes);
        _reassembler.OnFrameCompleted = HandleFrameCompleted;
        _reassembler.OnFrameDropped = HandleFrameDropped;
        _controls = new ControlReassembler(maxInFlight: 8, maxAgeMs: 5000.0);
        _transport = UdpStreamTransport.CreateClient(remoteEndPoint, sessionId, sessionKey, _options.SecurityMode);
        _transport.PacketHandler = OnPacket;
        RemoteEndPoint = remoteEndPoint;
    }

    private static void ValidateOptions(ViewerClientOptions options)
    {
        if (options.Width > 16384 || options.Height > 16384)
            throw new ArgumentOutOfRangeException(nameof(options), "Hello dimensions must not exceed 16384.");
        if (options.Fps > 240)
            throw new ArgumentOutOfRangeException(nameof(options), "Fps must be in [1, 240].");
        if (options.TargetBitrateKbps > 1_000_000)
            throw new ArgumentOutOfRangeException(nameof(options), "TargetBitrateKbps must not exceed 1000000.");
        if (options.HelloIntervalMs < 1 || options.HelloTimeoutMs < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "Hello timing values must be positive.");
        if (options.PingIntervalMs < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "PingIntervalMs must be positive.");
        if (options.KeyframeRequestMinIntervalMs < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "KeyframeRequestMinIntervalMs must not be negative.");
        if (double.IsNaN(options.FrameMaxAgeMs) || options.FrameMaxAgeMs <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "FrameMaxAgeMs must be positive.");
        if (options.SecurityMode != SessionSecurityMode.HmacAuthOnly && options.SecurityMode != SessionSecurityMode.Aes256Gcm)
            throw new ArgumentOutOfRangeException(nameof(options), "SecurityMode must be HmacAuthOnly or Aes256Gcm.");
        if (options.MinBitrateKbps < 1 || options.MaxBitrateKbps < options.MinBitrateKbps || options.MaxBitrateKbps > 100000)
            throw new ArgumentOutOfRangeException(nameof(options), "ABR bitrate bounds must satisfy 1 <= MinBitrateKbps <= MaxBitrateKbps <= 100000.");
        if (options.AbrIntervalMs < 20)
            throw new ArgumentOutOfRangeException(nameof(options), "AbrIntervalMs must be at least 20 ms.");
    }

    public IPEndPoint RemoteEndPoint { get; }
    public int LocalPort => _transport.LocalPort;

    /// <summary>Invoked synchronously on the receive thread for each reassembled Annex-B frame.</summary>
    public ViewerVideoFrameHandler? OnVideoFrame { get; set; }

    /// <summary>Invoked when a video frame is abandoned (frameId, needsKeyframe).</summary>
    public Action<uint, bool>? OnFrameDropped { get; set; }

    /// <summary>Invoked on the receive thread for each CursorPos control message.</summary>
    public Action<CursorPosMessage>? OnCursorPosition { get; set; }

    /// <summary>Invoked on the receive thread for each (possibly fragmented and reassembled) CursorShape message.</summary>
    public Action<CursorShapeMessage>? OnCursorShape { get; set; }

    /// <summary>
    /// Invoked synchronously on the receive thread for each decoded PCM16 audio frame in sequence
    /// order (Pcm16 passes through untouched, ImaAdpcm is decoded zero-allocation first).
    /// </summary>
    public ViewerAudioFrameHandler? OnAudioFrame { get; set; }

    public bool IsDisposed => _disposedFlag;
    public bool Connected => !_disposedFlag && Volatile.Read(ref _connected) != 0;
    public uint HostCapabilities => _hostCapabilities;
    public bool HostSupportsH264 => (_hostCapabilities & (1u << 0)) != 0;
    public bool HostSupportsHevc => (_hostCapabilities & (1u << 1)) != 0;
    public bool HostUsesHardwareEncode => (_hostCapabilities & (1u << 2)) != 0;
    public bool HostUsesGpuSurface => (_hostCapabilities & (1u << 3)) != 0;
    public bool HostSupportsAudioPcm16 => (_hostCapabilities & AudioCapabilities.Pcm16) != 0;
    public bool HostSupportsAudioImaAdpcm => (_hostCapabilities & AudioCapabilities.ImaAdpcm) != 0;
    public int NegotiatedWidth => _negotiatedWidth;
    public int NegotiatedHeight => _negotiatedHeight;
    public int NegotiatedFps => _negotiatedFps;
    public uint NegotiatedBitrateKbps => _negotiatedBitrateKbps;
    public ushort NegotiatedProtocolVersion => _protocolVersion;

    /// <summary>Negotiated payload security mode (client side mirrors <see cref="ViewerClientOptions.SecurityMode"/>).</summary>
    public SessionSecurityMode SecurityMode => _options.SecurityMode;

    /// <summary>True when the session payload is AES-256-GCM encrypted (lock indicator).</summary>
    public bool IsEncrypted => _options.SecurityMode == SessionSecurityMode.Aes256Gcm;

    /// <summary>True when the M3 ABR controller is enabled for this viewer.</summary>
    public bool AbrEnabled => _options.EnableAbr;

    /// <summary>Current ABR target bitrate in kbps (negotiated bitrate when ABR is disabled).</summary>
    public int CurrentTargetBitrateKbps => Volatile.Read(ref _currentTargetBitrateKbps);

    /// <summary>Estimated recent loss rate in per-myriad units (0..10000).</summary>
    public int EstimatedLossPerMyriad => Volatile.Read(ref _estimatedLossPerMyriad);

    public double RttMs
    {
        get { lock (_statsGate) return _smoothedRttUs / 1000.0; }
    }

    public long RttUs
    {
        get { lock (_statsGate) return _smoothedRttUs; }
    }

    public long LastRttUs
    {
        get { lock (_statsGate) return _lastRttUs; }
    }

    public long PongsReceived => Interlocked.Read(ref _pongsReceived);
    public long PingsSent => Interlocked.Read(ref _pingsSent);
    public long CompletedFrames => Interlocked.Read(ref _completedFrames);
    public long DroppedFrames => Interlocked.Read(ref _droppedFrames);
    public long RecoveredShards => _reassembler.RecoveredShards;
    public long KeyframeRequests => Interlocked.Read(ref _keyframeRequests);
    public long ThrottledKeyframeRequests => Interlocked.Read(ref _throttledKeyframeRequests);
    public long BitrateFeedbackSent => Interlocked.Read(ref _bitrateFeedbacks);
    public long InputPacketsSent => Interlocked.Read(ref _inputPacketsSent);
    public long FragmentMessagesReceived => Interlocked.Read(ref _fragmentMessages);
    public long CursorPositionsReceived => Interlocked.Read(ref _cursorPositions);
    public long CursorShapesReceived => Interlocked.Read(ref _cursorShapes);
    public long RejectedControlMessages => Interlocked.Read(ref _rejectedControl);
    public long RejectedVideoShards => Interlocked.Read(ref _rejectedVideoShards);
    public string DetectedCodec { get { lock (_statsGate) return _codec; } }

    // Ch3 audio telemetry (all counters are lock-free snapshots; WP-07 can consume them directly).
    public bool AudioEnabled => _audioEnabled;
    public long AudioPacketsReceived => Interlocked.Read(ref _audioPacketsReceived);
    public long AudioRejectedPackets => Interlocked.Read(ref _audioRejectedPackets);
    public long AudioFramesDelivered => Interlocked.Read(ref _audioFramesDelivered);
    public long AudioDecodeErrors => Interlocked.Read(ref _audioDecodeErrors);
    public long AudioCallbackErrors => Interlocked.Read(ref _audioCallbackErrors);
    public long AudioUnderruns => Interlocked.Read(ref _audioUnderruns);
    public long AudioPcmBytesDelivered => Interlocked.Read(ref _audioPcmBytesDelivered);
    public uint LastAudioSequence => Volatile.Read(ref _lastAudioSeq);
    public uint LastAudioSampleRate => Volatile.Read(ref _lastAudioSampleRate);
    public byte LastAudioChannels => _lastAudioChannels;
    public byte LastAudioFrameDurationMs => _lastAudioFrameDurationMs;
    public int LastAudioWirePayloadBytes => Volatile.Read(ref _lastAudioWirePayloadBytes);
    public AudioCodec? LastAudioCodec
    {
        get
        {
            int value = Volatile.Read(ref _lastAudioCodecValue);
            return value < 0 ? null : (AudioCodec)value;
        }
    }

    /// <summary>Frames dropped because they arrived after playback already skipped past them.</summary>
    public long AudioLateDropped => _audioJitter.LateDropped;

    /// <summary>Frames dropped (oldest first) when the 1-4 frame jitter window overflowed.</summary>
    public long AudioOverflowDropped => _audioJitter.OverflowDropped;

    /// <summary>Duplicate sequence frames discarded by the jitter buffer.</summary>
    public long AudioDuplicateDropped => _audioJitter.DuplicateDropped;

    public int AudioJitterBufferCount => _audioJitter.Count;
    public int AudioJitterTargetFrames => _audioJitter.TargetFrames;
    public int AudioJitterMaxFrames => _audioJitter.MaxBufferedFrames;

    // ---------------------------------------------------------------------
    // Handshake and ping loop
    // ---------------------------------------------------------------------

    /// <summary>
    /// Sends Hello until a status-0 HelloAck arrives or the timeout/cancellation fires. Records the
    /// host resolution, fps, bitrate and codec capability bits, then starts the 1 Hz Ping loop.
    /// </summary>
    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        if (_disposedFlag)
            throw new ObjectDisposedException(nameof(NativeStreamViewerClient));
        if (Connected)
            return;

        var ackTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _ackTcs, ackTcs);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCts.Token);
        byte[] helloBytes = new HelloMessage
        {
            ProtocolVersion = ProtocolVersion,
            Capabilities = _options.Capabilities,
            Width = _options.Width,
            Height = _options.Height,
            Fps = _options.Fps,
            TargetBitrateKbps = _options.TargetBitrateKbps,
        }.Serialize();

        long deadlineTicks = Stopwatch.GetTimestamp() + (long)_options.HelloTimeoutMs * Stopwatch.Frequency / 1000;
        try
        {
            while (true)
            {
                linked.Token.ThrowIfCancellationRequested();
                _transport.Send(StreamChannel.Control, helloBytes);

                Task delay = Task.Delay(_options.HelloIntervalMs, linked.Token);
                Task completed = await Task.WhenAny(ackTcs.Task, delay).ConfigureAwait(false);
                if (completed == ackTcs.Task)
                {
                    await ackTcs.Task.ConfigureAwait(false);
                    StartPingLoop();
                    return;
                }
                if (Stopwatch.GetTimestamp() >= deadlineTicks)
                    throw new TimeoutException($"Timed out after {_options.HelloTimeoutMs} ms waiting for HelloAck from the host.");
            }
        }
        finally
        {
            Volatile.Write(ref _ackTcs, null);
        }
    }

    /// <summary>Synchronous handshake convenience wrapper used by the window/CLI.</summary>
    public void Connect(TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            ConnectAsync(cts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (!_disposedFlag && cts.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out after {timeout.TotalMilliseconds:F0} ms waiting for HelloAck from the host.");
        }
    }

    private void HandleHelloAck(HelloAckMessage ack)
    {
        if (ack.Status != 0)
        {
            TaskCompletionSource<bool>? failed = Volatile.Read(ref _ackTcs);
            failed?.TrySetException(new InvalidOperationException($"Host rejected the handshake (HelloAck status {ack.Status})."));
            return;
        }

        _protocolVersion = ack.ProtocolVersion;
        _hostCapabilities = ack.Capabilities;
        _negotiatedWidth = ack.Width;
        _negotiatedHeight = ack.Height;
        _negotiatedFps = ack.Fps;
        _negotiatedBitrateKbps = ack.TargetBitrateKbps;
        InitializeAbr((int)Math.Min(ack.TargetBitrateKbps, int.MaxValue));
        Interlocked.Exchange(ref _connected, 1);
        TaskCompletionSource<bool>? ackTcs = Volatile.Read(ref _ackTcs);
        ackTcs?.TrySetResult(true);
        if (_options.EnableAbr)
            StartAbrLoop();
    }

    private void InitializeAbr(int initialBitrateKbps)
    {
        lock (_abrGate)
        {
            if (_abr is not null)
                return;
            if (!_options.EnableAbr)
            {
                _abr = null;
                Volatile.Write(ref _currentTargetBitrateKbps, (int)Math.Min(_options.TargetBitrateKbps, int.MaxValue));
                Volatile.Write(ref _estimatedLossPerMyriad, 0);
                return;
            }
            // Keep the negotiated bitrate inside the ABR range so a legitimate 500..100000 kbps
            // handshake value is never silently clamped (which would cause an immediate cliff decrease).
            int ackKbps = Math.Clamp(initialBitrateKbps, 500, 100_000);
            int minKbps = Math.Clamp(Math.Min(_options.MinBitrateKbps, ackKbps), 500, 100_000);
            int maxKbps = Math.Clamp(Math.Max(_options.MaxBitrateKbps, ackKbps), minKbps, 100_000);
            var abrOptions = new AdaptiveBitrateOptions
            {
                MinBitrateKbps = minKbps,
                MaxBitrateKbps = maxKbps,
            };
            _abr = new AdaptiveBitrateController(ackKbps, abrOptions);
            Volatile.Write(ref _currentTargetBitrateKbps, _abr.TargetBitrateKbps);
            Volatile.Write(ref _estimatedLossPerMyriad, 0);
        }
    }

    private void StartAbrLoop()
    {
        if (!_options.EnableAbr || Interlocked.Exchange(ref _abrLoopStarted, 1) != 0)
            return;
        CancellationToken token = _lifetimeCts.Token;
        _abrTask = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(_options.AbrIntervalMs, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                try
                {
                    SampleAdaptiveBitrate();
                }
                catch
                {
                    // An ABR evaluation error must never kill the periodic sampling loop.
                }
            }
        });
    }

    /// <summary>
    /// Samples the live telemetry into the ABR controller (called on Pong, frame loss, FEC
    /// recovery and every <see cref="ViewerClientOptions.AbrIntervalMs"/>). When the controller
    /// recommends a bitrate change (>= 8% from the last sent value or a bound hit), sends a Ch0
    /// BitrateFeedbackMessage to the host.
    /// </summary>
    private void SampleAdaptiveBitrate()
    {
        if (!_options.EnableAbr || _disposedFlag || !Connected)
            return;
        // Lock order is always _abrGate -> _statsGate. Holding _abrGate while capturing every
        // cumulative counter and calling Observe serializes concurrent samplers (periodic loop,
        // Pong, FEC recovery, jitter underrun), so an older snapshot can never overtake a newer one
        // and roll the controller's previous counters backwards.
        lock (_abrGate)
        {
            AdaptiveBitrateController? abr = _abr;
            if (abr is null)
                return;
            long nowMs;
            long rttUs;
            lock (_statsGate)
            {
                nowMs = NowMs();
                rttUs = _lastRttUs;
            }
            var sample = new AbrSample
            {
                NowMs = nowMs,
                RttUs = rttUs,
                CompletedFrames = Interlocked.Read(ref _completedFrames),
                DroppedFrames = Interlocked.Read(ref _droppedFrames),
                TotalVideoShards = Interlocked.Read(ref _totalVideoShards),
                RecoveredFecShards = _reassembler.RecoveredShards,
                AudioUnderruns = Interlocked.Read(ref _audioUnderruns),
            };
            AbrDecision decision = abr.Observe(in sample);
            Volatile.Write(ref _currentTargetBitrateKbps, decision.TargetBitrateKbps);
            Volatile.Write(ref _estimatedLossPerMyriad, decision.LossPerMyriad);
            if (decision.ShouldSendFeedback)
            {
                uint target = (uint)Math.Clamp(decision.TargetBitrateKbps, 0, int.MaxValue);
                ushort loss = (ushort)Math.Clamp(decision.LossPerMyriad, 0, BitrateFeedbackMessage.MaxLossPerMyriad);
                uint rtt = (uint)Math.Clamp(decision.SmoothedRttUs, 0, uint.MaxValue);
                TrySendBitrateFeedbackCore(target, loss, rtt);
            }
        }
    }

    private void StartPingLoop()
    {
        if (_pingTask is not null)
            return;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _pingCts = cts;
        CancellationToken token = cts.Token;
        _pingTask = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                SendPing();
                try
                {
                    await Task.Delay(_options.PingIntervalMs, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        });
    }

    private void SendPing()
    {
        if (!Connected)
            return;
        ulong timestampUs = NowUs();
        Interlocked.Exchange(ref _lastPingSentUs, (long)timestampUs);
        if (TrySendControl(new PingMessage { ClientTimestampUs = timestampUs }))
            Interlocked.Increment(ref _pingsSent);
    }

    private void HandlePong(PongMessage pong)
    {
        ulong nowUs = NowUs();
        long rttUs = nowUs >= pong.ClientTimestampUs ? (long)(nowUs - pong.ClientTimestampUs) : 0;
        lock (_statsGate)
        {
            _lastRttUs = rttUs;
            if (_pongsReceived == 0)
                _smoothedRttUs = rttUs;
            else
                _smoothedRttUs = (long)Math.Round(_smoothedRttUs * 0.8 + rttUs * 0.2);
        }
        Interlocked.Increment(ref _pongsReceived);
        SampleAdaptiveBitrate();
    }

    // ---------------------------------------------------------------------
    // Packet dispatch (transport receive thread)
    // ---------------------------------------------------------------------

    private void OnPacket(in PacketHeader header, ReadOnlySpan<byte> payload, IPAddress remoteAddress, int remotePort)
    {
        if (_disposedFlag)
            return;
        if (header.Channel == StreamChannel.Control)
        {
            HandleControlPayload(payload, 0);
        }
        else if (header.Channel == StreamChannel.Video)
        {
            if (!VideoShardCodec.TryRead(payload, out VideoShardHeader shardHeader, out ReadOnlySpan<byte> shardData))
            {
                Interlocked.Increment(ref _rejectedVideoShards);
                return;
            }
            long recoveredBefore = _reassembler.RecoveredShards;
            if (!_reassembler.AddShard(in shardHeader, shardData, NowMs()))
            {
                Interlocked.Increment(ref _rejectedVideoShards);
                return;
            }
            Interlocked.Increment(ref _totalVideoShards);
            if (_reassembler.RecoveredShards != recoveredBefore)
                SampleAdaptiveBitrate();
        }
        else if (header.Channel == StreamChannel.Audio)
        {
            HandleAudioPayload(payload);
        }
    }

    // ---------------------------------------------------------------------
    // Ch3 Audio receive path (zero-allocation TryParse + zero-allocation ADPCM decode)
    // ---------------------------------------------------------------------

    private void HandleAudioPayload(ReadOnlySpan<byte> payload)
    {
        if (!_audioEnabled)
            return;
        if (!AudioPacketCodec.TryParse(payload, out AudioPacketView view))
        {
            Interlocked.Increment(ref _audioRejectedPackets);
            return;
        }

        Interlocked.Increment(ref _audioPacketsReceived);
        Volatile.Write(ref _lastAudioCodecValue, (int)view.Codec);
        Volatile.Write(ref _lastAudioSeq, view.AudioSeq);
        Volatile.Write(ref _lastAudioSampleRate, view.SampleRate);
        _lastAudioChannels = view.Channels;
        _lastAudioFrameDurationMs = view.FrameDurationMs;
        Volatile.Write(ref _lastAudioWirePayloadBytes, view.Payload.Length);

        int payloadLength = view.Payload.Length;
        var copy = new byte[payloadLength];
        view.Payload.CopyTo(copy);
        var packet = new AudioPacket
        {
            AudioSeq = view.AudioSeq,
            Codec = view.Codec,
            SampleRate = view.SampleRate,
            Channels = view.Channels,
            FrameDurationMs = view.FrameDurationMs,
            Payload = copy,
        };
        if (!_audioJitter.TryEnqueue(packet))
            return;

        if (!_audioStarted)
        {
            if (!_audioJitter.IsPrebufferReady)
                return;
            _audioStarted = true;
        }
        DrainAudioFrames();
    }

    private void DrainAudioFrames()
    {
        while (true)
        {
            if (_audioJitter.TryDequeue(out AudioPacket? packet) && packet is not null)
            {
                DeliverAudioFrame(packet);
                continue;
            }
            if (_audioJitter.Count == 0)
                break;
            // The next expected sequence is missing while later frames are buffered: skip the gap
            // and keep playing smoothly instead of stalling forever.
            if (_audioJitter.SkipMissing())
            {
                Interlocked.Increment(ref _audioUnderruns);
                SampleAdaptiveBitrate();
                continue;
            }
            break;
        }
    }

    private void DeliverAudioFrame(AudioPacket packet)
    {
        ReadOnlySpan<byte> pcm;
        if (packet.Codec == AudioCodec.Pcm16)
        {
            pcm = packet.Payload;
        }
        else if (packet.Codec == AudioCodec.ImaAdpcm)
        {
            int pcmBytesNeeded = ImaAdpcmCodec.GetPcm16ByteCount(packet.Payload.Length, packet.Channels);
            if (pcmBytesNeeded < 0)
            {
                Interlocked.Increment(ref _audioDecodeErrors);
                return;
            }
            if (_audioDecodeScratch.Length < pcmBytesNeeded)
                _audioDecodeScratch = new byte[Math.Max(pcmBytesNeeded, 4096)];
            if (!ImaAdpcmCodec.TryDecode(packet.Payload, _audioDecodeScratch, packet.Channels, out _, out int pcmBytesWritten)
                || pcmBytesWritten != pcmBytesNeeded)
            {
                Interlocked.Increment(ref _audioDecodeErrors);
                return;
            }
            pcm = _audioDecodeScratch.AsSpan(0, pcmBytesWritten);
        }
        else
        {
            // Opus is reserved by the wire protocol but not implemented by the native M3 pipeline.
            Interlocked.Increment(ref _audioDecodeErrors);
            return;
        }

        Interlocked.Increment(ref _audioFramesDelivered);
        Interlocked.Add(ref _audioPcmBytesDelivered, pcm.Length);
        ViewerAudioFrameHandler? handler = OnAudioFrame;
        if (handler is null)
            return;
        try
        {
            handler(pcm, packet.SampleRate, packet.Channels, packet.AudioSeq);
        }
        catch
        {
            // A sink problem must never kill the UDP receive thread.
            Interlocked.Increment(ref _audioCallbackErrors);
        }
    }

    private void HandleControlPayload(ReadOnlySpan<byte> payload, int depth)
    {
        if (!ControlCodec.TryDeserialize(payload, out ControlMessage? message) || message is null)
        {
            Interlocked.Increment(ref _rejectedControl);
            return;
        }

        switch (message)
        {
            case HelloAckMessage ack:
                HandleHelloAck(ack);
                break;
            case PongMessage pong:
                HandlePong(pong);
                break;
            case CursorPosMessage position:
                Interlocked.Increment(ref _cursorPositions);
                OnCursorPosition?.Invoke(position);
                break;
            case CursorShapeMessage shape:
                Interlocked.Increment(ref _cursorShapes);
                OnCursorShape?.Invoke(shape);
                break;
            case FragmentMessage fragment:
                Interlocked.Increment(ref _fragmentMessages);
                if (depth < 2 && _controls.TryAdd(fragment, NowMs(), out ControlMessage? assembled) && assembled is not null)
                {
                    switch (assembled)
                    {
                        case CursorShapeMessage shape:
                            Interlocked.Increment(ref _cursorShapes);
                            OnCursorShape?.Invoke(shape);
                            break;
                        case CursorPosMessage position:
                            Interlocked.Increment(ref _cursorPositions);
                            OnCursorPosition?.Invoke(position);
                            break;
                        default:
                            Interlocked.Increment(ref _rejectedControl);
                            break;
                    }
                }
                break;
            default:
                Interlocked.Increment(ref _rejectedControl);
                break;
        }
    }

    private void HandleFrameCompleted(ReassembledVideoFrame frame)
    {
        if (_disposedFlag)
            return;
        long nowTicks = Stopwatch.GetTimestamp();
        lock (_statsGate)
        {
            _completedFrames++;
            _codec = frame.IsHevc ? "hevc" : "h264";
            if (_fpsWindowStartTicks == 0)
                _fpsWindowStartTicks = nowTicks;
            _fpsWindowFrames++;
            double elapsedSeconds = (nowTicks - _fpsWindowStartTicks) / (double)Stopwatch.Frequency;
            if (elapsedSeconds >= 0.25)
            {
                _fps = _fpsWindowFrames / elapsedSeconds;
                _fpsWindowFrames = 0;
                _fpsWindowStartTicks = nowTicks;
            }
        }
        OnVideoFrame?.Invoke(frame.Data, frame.IsKeyFrame, frame.IsHevc, frame.CodecTimestampUs, frame.FrameId);
    }

    private void HandleFrameDropped(uint frameId, bool needsKeyframe)
    {
        Interlocked.Increment(ref _droppedFrames);
        OnFrameDropped?.Invoke(frameId, needsKeyframe);
        if (needsKeyframe)
            SendKeyframeRequest(KeyframeRequestReason.PacketLoss, throttle: true);
        SampleAdaptiveBitrate();
    }

    // ---------------------------------------------------------------------
    // Sending API (WP-05 input, HUD, M3 ABR)
    // ---------------------------------------------------------------------

    /// <summary>Sends one raw Ch1 input packet (see NexDesk.Stream.Core.InputProtocol).</summary>
    public bool SendInputPacket(ReadOnlySpan<byte> payload)
    {
        if (_disposedFlag || !Connected)
            return false;
        if (payload.IsEmpty || payload.Length > PacketCodec.MaxPayloadLength)
            return false;
        if (!_transport.Send(StreamChannel.Input, payload))
            return false;
        Interlocked.Increment(ref _inputPacketsSent);
        return true;
    }

    /// <summary>Requests an IDR keyframe immediately (not throttled).</summary>
    public bool RequestKeyframe() => SendKeyframeRequest(KeyframeRequestReason.ClientRequest, throttle: false);

    /// <summary>Requests an IDR keyframe with loss-based throttling (min interval from options).</summary>
    public bool RequestKeyframeThrottled(KeyframeRequestReason reason) => SendKeyframeRequest(reason, throttle: true);

    private bool SendKeyframeRequest(KeyframeRequestReason reason, bool throttle)
    {
        if (_disposedFlag || !Connected)
            return false;

        long nowTicks = Stopwatch.GetTimestamp();
        long minTicks = (long)_options.KeyframeRequestMinIntervalMs * Stopwatch.Frequency / 1000;
        if (throttle)
        {
            while (true)
            {
                long last = Interlocked.Read(ref _lastKeyframeRequestTicks);
                if (last != 0 && nowTicks - last < minTicks)
                {
                    Interlocked.Increment(ref _throttledKeyframeRequests);
                    return false;
                }
                if (Interlocked.CompareExchange(ref _lastKeyframeRequestTicks, nowTicks, last) == last)
                    break;
            }
        }
        else
        {
            Interlocked.Exchange(ref _lastKeyframeRequestTicks, nowTicks);
        }

        Interlocked.Increment(ref _keyframeRequests);
        return TrySendControl(new KeyframeRequestMessage { Reason = reason });
    }

    /// <summary>
    /// Sends Ch0 BitrateFeedback with an explicit RTT value (M3 ABR). A manual feedback also
    /// synchronizes the automatic ABR controller to the sent target so the next probe builds on it.
    /// </summary>
    public bool SendBitrateFeedback(uint targetBitrateKbps, ushort lossPerMyriad, uint rttUs)
    {
        if (_disposedFlag || !Connected || lossPerMyriad > BitrateFeedbackMessage.MaxLossPerMyriad)
            return false;
        bool sent = TrySendBitrateFeedbackCore(targetBitrateKbps, lossPerMyriad, rttUs);
        if (sent)
        {
            lock (_abrGate)
            {
                AdaptiveBitrateController? abr = _abr;
                if (abr is not null)
                {
                    abr.SynchronizeTarget((int)Math.Min(targetBitrateKbps, int.MaxValue));
                    Volatile.Write(ref _currentTargetBitrateKbps, abr.TargetBitrateKbps);
                }
            }
        }
        return sent;
    }

    private bool TrySendBitrateFeedbackCore(uint targetBitrateKbps, ushort lossPerMyriad, uint rttUs)
    {
        if (!TrySendControl(new BitrateFeedbackMessage
        {
            TargetBitrateKbps = targetBitrateKbps,
            LossPerMyriad = lossPerMyriad,
            RttUs = rttUs,
        }))
            return false;
        Interlocked.Increment(ref _bitrateFeedbacks);
        return true;
    }

    /// <summary>Sends Ch0 BitrateFeedback using the current smoothed RTT.</summary>
    public bool SendBitrateFeedback(uint targetBitrateKbps, ushort lossPerMyriad)
    {
        long rttUs;
        lock (_statsGate)
            rttUs = _smoothedRttUs;
        return SendBitrateFeedback(targetBitrateKbps, lossPerMyriad, (uint)Math.Clamp(rttUs, 0, uint.MaxValue));
    }

    /// <summary>Records decoder / renderer telemetry supplied by the owner pipeline (HUD / stats snapshot).</summary>
    public void ReportPipelineStats(
        string decoderName,
        bool usesGpuSurface,
        double decodeLatencyMs,
        double renderLatencyMs,
        int width = 0,
        int height = 0,
        long skippedNonKeyFrames = 0)
    {
        lock (_statsGate)
        {
            _decoderName = decoderName ?? string.Empty;
            _usesGpuSurface = usesGpuSurface;
            _decodeLatencyMs = decodeLatencyMs;
            _renderLatencyMs = renderLatencyMs;
            _skippedNonKeyFrames = skippedNonKeyFrames;
            if (width > 0 && height > 0)
            {
                _videoWidth = width;
                _videoHeight = height;
            }
        }
    }

    /// <summary>Consistent snapshot of live session and pipeline telemetry.</summary>
    public ViewerStats GetStats()
    {
        lock (_statsGate)
        {
            int width = _videoWidth > 0 ? _videoWidth : _negotiatedWidth;
            int height = _videoHeight > 0 ? _videoHeight : _negotiatedHeight;
            return new ViewerStats
            {
                Connected = Connected,
                IsEncrypted = IsEncrypted,
                CurrentTargetBitrateKbps = Volatile.Read(ref _currentTargetBitrateKbps),
                EstimatedLossPerMyriad = Volatile.Read(ref _estimatedLossPerMyriad),
                RttMs = _smoothedRttUs / 1000.0,
                Fps = _fps,
                DecodeLatencyMs = _decodeLatencyMs,
                RenderLatencyMs = _renderLatencyMs,
                Width = width,
                Height = height,
                Codec = _codec,
                DecoderName = _decoderName,
                UsesGpuSurface = _usesGpuSurface,
                CompletedFrames = Interlocked.Read(ref _completedFrames),
                DroppedFrames = Interlocked.Read(ref _droppedFrames),
                RecoveredShards = _reassembler.RecoveredShards,
                KeyframeRequests = Interlocked.Read(ref _keyframeRequests),
                ThrottledKeyframeRequests = Interlocked.Read(ref _throttledKeyframeRequests),
                SkippedNonKeyFrames = _skippedNonKeyFrames,
                PongsReceived = Interlocked.Read(ref _pongsReceived),
                RejectedVideoShards = Interlocked.Read(ref _rejectedVideoShards),
                AudioPacketsReceived = Interlocked.Read(ref _audioPacketsReceived),
                AudioRejectedPackets = Interlocked.Read(ref _audioRejectedPackets),
                AudioFramesDelivered = Interlocked.Read(ref _audioFramesDelivered),
                AudioLateDropped = _audioJitter.LateDropped,
                AudioOverflowDropped = _audioJitter.OverflowDropped,
                AudioDuplicateDropped = _audioJitter.DuplicateDropped,
                AudioUnderruns = Interlocked.Read(ref _audioUnderruns),
                AudioDecodeErrors = Interlocked.Read(ref _audioDecodeErrors),
                AudioPcmBytesDelivered = Interlocked.Read(ref _audioPcmBytesDelivered),
            };
        }
    }

    private bool TrySendControl(ControlMessage message)
    {
        Span<byte> buffer = stackalloc byte[PacketCodec.MaxPayloadLength];
        if (!ControlCodec.TrySerialize(message, buffer, out int length))
            return false;
        return _transport.Send(StreamChannel.Control, buffer.Slice(0, length));
    }

    private ulong NowUs()
    {
        long delta = Stopwatch.GetTimestamp() - _originTicks;
        if (delta <= 0)
            return 0;
        long frequency = Stopwatch.Frequency;
        return unchecked((ulong)((delta / frequency) * 1_000_000L + (delta % frequency) * 1_000_000L / frequency));
    }

    private long NowMs()
    {
        long delta = Stopwatch.GetTimestamp() - _originTicks;
        if (delta <= 0)
            return 0;
        long frequency = Stopwatch.Frequency;
        return (delta / frequency) * 1000L + (delta % frequency) * 1000L / frequency;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _disposedFlag = true;
        Interlocked.Exchange(ref _connected, 0);

        try
        {
            _lifetimeCts.Cancel();
        }
        catch
        {
            // Ignore cancellation failures during teardown.
        }

        Task? pingTask = _pingTask;
        if (pingTask is not null)
        {
            try
            {
                pingTask.Wait(1000);
            }
            catch
            {
                // Ping loop shutdown errors are not actionable.
            }
        }

        Task? abrTask = _abrTask;
        if (abrTask is not null)
        {
            try
            {
                abrTask.Wait(1000);
            }
            catch
            {
                // ABR loop shutdown errors are not actionable.
            }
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
            _reassembler.Dispose();
        }
        catch
        {
            // Ignore reassembler teardown errors.
        }

        _controls.Clear();
        _audioJitter.Clear();
        _pingCts?.Dispose();
        _pingCts = null;
        _lifetimeCts.Dispose();
    }
}
