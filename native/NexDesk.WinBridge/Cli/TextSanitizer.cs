using System.Globalization;
using System.Text;

namespace NexDesk.WinBridge.Cli
{
    internal static class TextSanitizer
    {
        /// <summary>
        /// Collapse arbitrary caller-provided text into a single safe UI line.
        /// Control and Unicode format characters (RTL overrides, zero-width marks) become
        /// spaces so a remote label cannot spoof the consent UI; the result is bounded.
        /// </summary>
        public static string SingleLine(string? text, int maxCharacters, string fallback)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return fallback;
            }

            var builder = new StringBuilder(text.Length);
            foreach (char character in text)
            {
                if (character == '\r' || character == '\n' || character == '\t')
                {
                    builder.Append(' ');
                }
                else if (IsDisplaySafe(character))
                {
                    builder.Append(character);
                }
                else
                {
                    builder.Append(' ');
                }
            }

            string clean = builder.ToString().Trim();
            while (clean.Contains("  ", System.StringComparison.Ordinal))
            {
                clean = clean.Replace("  ", " ", System.StringComparison.Ordinal);
            }

            if (clean.Length == 0)
            {
                return fallback;
            }

            if (clean.Length > maxCharacters)
            {
                int cut = maxCharacters;
                if (cut > 0 && char.IsHighSurrogate(clean[cut - 1]))
                {
                    cut--;
                }

                clean = clean.Substring(0, cut) + "…";
            }

            return clean;
        }

        public static bool IsDisplaySafe(char character)
        {
            if (char.IsControl(character))
            {
                return false;
            }

            UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(character);
            return category != UnicodeCategory.Format;
        }
    }
}
