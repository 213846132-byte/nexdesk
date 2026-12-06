using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace NexDesk.WinBridge.Ui
{
    internal static class Draw
    {
        public static GraphicsPath RoundedPath(RectangleF rect, float radius)
        {
            var path = new GraphicsPath();
            float limit = Math.Min(rect.Width, rect.Height) / 2f;
            float r = Math.Max(0f, Math.Min(radius, limit));

            if (r <= 0.1f)
            {
                path.AddRectangle(rect);
                path.CloseFigure();
                return path;
            }

            float diameter = r * 2f;
            path.AddArc(rect.X, rect.Y, diameter, diameter, 180f, 90f);
            path.AddArc(rect.Right - diameter, rect.Y, diameter, diameter, 270f, 90f);
            path.AddArc(rect.Right - diameter, rect.Bottom - diameter, diameter, diameter, 0f, 90f);
            path.AddArc(rect.X, rect.Bottom - diameter, diameter, diameter, 90f, 90f);
            path.CloseFigure();
            return path;
        }

        public static void FillRounded(Graphics graphics, RectangleF rect, float radius, Color color)
        {
            using GraphicsPath path = RoundedPath(rect, radius);
            using var brush = new SolidBrush(color);
            graphics.FillPath(brush, path);
        }

        public static void StrokeRounded(
            Graphics graphics,
            RectangleF rect,
            float radius,
            Color color,
            float width)
        {
            using GraphicsPath path = RoundedPath(rect, radius);
            using var pen = new Pen(color, width);
            graphics.DrawPath(pen, path);
        }

        public static Region CreateRoundedRegion(Size size, float radius)
        {
            if (size.Width <= 0 || size.Height <= 0)
            {
                return new Region(Rectangle.Empty);
            }

            using GraphicsPath path = RoundedPath(
                new RectangleF(0f, 0f, size.Width, size.Height),
                radius);
            return new Region(path);
        }

        public static int Scale(Control control, double value)
        {
            return (int)Math.Round(value * control.DeviceDpi / 96.0);
        }

        public static int MeasureText(Graphics graphics, string text, Font font)
        {
            return TextRenderer.MeasureText(
                graphics,
                text,
                font,
                new Size(4096, 1000),
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
        }

        public static string Ellipsize(string text, int maxCharacters)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= maxCharacters)
            {
                return text;
            }

            int cut = Math.Max(0, maxCharacters - 1);
            if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
            {
                cut--;
            }

            return text.Substring(0, cut) + "…";
        }
    }
}
