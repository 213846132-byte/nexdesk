using System;
using NexDesk.WinBridge.Commands;

namespace NexDesk.WinBridge.Cli
{
    /// <summary>
    /// Single dispatch point shared by the one-shot CLI and the persistent `serve` host.
    /// Keeping the switch here avoids the serve loop drifting away from Program.Main.
    /// </summary>
    internal static class CommandRouter
    {
        public static int Execute(string[] args)
        {
            if (args.Length == 0)
            {
                return HandleUsage(new UsageException(
                    "Missing command. Expected one of: displays, screenshot, windows, uia-tree, " +
                    "click, move, scroll, type, hotkey, clipboard-get, clipboard-set, " +
                    "assist-dialog, status-bar, serve."));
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

                    case "audio-loopback":
                        SystemAudioCommand.Run(new CommandLine(rest));
                        return 0;

                    case "serve":
                        ServeCommand.Run(new CommandLine(rest));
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
