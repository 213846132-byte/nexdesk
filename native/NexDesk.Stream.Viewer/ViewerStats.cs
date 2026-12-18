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

    public override string ToString() =>
        $"connected={Connected} rttMs={RttMs:F2} fps={Fps:F1} decodeMs={DecodeLatencyMs:F2} renderMs={RenderLatencyMs:F2} {Width}x{Height} codec={Codec} gpu={UsesGpuSurface} decoder='{DecoderName}' completed={CompletedFrames} dropped={DroppedFrames} recoveredShards={RecoveredShards}";
}
