using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;

namespace NexDesk.WinBridge.Ui
{
    /// <summary>Palette and fonts shared by the consent dialog and the emergency stop bar.</summary>
    internal static class Theme
    {
        public static readonly Color WindowBg = ColorTranslator.FromHtml("#0B1017");
        public static readonly Color BarBg = ColorTranslator.FromHtml("#11161F");
        public static readonly Color PanelBg = ColorTranslator.FromHtml("#121A24");
        public static readonly Color PanelHover = ColorTranslator.FromHtml("#182331");
        public static readonly Color Border = ColorTranslator.FromHtml("#263447");
        public static readonly Color BorderSoft = ColorTranslator.FromHtml("#1A2432");
        public static readonly Color Text = ColorTranslator.FromHtml("#E8F0FA");
        public static readonly Color TextMuted = ColorTranslator.FromHtml("#8FA3BD");
        public static readonly Color TextFaint = ColorTranslator.FromHtml("#6B7C90");
        public static readonly Color Cyan = ColorTranslator.FromHtml("#22D3EE");
        public static readonly Color Blue = ColorTranslator.FromHtml("#38BDF8");
        public static readonly Color Green = ColorTranslator.FromHtml("#22C55E");
        public static readonly Color GreenHover = ColorTranslator.FromHtml("#16A34A");
        public static readonly Color GreenPressed = ColorTranslator.FromHtml("#15803D");
        public static readonly Color Red = ColorTranslator.FromHtml("#EF4444");
        public static readonly Color RedStrong = ColorTranslator.FromHtml("#DC2626");
        public static readonly Color RedHover = ColorTranslator.FromHtml("#F87171");
        public static readonly Color RedPressed = ColorTranslator.FromHtml("#B91C1C");
        public static readonly Color Amber = ColorTranslator.FromHtml("#FBBF24");
        public static readonly Color AmberDim = ColorTranslator.FromHtml("#A16207");

        private static readonly string UiFamily = ChooseFamily(
            "Microsoft YaHei UI",
            "Microsoft YaHei",
            "Segoe UI");

        private static readonly string LatinFamily = ChooseFamily(
            "Segoe UI Semibold",
            "Segoe UI",
            UiFamily);

        public static readonly Font Body = new Font(UiFamily, 9.5f, FontStyle.Regular, GraphicsUnit.Point);
        public static readonly Font BodySmall = new Font(UiFamily, 8.5f, FontStyle.Regular, GraphicsUnit.Point);
        public static readonly Font Tiny = new Font(UiFamily, 8f, FontStyle.Regular, GraphicsUnit.Point);
        public static readonly Font Section = new Font(UiFamily, 10.5f, FontStyle.Bold, GraphicsUnit.Point);
        public static readonly Font RowTitle = new Font(UiFamily, 10f, FontStyle.Bold, GraphicsUnit.Point);
        public static readonly Font RowDescription = new Font(UiFamily, 8.5f, FontStyle.Regular, GraphicsUnit.Point);
        public static readonly Font Title = new Font(UiFamily, 15f, FontStyle.Bold, GraphicsUnit.Point);
        public static readonly Font Button = new Font(UiFamily, 10f, FontStyle.Bold, GraphicsUnit.Point);
        public static readonly Font SmallButton = new Font(UiFamily, 8.5f, FontStyle.Bold, GraphicsUnit.Point);
        public static readonly Font Countdown = new Font(UiFamily, 9f, FontStyle.Bold, GraphicsUnit.Point);
        public static readonly Font Brand = new Font(LatinFamily, 9.75f, FontStyle.Bold, GraphicsUnit.Point);
        public static readonly Font BrandLarge = new Font(LatinFamily, 16f, FontStyle.Bold, GraphicsUnit.Point);
        public static readonly Font StatusText = new Font(UiFamily, 8.75f, FontStyle.Bold, GraphicsUnit.Point);
        public static readonly Font CloseGlyph = new Font("Segoe UI", 11f, FontStyle.Regular, GraphicsUnit.Point);

        public static Color WithAlpha(Color color, int alpha)
        {
            return Color.FromArgb(Math.Clamp(alpha, 0, 255), color.R, color.G, color.B);
        }

        private static string ChooseFamily(params string[] candidates)
        {
            try
            {
                using var installed = new InstalledFontCollection();
                var names = new HashSet<string>(
                    installed.Families.Select(family => family.Name),
                    StringComparer.OrdinalIgnoreCase);

                foreach (string candidate in candidates)
                {
                    if (names.Contains(candidate))
                    {
                        return candidate;
                    }
                }
            }
            catch
            {
                // Fall through to the last candidate.
            }

            return candidates[candidates.Length - 1];
        }
    }
}
