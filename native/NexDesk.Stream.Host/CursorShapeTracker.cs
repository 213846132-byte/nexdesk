using System;
using System.Buffers;
using System.Buffers.Binary;
using NexDesk.Stream.Core;

namespace NexDesk.Stream.Host;

/// <summary>
/// Converts raw DXGI hardware cursor shapes into <see cref="CursorShapeMessage"/> values with a
/// CRC32 content hash and invokes <see cref="OnCursorShape"/> only when the shape actually changes.
/// <para>
/// Canonical <see cref="CursorShapeMessage.PixelData"/> layouts:
/// <list type="bullet">
/// <item><see cref="CursorFormat.Mono"/>: 1-bpp AND mask rows followed by XOR mask rows. Width and
/// Height are the real cursor dimensions; each mask has Height rows of Pitch bytes where
/// Pitch = PixelData.Length / (2 * Height).</item>
/// <item><see cref="CursorFormat.Color"/>: tightly packed 32-bpp BGRA pixels, Width * 4 bytes per row.</item>
/// <item><see cref="CursorFormat.MaskedColor"/>: tightly packed 32-bpp pixels where the high byte is
/// the DXGI mask byte, Width * 4 bytes per row.</item>
/// </list>
/// Pixel payloads larger than 64 KB are rejected so every cursor update stays within a safe
/// control-packet bound.
/// </para>
/// </summary>
public sealed class CursorShapeTracker
{
    public const int MaxPixelBytes = CursorShapeMessage.MaxPixelBytes; // 64 KB

    // DXGI_OUTDUPL_POINTER_SHAPE_TYPE values (dxgi1_2.h)
    public const int DxgiShapeTypeMonochrome = 1;
    public const int DxgiShapeTypeColor = 2;
    public const int DxgiShapeTypeMaskedColor = 4;

    public Action<CursorShapeMessage>? OnCursorShape { get; set; }

    /// <summary>Last accepted shape (also serves as the deduplication cache).</summary>
    public CursorShapeMessage? CurrentShape { get; private set; }
    public uint CurrentHash { get; private set; }
    public int ShapeUpdates { get; private set; }
    public int DuplicateShapes { get; private set; }
    public int RejectedShapes { get; private set; }

    public static bool TryMapDxgiFormat(int dxgiShapeType, out CursorFormat format)
    {
        switch (dxgiShapeType)
        {
            case DxgiShapeTypeMonochrome:
                format = CursorFormat.Mono;
                return true;
            case DxgiShapeTypeColor:
                format = CursorFormat.Color;
                return true;
            case DxgiShapeTypeMaskedColor:
                format = CursorFormat.MaskedColor;
                return true;
            default:
                format = CursorFormat.Mono;
                return false;
        }
    }

    /// <summary>
    /// Computes the CRC32 cursor hash over the shape metadata and canonical pixel data.
    /// Identical metadata + pixels always produce the same hash.
    /// </summary>
    public static uint ComputeShapeHash(CursorFormat format, int width, int height, int hotspotX, int hotspotY, ReadOnlySpan<byte> pixelData)
    {
        Span<byte> header = stackalloc byte[10];
        header[0] = (byte)format;
        BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(1, 2), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(3, 2), (ushort)height);
        BinaryPrimitives.WriteInt16LittleEndian(header.Slice(5, 2), (short)hotspotX);
        BinaryPrimitives.WriteInt16LittleEndian(header.Slice(7, 2), (short)hotspotY);
        header[9] = 0;
        uint state = Crc32.Begin();
        state = Crc32.Append(state, header);
        state = Crc32.Append(state, pixelData);
        return Crc32.End(state);
    }

    /// <summary>
    /// Updates the tracker with an already canonical cursor shape. Returns true and invokes
    /// <see cref="OnCursorShape"/> only when the CRC32 hash differs from the cached shape.
    /// Invalid or oversized payloads are rejected (returns false, no callback).
    /// </summary>
    public bool Update(CursorFormat format, int width, int height, int hotspotX, int hotspotY, bool visible, ReadOnlySpan<byte> pixelData)
    {
        if ((byte)format > (byte)CursorFormat.MaskedColor)
        {
            RejectedShapes++;
            return false;
        }
        if (width <= 0 || height <= 0 || width > ushort.MaxValue || height > ushort.MaxValue)
        {
            RejectedShapes++;
            return false;
        }
        if (hotspotX < short.MinValue || hotspotX > short.MaxValue || hotspotY < short.MinValue || hotspotY > short.MaxValue)
        {
            RejectedShapes++;
            return false;
        }
        if (pixelData.IsEmpty || pixelData.Length > MaxPixelBytes)
        {
            RejectedShapes++;
            return false;
        }

        uint hash = ComputeShapeHash(format, width, height, hotspotX, hotspotY, pixelData);
        if (CurrentShape is not null && hash == CurrentHash)
        {
            DuplicateShapes++;
            return false;
        }

        var message = new CursorShapeMessage
        {
            CursorHash = hash,
            Width = (ushort)width,
            Height = (ushort)height,
            HotspotX = (short)hotspotX,
            HotspotY = (short)hotspotY,
            Format = format,
            Visible = visible,
            PixelData = pixelData.ToArray(),
        };
        CurrentShape = message;
        CurrentHash = hash;
        ShapeUpdates++;
        OnCursorShape?.Invoke(message);
        return true;
    }

    /// <summary>
    /// Maps a raw DXGI_OUTDUPL_POINTER_SHAPE_INFO + buffer (MONOCHROME / COLOR / MASKED_COLOR) to a
    /// canonical cursor shape and updates the deduplication cache.
    /// </summary>
    public bool ProcessDxgiShape(int dxgiShapeType, int width, int height, int pitch, int hotspotX, int hotspotY,
        bool visible, ReadOnlySpan<byte> rawBuffer)
    {
        if (!TryMapDxgiFormat(dxgiShapeType, out CursorFormat format) || width <= 0 || height <= 0 || pitch <= 0)
        {
            RejectedShapes++;
            return false;
        }

        if (format == CursorFormat.Mono)
        {
            // DXGI monochrome buffers contain the AND mask (top half) and XOR mask (bottom half),
            // so ShapeInfo.Height is twice the real cursor height.
            if (height < 2 || (height & 1) != 0 || pitch < (width + 7) / 8)
            {
                RejectedShapes++;
                return false;
            }
            long required = (long)pitch * height;
            if (required > rawBuffer.Length || required > MaxPixelBytes)
            {
                RejectedShapes++;
                return false;
            }
            int actualHeight = height / 2;
            return Update(format, width, actualHeight, hotspotX, hotspotY, visible, rawBuffer.Slice(0, (int)required));
        }

        // Color and masked color are 32-bpp BGRA.
        long rowBytes = (long)width * 4;
        if (pitch < rowBytes)
        {
            RejectedShapes++;
            return false;
        }
        long requiredBytes = (long)pitch * height;
        if (requiredBytes > rawBuffer.Length)
        {
            RejectedShapes++;
            return false;
        }
        if ((long)rowBytes * height > MaxPixelBytes)
        {
            RejectedShapes++;
            return false;
        }

        if (pitch == rowBytes)
            return Update(format, width, height, hotspotX, hotspotY, visible, rawBuffer.Slice(0, (int)requiredBytes));

        // Rare padded pitch: compact rows into canonical tightly packed BGRA using a pooled buffer.
        int packedLength = (int)(rowBytes * height);
        byte[] rented = ArrayPool<byte>.Shared.Rent(packedLength);
        try
        {
            for (int y = 0; y < height; y++)
                rawBuffer.Slice(y * pitch, (int)rowBytes).CopyTo(rented.AsSpan(y * (int)rowBytes, (int)rowBytes));
            return Update(format, width, height, hotspotX, hotspotY, visible, rented.AsSpan(0, packedLength));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }
}
