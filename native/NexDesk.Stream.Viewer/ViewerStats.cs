namespace NexDesk.Stream.Viewer;

/// <summary>Immutable snapshot of live viewer session and pipeline telemetry for the HUD / diagnostics.</summary>
public sealed class ViewerStats
{
    public bool Connected { get; init; }
    public double RttMs { get; init; }
    public double Fps { get; init; }
    public double DecodeLatencyMs { get; init; }
    public double RenderLatencyMs { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public string Codec { get; init; } = "h264";
    public string DecoderName { get; init; } = string.Empty;
    public bool UsesGpuSurface { get; init; }
    public long CompletedFrames { get; init; }
    public long DroppedFrames { get; init; }
    public long RecoveredShards { get; init; }
    public long KeyframeRequests { get; init; }
    public long ThrottledKeyframeRequests { get; init; }
    public long SkippedNonKeyFrames { get; init; }
    public long PongsReceived { get; init; }
    public long RejectedVideoShards { get; init; }

    // Session security & M3 ABR telemetry (WP-07).
    /// <summary>True when the session payload uses AES-256-GCM encryption.</summary>
    public bool IsEncrypted { get; init; }
    /// <summary>Current ABR target bitrate in kbps (equals the negotiated/requested bitrate when ABR is off).</summary>
    public int CurrentTargetBitrateKbps { get; init; }
    /// <summary>Estimated recent loss rate in per-myriad units (0..10000).</summary>
    public int EstimatedLossPerMyriad { get; init; }

    // Ch3 low-latency audio telemetry (WP-06 / WP-07 ABR inputs).
    public long AudioPacketsReceived { get; init; }
    public long AudioRejectedPackets { get; init; }
    public long AudioFramesDelivered { get; init; }
    public long AudioLateDropped { get; init; }
    public long AudioOverflowDropped { get; init; }
    public long AudioDuplicateDropped { get; init; }
    public long AudioUnderruns { get; init; }
    public long AudioDecodeErrors { get; init; }
    public long AudioPcmBytesDelivered { get; init; }

    public override string ToString() =>
        $"connected={Connected} rttMs={RttMs:F2} fps={Fps:F1} decodeMs={DecodeLatencyMs:F2} renderMs={RenderLatencyMs:F2} {Width}x{Height} codec={Codec} gpu={UsesGpuSurface} encrypted={IsEncrypted} targetKbps={CurrentTargetBitrateKbps} lossPerMyriad={EstimatedLossPerMyriad} decoder='{DecoderName}' completed={CompletedFrames} dropped={DroppedFrames} recoveredShards={RecoveredShards} audioRx={AudioPacketsReceived} audioDelivered={AudioFramesDelivered} audioLate={AudioLateDropped} audioOverflow={AudioOverflowDropped} audioUnderruns={AudioUnderruns} audioDecodeErrors={AudioDecodeErrors}";
}
