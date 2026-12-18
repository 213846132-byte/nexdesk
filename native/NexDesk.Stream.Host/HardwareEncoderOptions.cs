namespace NexDesk.Stream.Host;

/// <summary>Video codec requested from the hardware encoder.</summary>
public enum VideoCodecKind
{
    H264 = 0,
    Hevc = 1,
}

/// <summary>Creation parameters for <see cref="HardwareVideoEncoder"/>.</summary>
public sealed class HardwareEncoderOptions
{
    public int Width { get; init; } = 1920;
    public int Height { get; init; } = 1080;
    public int Fps { get; init; } = 60;

    /// <summary>Initial target bitrate in bits per second (CBR).</summary>
    public int Bitrate { get; init; } = 8_000_000;

    /// <summary>Requested codec. HEVC falls back to H.264 when no hardware HEVC encoder is usable.</summary>
    public VideoCodecKind Codec { get; init; } = VideoCodecKind.H264;

    /// <summary>
    /// GOP length in frames. -1 (default) selects a 2 second GOP (Fps * 2). 0 requests an
    /// effectively infinite GOP relying on <see cref="HardwareVideoEncoder.RequestKeyframe"/>.
    /// </summary>
    public int GopFrames { get; init; } = -1;

    /// <summary>Requested low-latency mode (CODECAPI_AVLowLatencyMode).</summary>
    public bool LowLatency { get; init; } = true;
}
