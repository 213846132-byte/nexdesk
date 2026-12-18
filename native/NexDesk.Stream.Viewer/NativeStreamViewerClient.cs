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

/// <summary>Tuning for <see cref="NativeStreamViewerClient"/>.</summary>
public sealed class ViewerClientOptions
{
    public ushort Width { get; init; } = 1920;
    public ushort Height { get; init; } = 1080;
    public byte Fps { get; init; } = 60;
    public uint TargetBitrateKbps { get; init; } = 8000;
    public uint Capabilities { get; init; }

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

    public NativeStreamViewerClient(IPEndPoint remoteEndPoint, uint sessionId, ReadOnlySpan<byte> sessionKey, ViewerClientOptions? options = null)
    {
        if (remoteEndPoint is null)
            throw new ArgumentNullException(nameof(remoteEndPoint));
        _options = options ?? new ViewerClientOptions();
        ValidateOptions(_options);
        _originTicks = Stopwatch.GetTimestamp();

        _reassembler = new VideoFrameReassembler(VideoFrameReassembler.DefaultMaxActiveFrames, _options.FrameMaxAgeMs, VideoShardCodec.MaxFrameBytes);
        _reassembler.OnFrameCompleted = HandleFrameCompleted;
        _reassembler.OnFrameDropped = HandleFrameDropped;
        _controls = new ControlReassembler(maxInFlight: 8, maxAgeMs: 5000.0);
        _transport = UdpStreamTransport.CreateClient(remoteEndPoint, sessionId, sessionKey);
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

    public bool IsDisposed => _disposedFlag;
    public bool Connected => !_disposedFlag && Volatile.Read(ref _connected) != 0;
    public uint HostCapabilities => _hostCapabilities;
    public bool HostSupportsH264 => (_hostCapabilities & (1u << 0)) != 0;
    public bool HostSupportsHevc => (_hostCapabilities & (1u << 1)) != 0;
    public bool HostUsesHardwareEncode => (_hostCapabilities & (1u << 2)) != 0;
    public bool HostUsesGpuSurface => (_hostCapabilities & (1u << 3)) != 0;
    public int NegotiatedWidth => _negotiatedWidth;
    public int NegotiatedHeight => _negotiatedHeight;
    public int NegotiatedFps => _negotiatedFps;
    public uint NegotiatedBitrateKbps => _negotiatedBitrateKbps;
    public ushort NegotiatedProtocolVersion => _protocolVersion;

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
        Interlocked.Exchange(ref _connected, 1);
        TaskCompletionSource<bool>? ackTcs = Volatile.Read(ref _ackTcs);
        ackTcs?.TrySetResult(true);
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
            if (!_reassembler.AddShard(in shardHeader, shardData, NowMs()))
                Interlocked.Increment(ref _rejectedVideoShards);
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

    /// <summary>Sends Ch0 BitrateFeedback with an explicit RTT value (M3 ABR).</summary>
    public bool SendBitrateFeedback(uint targetBitrateKbps, ushort lossPerMyriad, uint rttUs)
    {
        if (_disposedFlag || !Connected || lossPerMyriad > BitrateFeedbackMessage.MaxLossPerMyriad)
            return false;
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
        _pingCts?.Dispose();
        _pingCts = null;
        _lifetimeCts.Dispose();
    }
}
