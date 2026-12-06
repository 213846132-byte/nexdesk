using NexDesk.WinBridge.Cli;
using NexDesk.WinBridge.Interop;

namespace NexDesk.WinBridge.Commands
{
    internal static class InputCommands
    {
        public static void Click(CommandLine commandLine)
        {
            commandLine.EnsureOnly("x", "y", "button", "double");
            int x = commandLine.RequireInt("x");
            int y = commandLine.RequireInt("y");
            string buttonName = (commandLine.OptionalString("button") ?? "left").Trim().ToLowerInvariant();
            bool doubleClick = commandLine.OptionalBool("double", false);

            MouseButtonKind button;
            switch (buttonName)
            {
                case "left":
                    button = MouseButtonKind.Left;
                    break;
                case "right":
                    button = MouseButtonKind.Right;
                    break;
                case "middle":
                    button = MouseButtonKind.Middle;
                    break;
                default:
                    throw new UsageException("--button must be left, right or middle.");
            }

            InputInjector.Click(x, y, button, doubleClick);
            JsonOut.Write(new { ok = true });
        }

        public static void Move(CommandLine commandLine)
        {
            commandLine.EnsureOnly("x", "y");
            InputInjector.Move(commandLine.RequireInt("x"), commandLine.RequireInt("y"));
            JsonOut.Write(new { ok = true });
        }

        public static void Scroll(CommandLine commandLine)
        {
            commandLine.EnsureOnly("dy", "dx", "x", "y");
            int deltaY = commandLine.RequireInt("dy");
            int deltaX = commandLine.OptionalInt("dx", 0);

            bool hasX = commandLine.Has("x");
            bool hasY = commandLine.Has("y");
            if (hasX != hasY)
            {
                throw new UsageException("--x and --y must be supplied together for scroll.");
            }

            int? x = hasX ? commandLine.RequireInt("x") : null;
            int? y = hasY ? commandLine.RequireInt("y") : null;

            InputInjector.Scroll(deltaX, deltaY, x, y);
            JsonOut.Write(new { ok = true });
        }

        public static void Type(CommandLine commandLine)
        {
            commandLine.EnsureOnly("text-base64", "enter");
            string text = Base64Text.DecodeUtf8(
                "text-base64",
                commandLine.RequireString("text-base64"));
            bool pressEnter = commandLine.OptionalBool("enter", false);

            InputInjector.TypeText(text, pressEnter);
            JsonOut.Write(new { ok = true });
        }

        public static void Hotkey(CommandLine commandLine)
        {
            commandLine.EnsureOnly("keys");
            InputInjector.Hotkey(commandLine.RequireString("keys"));
            JsonOut.Write(new { ok = true });
        }
    }
}
