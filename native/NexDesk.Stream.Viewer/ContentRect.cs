using System;

namespace NexDesk.Stream.Viewer;

/// <summary>
/// Pixel rectangle (client-area coordinates) occupied by the aspect-fit video content.
/// Shared by the renderer (letterbox destination rect) and by WP-05 input mapping
/// (remote video coordinates -&gt; local window coordinates).
/// </summary>
public readonly struct ContentRect : IEquatable<ContentRect>
{
    public ContentRect(int x, int y, int width, int height)
    {
        X = x;
        Y = y;
        Width = width;
        Height = height;
    }

    public int X { get; }
    public int Y { get; }
    public int Width { get; }
    public int Height { get; }

    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public static ContentRect Empty => default;

    /// <summary>
    /// Computes the largest centered rectangle with the source aspect ratio that fits inside the
    /// output surface (letterbox / pillarbox). Rounding is half-up on the scaled dimension and the
    /// result is always centered and clamped to the output bounds.
    /// </summary>
    public static ContentRect Calculate(int sourceWidth, int sourceHeight, int outputWidth, int outputHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0 || outputWidth <= 0 || outputHeight <= 0)
            return Empty;

        // Compare source and output aspect ratios exactly with 64-bit cross multiplication.
        long sourceScaled = (long)sourceWidth * outputHeight;
        long outputScaled = (long)outputWidth * sourceHeight;
        if (sourceScaled == outputScaled)
            return new ContentRect(0, 0, outputWidth, outputHeight);

        int width;
        int height;
        if (sourceScaled > outputScaled)
        {
            // Source is wider than the output: full width, bars top and bottom.
            width = outputWidth;
            long scaled = ((long)outputWidth * sourceHeight + sourceWidth / 2) / sourceWidth;
            height = (int)Math.Clamp(scaled, 1, outputHeight);
        }
        else
        {
            // Source is taller than the output: full height, bars left and right.
            height = outputHeight;
            long scaled = ((long)outputHeight * sourceWidth + sourceHeight / 2) / sourceHeight;
            width = (int)Math.Clamp(scaled, 1, outputWidth);
        }

        int x = (outputWidth - width) / 2;
        int y = (outputHeight - height) / 2;
        return new ContentRect(x, y, width, height);
    }

    public bool Equals(ContentRect other) => X == other.X && Y == other.Y && Width == other.Width && Height == other.Height;
    public override bool Equals(object? obj) => obj is ContentRect other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(X, Y, Width, Height);
    public static bool operator ==(ContentRect left, ContentRect right) => left.Equals(right);
    public static bool operator !=(ContentRect left, ContentRect right) => !left.Equals(right);

    public override string ToString() => $"({X},{Y},{Width}x{Height})";
}
