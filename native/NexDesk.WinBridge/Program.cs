using System;
using NexDesk.WinBridge.Cli;
using NexDesk.WinBridge.Commands;
using NexDesk.WinBridge.Interop;

namespace NexDesk.WinBridge
{
    internal static class Program
    {
        [STAThread]
        public static int Main(string[] args)
        {
            // Must happen before WinForms, Screen or any Graphics call.
            NativeMethods.EnablePerMonitorV2DpiAwareness();
            ConsoleSetup.Configure();

            if (args.Length == 0)
            {
                return HandleUsage(new UsageException(
                    "Missing command. Expected one of: displays, screenshot, windows, uia-tree, " +
                    "click, move, scroll, type, hotkey, clipboard-get, clipboard-set, " +
                    "assist-dialog, status-bar."));
            }

            string command = args[0].Trim().ToLowerInvariant();
            var rest = new string[args.Length - 1];
            Array.Copy(args, 1, rest, 0, rest.Length);

            try
            {
                switch (command)
                {
                    case "displays":
                        DisplaysCommand.Run(new CommandLine(rest));
                        return 0;

                    case "screenshot":
                        ScreenshotCommand.Run(new CommandLine(rest));
                        return 0;

                    case "windows":
                        WindowsCommand.Run(new CommandLine(rest));
                        return 0;

                    case "uia-tree":
                        UiaTreeCommand.Run(new CommandLine(rest));
                        return 0;

                    case "click":
                        InputCommands.Click(new CommandLine(rest));
                        return 0;

                    case "move":
                        InputCommands.Move(new CommandLine(rest));
                        return 0;

                    case "scroll":
                        InputCommands.Scroll(new CommandLine(rest));
                        return 0;

                    case "type":
                        InputCommands.Type(new CommandLine(rest));
                        return 0;

                    case "hotkey":
                        InputCommands.Hotkey(new CommandLine(rest));
                        return 0;

                    case "clipboard-get":
                        ClipboardCommands.Get(new CommandLine(rest));
                        return 0;

                    case "clipboard-set":
                        ClipboardCommands.Set(new CommandLine(rest));
                        return 0;

                    case "assist-dialog":
                        AssistDialogCommand.Run(new CommandLine(rest));
                        return 0;

                    case "status-bar":
                        StatusBarCommand.Run(new CommandLine(rest));
                        return 0;

                    default:
                        throw new UsageException($"Unknown command '{args[0]}'.");
                }
            }
            catch (UsageException exception)
            {
                return HandleUsage(exception);
            }
            catch (BridgeException exception)
            {
                return HandleBridgeError(exception);
            }
            catch (Exception exception)
            {
                ConsoleSetup.Log("fatal: " + exception);
                JsonOut.TryWriteError(exception.Message, "internal_error");
                return 1;
            }
        }

        private static int HandleUsage(UsageException exception)
        {
            ConsoleSetup.Log("usage error: " + exception.Message);
            JsonOut.TryWriteError(exception.Message, "invalid_arguments");
            return 2;
        }

        private static int HandleBridgeError(BridgeException exception)
        {
            ConsoleSetup.Log("error: " + exception.Message);
            if (exception.InnerException != null)
            {
                ConsoleSetup.Log(exception.InnerException.ToString());
            }

            JsonOut.TryWriteError(exception.Message, exception.Code);
            return 1;
        }
    }
}
