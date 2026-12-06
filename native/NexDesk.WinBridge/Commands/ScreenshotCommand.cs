using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using NexDesk.WinBridge.Cli;
using NexDesk.WinBridge.Interop;

namespace NexDesk.WinBridge.Commands
{
    internal static class ScreenshotCommand
    {
        public static void Run(CommandLine commandLine)
        {
            commandLine.EnsureOnly("display", "format", "quality", "max-width");

            int requestedDisplay = commandLine.OptionalInt("display", 0);
            int quality = Math.Clamp(commandLine.OptionalInt("quality", 82), 1, 100);
            int maxWidth = commandLine.OptionalInt("max-width", 0);

            string format = (commandLine.OptionalString("format") ?? "png").Trim().ToLowerInvariant();
            if (format == "jpg")
            {
                format = "jpeg";
            }

            if (format != "png" && format != "jpeg")
            {
                throw new UsageException("--format must be png or jpeg.");
            }

            (Screen screen, int displayIndex) = DisplayLayout.Resolve(requestedDisplay);
            Rectangle bounds = screen.Bounds;
            if (bounds.Width <= 0 || bounds.Height <= 0)
            {
                throw new BridgeException(
                    $"Display {displayIndex} reports an empty capture area.",
                    "capture_failed");
            }

            try
            {
                using var source = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
                using (Graphics graphics = Graphics.FromImage(source))
                {
                    graphics.CopyFromScreen(
                        bounds.Left,
                        bounds.Top,
                        0,
                        0,
                        new Size(bounds.Width, bounds.Height),
                        CopyPixelOperation.SourceCopy);
                }

                Bitmap? scaled = null;
                try
                {
                    Bitmap encodedImage = source;
                    if (maxWidth > 0 && source.Width > maxWidth)
                    {
                        int targetHeight = Math.Max(
                            1,
                            (int)Math.Round(source.Height * (double)maxWidth / source.Width));
                        scaled = new Bitmap(maxWidth, targetHeight, PixelFormat.Format24bppRgb);
                        using (Graphics graphics = Graphics.FromImage(scaled))
                        {
                            graphics.CompositingMode = CompositingMode.SourceCopy;
                            graphics.CompositingQuality = CompositingQuality.HighQuality;
                            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            graphics.SmoothingMode = SmoothingMode.HighQuality;
                            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            using var attributes = new ImageAttributes();
                            attributes.SetWrapMode(WrapMode.TileFlipXY);
                            graphics.DrawImage(
                                source,
                                new Rectangle(0, 0, scaled.Width, scaled.Height),
                                0,
                                0,
                                source.Width,
                                source.Height,
                                GraphicsUnit.Pixel,
                                attributes);
                        }

                        encodedImage = scaled;
                    }

                    using var stream = new MemoryStream();
                    if (format == "jpeg")
                    {
                        SaveJpeg(encodedImage, stream, quality);
                    }
                    else
                    {
                        encodedImage.Save(stream, ImageFormat.Png);
                    }

                    string base64 = Convert.ToBase64String(stream.GetBuffer(), 0, (int)stream.Length);
                    JsonOut.Write(new ScreenshotDto
                    {
                        DisplayIndex = displayIndex,
                        Width = encodedImage.Width,
                        Height = encodedImage.Height,
                        MimeType = format == "jpeg" ? "image/jpeg" : "image/png",
                        Base64 = base64
                    });
                }
                finally
                {
                    scaled?.Dispose();
                }
            }
            catch (BridgeException)
            {
                throw;
            }
            catch (System.ComponentModel.Win32Exception exception) when (exception.NativeErrorCode == 6)
            {
                throw new BridgeException(
                    $"Desktop surface is currently unavailable for display {displayIndex} (session may be locked, screen off, or showing a UAC secure desktop).",
                    "desktop_unavailable",
                    exception);
            }
            catch (Exception exception)
            {
                throw new BridgeException(
                    $"Screen capture failed for display {displayIndex}: {exception.Message}",
                    "capture_failed",
                    exception);
            }
        }

        private static void SaveJpeg(Image image, Stream stream, int quality)
        {
            ImageCodecInfo? encoder = ImageCodecInfo.GetImageEncoders()
                .FirstOrDefault(candidate => candidate.FormatID == ImageFormat.Jpeg.Guid);

            if (encoder == null)
            {
                throw new BridgeException("No JPEG encoder is available on this system.", "capture_failed");
            }

            using var parameters = new EncoderParameters(1);
            using var qualityParameter = new EncoderParameter(Encoder.Quality, (long)quality);
            parameters.Param[0] = qualityParameter;
            image.Save(stream, encoder, parameters);
        }

        private sealed class ScreenshotDto
        {
            public int DisplayIndex { get; set; }

            public int Width { get; set; }

            public int Height { get; set; }

            public string MimeType { get; set; } = string.Empty;

            public string Base64 { get; set; } = string.Empty;
        }
    }
}
