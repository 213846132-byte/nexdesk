namespace NexDesk.Stream.Viewer;

/// <summary>Video codec used by the viewer decoder / CLI (mirrors the host encoder's codec enum).</summary>
public enum VideoCodecKind
{
    H264 = 0,
    Hevc = 1,
}
