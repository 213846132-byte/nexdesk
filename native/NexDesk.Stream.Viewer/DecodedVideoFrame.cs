using System;
using System.Runtime.InteropServices;
using System.Threading;
using Vortice.Direct3D11;
using Vortice.MediaFoundation;

namespace NexDesk.Stream.Viewer;

/// <summary>
/// One decoded NV12 frame living on the shared D3D11 device. For hardware decode the texture is
/// the decoder-owned surface array slice (SubresourceIndex = array slice, FirstArraySlice) and the
/// frame keeps the Media Foundation sample alive so the decoder cannot recycle the slice until
/// <see cref="Dispose"/> releases it. Always dispose a frame right after it has been presented.
/// </summary>
public sealed class DecodedVideoFrame : IDisposable
{
    private ID3D11Texture2D? _texture;
    private IMFSample? _sample;
    private readonly bool _ownsTexture;
    private int _disposed;

    internal DecodedVideoFrame(
        ID3D11Texture2D texture,
        bool ownsTexture,
        IMFSample? sample,
        int subresourceIndex,
        int width,
        int height,
        uint timestampUs,
        bool usesGpuSurface,
        bool isHardware)
    {
        _texture = texture ?? throw new ArgumentNullException(nameof(texture));
        _ownsTexture = ownsTexture;
        _sample = sample;
        SubresourceIndex = subresourceIndex;
        Width = width;
        Height = height;
        TimestampUs = timestampUs;
        UsesGpuSurface = usesGpuSurface;
        IsHardware = isHardware;
    }

    /// <summary>D3D11 NV12 texture holding the decoded picture (decoder surface array or upload ring).</summary>
    public ID3D11Texture2D Texture => _texture ?? throw new ObjectDisposedException(nameof(DecodedVideoFrame));

    /// <summary>
    /// D3D11 subresource index reported by IMFDXGIBuffer. Decoder surface arrays have one mip level,
    /// so this is also the texture array slice (FirstArraySlice) that must be fed to the video processor.
    /// </summary>
    public int SubresourceIndex { get; }

    public int Width { get; }
    public int Height { get; }
    public uint TimestampUs { get; }

    /// <summary>True when the picture is a hardware-decoded GPU surface (no CPU copy).</summary>
    public bool UsesGpuSurface { get; }

    /// <summary>True when produced by a hardware decoder MFT (false for the software fallback).</summary>
    public bool IsHardware { get; }

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>
    /// Returns the surface to the decoder pool (releases the IMFDXGIBuffer-backed sample) and
    /// releases this frame's texture reference. Idempotent.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        if (_ownsTexture)
            _texture?.Dispose();
        _texture = null;
        _sample?.Dispose();
        _sample = null;
    }
}
