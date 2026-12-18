using System;
using System.Collections.Generic;
using System.Text;
using NexDesk.Stream.Core;
using NexDesk.Stream.Host;
using Xunit;

namespace NexDesk.Stream.Tests;

public sealed class CursorShapeTrackerTests
{
    [Fact]
    public void Crc32_MatchesKnownStandardVector()
    {
        byte[] data = Encoding.ASCII.GetBytes("123456789");
        Assert.Equal(0xCBF43926u, Crc32.Compute(data));
        Assert.Equal(0x00000000u, Crc32.Compute(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void ProcessDxgiShape_Mono_DeduplicatesWithCrc32_AndUpdatesOnChange()
    {
        var tracker = new CursorShapeTracker();
        var callbacks = new List<CursorShapeMessage>();
        tracker.OnCursorShape = message => callbacks.Add(message);

        // 32x32 monochrome cursor: DXGI buffer has AND mask (32 rows) + XOR mask (32 rows), 4 bytes/row.
        const int width = 32;
        const int dxgiHeight = 64;
        const int pitch = 4;
        var raw = new byte[pitch * dxgiHeight];
        for (int i = 0; i < raw.Length; i++)
            raw[i] = (byte)(i * 7 + 3);

        Assert.True(tracker.ProcessDxgiShape(CursorShapeTracker.DxgiShapeTypeMonochrome, width, dxgiHeight, pitch, 5, 7, true, raw));
        Assert.Single(callbacks);
        CursorShapeMessage first = callbacks[0];
        Assert.Equal(CursorFormat.Mono, first.Format);
        Assert.Equal(width, first.Width);
        Assert.Equal(32, first.Height); // real cursor height, not doubled DXGI shape height
        Assert.Equal(5, first.HotspotX);
        Assert.Equal(7, first.HotspotY);
        Assert.True(first.Visible);
        Assert.Equal(raw.Length, first.PixelData.Length);
        Assert.Equal(raw, first.PixelData);
        Assert.Equal(tracker.CurrentHash, first.CursorHash);
        Assert.Equal(1, tracker.ShapeUpdates);
        Assert.Equal(0, tracker.DuplicateShapes);

        // Identical shape again: CRC32 deduplicates, no callback.
        Assert.False(tracker.ProcessDxgiShape(CursorShapeTracker.DxgiShapeTypeMonochrome, width, dxgiHeight, pitch, 5, 7, false, raw));
        Assert.Single(callbacks);
        Assert.Equal(1, tracker.DuplicateShapes);
        Assert.Equal(1, tracker.ShapeUpdates);

        // Change one XOR pixel: shape update fires with a new hash.
        var changed = (byte[])raw.Clone();
        changed[raw.Length - 1] ^= 0x40;
        Assert.True(tracker.ProcessDxgiShape(CursorShapeTracker.DxgiShapeTypeMonochrome, width, dxgiHeight, pitch, 5, 7, true, changed));
        Assert.Equal(2, callbacks.Count);
        Assert.NotEqual(first.CursorHash, callbacks[1].CursorHash);
        Assert.Equal(2, tracker.ShapeUpdates);

        // Returning to the first shape is a change relative to the current cached shape.
        Assert.True(tracker.ProcessDxgiShape(CursorShapeTracker.DxgiShapeTypeMonochrome, width, dxgiHeight, pitch, 5, 7, true, raw));
        Assert.Equal(3, callbacks.Count);
        Assert.Equal(first.CursorHash, callbacks[2].CursorHash);
    }

    [Fact]
    public void ProcessDxgiShape_ColorAndMaskedColor_MapFields_AndCompactPaddedRows()
    {
        var tracker = new CursorShapeTracker();
        var callbacks = new List<CursorShapeMessage>();
        tracker.OnCursorShape = message => callbacks.Add(message);

        const int width = 16;
        const int height = 12;
        const int tightPitch = width * 4;
        var colorRaw = new byte[tightPitch * height];
        for (int i = 0; i < colorRaw.Length; i++)
            colorRaw[i] = (byte)(255 - i);

        Assert.True(tracker.ProcessDxgiShape(CursorShapeTracker.DxgiShapeTypeColor, width, height, tightPitch, -3, 11, true, colorRaw));
        CursorShapeMessage color = callbacks[0];
        Assert.Equal(CursorFormat.Color, color.Format);
        Assert.Equal(width, color.Width);
        Assert.Equal(height, color.Height);
        Assert.Equal(-3, color.HotspotX);
        Assert.Equal(11, color.HotspotY);
        Assert.Equal(colorRaw, color.PixelData);

        // MaskedColor with padded pitch (72 bytes per row instead of 64): rows must be compacted.
        const int paddedPitch = 72;
        var paddedRaw = new byte[paddedPitch * height];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                paddedRaw[y * paddedPitch + x * 4] = (byte)(y * 16 + x);

        var tracker2 = new CursorShapeTracker();
        var callbacks2 = new List<CursorShapeMessage>();
        tracker2.OnCursorShape = message => callbacks2.Add(message);
        Assert.True(tracker2.ProcessDxgiShape(CursorShapeTracker.DxgiShapeTypeMaskedColor, width, height, paddedPitch, 2, 4, false, paddedRaw));
        CursorShapeMessage masked = callbacks2[0];
        Assert.Equal(CursorFormat.MaskedColor, masked.Format);
        Assert.Equal(width, masked.Width);
        Assert.Equal(height, masked.Height);
        Assert.Equal(2, masked.HotspotX);
        Assert.Equal(4, masked.HotspotY);
        Assert.False(masked.Visible);
        Assert.Equal(tightPitch * height, masked.PixelData.Length);
        for (int y = 0; y < height; y++)
            Assert.Equal(paddedRaw.AsSpan(y * paddedPitch, tightPitch).ToArray(), masked.PixelData.AsSpan(y * tightPitch, tightPitch).ToArray());
    }

    [Fact]
    public void OversizedOrMalformedShapes_AreRejectedWithoutCallback()
    {
        var tracker = new CursorShapeTracker();
        int callbacks = 0;
        tracker.OnCursorShape = _ => callbacks++;

        // 256x256 32-bpp color cursor = 256 KB > 64 KB safety limit.
        var huge = new byte[256 * 256 * 4];
        Assert.False(tracker.Update(CursorFormat.Color, 256, 256, 0, 0, true, huge));
        Assert.False(tracker.ProcessDxgiShape(CursorShapeTracker.DxgiShapeTypeColor, 256, 256, 256 * 4, 0, 0, true, huge));
        Assert.Equal(0, callbacks);
        Assert.Equal(2, tracker.RejectedShapes);

        // Exactly 64 KB pixel payload is accepted (boundary).
        var boundary = new byte[CursorShapeTracker.MaxPixelBytes];
        Assert.True(tracker.Update(CursorFormat.Color, 128, 128, 0, 0, true, boundary));
        Assert.Equal(1, callbacks);

        // 64 KB + 1 byte is rejected.
        var overBoundary = new byte[CursorShapeTracker.MaxPixelBytes + 1];
        Assert.False(tracker.Update(CursorFormat.Color, 128, 128, 0, 0, true, overBoundary));
        Assert.Equal(1, callbacks);

        // Malformed inputs: unknown DXGI type, truncated buffer, invalid mono height, empty data.
        Assert.False(tracker.ProcessDxgiShape(3, 16, 16, 64, 0, 0, true, new byte[64 * 16]));
        Assert.False(tracker.ProcessDxgiShape(CursorShapeTracker.DxgiShapeTypeColor, 16, 16, 64, 0, 0, true, new byte[10]));
        Assert.False(tracker.ProcessDxgiShape(CursorShapeTracker.DxgiShapeTypeMonochrome, 32, 63, 4, 0, 0, true, new byte[4 * 63]));
        Assert.False(tracker.Update((CursorFormat)9, 16, 16, 0, 0, true, new byte[16]));
        Assert.False(tracker.Update(CursorFormat.Color, 16, 16, 0, 0, true, ReadOnlySpan<byte>.Empty));
        Assert.Equal(1, callbacks);
    }

    [Fact]
    public void CursorShapeMessage_IsAlignedWithCoreControlCodec()
    {
        var tracker = new CursorShapeTracker();
        CursorShapeMessage? captured = null;
        tracker.OnCursorShape = message => captured = message;

        var raw = new byte[4 * 64];
        new Random(7).NextBytes(raw);
        Assert.True(tracker.ProcessDxgiShape(CursorShapeTracker.DxgiShapeTypeMonochrome, 32, 64, 4, 9, 13, true, raw));
        Assert.NotNull(captured);

        byte[] serialized = captured!.Serialize();
        Assert.True(ControlCodec.TryDeserialize(serialized, out ControlMessage? decoded));
        var shape = Assert.IsType<CursorShapeMessage>(decoded);
        Assert.Equal(captured.CursorHash, shape.CursorHash);
        Assert.Equal(captured.Width, shape.Width);
        Assert.Equal(captured.Height, shape.Height);
        Assert.Equal(captured.HotspotX, shape.HotspotX);
        Assert.Equal(captured.HotspotY, shape.HotspotY);
        Assert.Equal(captured.Format, shape.Format);
        Assert.Equal(captured.Visible, shape.Visible);
        Assert.Equal(captured.PixelData, shape.PixelData);
        Assert.Equal(captured.EncodedSize, serialized.Length);
    }
}
