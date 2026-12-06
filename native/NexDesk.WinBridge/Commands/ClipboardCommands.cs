using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using NexDesk.WinBridge.Cli;

namespace NexDesk.WinBridge.Commands
{
    internal static class ClipboardCommands
    {
        public static void Get(CommandLine commandLine)
        {
            commandLine.EnsureOnly();
            string text = RunSta(ReadClipboard);
            JsonOut.Write(new { text });
        }

        public static void Set(CommandLine commandLine)
        {
            commandLine.EnsureOnly("text-base64");
            string text = Base64Text.DecodeUtf8(
                "text-base64",
                commandLine.RequireString("text-base64"));

            RunSta(() =>
            {
                WriteClipboard(text);
                return true;
            });

            JsonOut.Write(new { ok = true });
        }

        private static T RunSta<T>(Func<T> action)
        {
            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            {
                return action();
            }

            T result = default!;
            Exception? error = null;

            var thread = new Thread(() =>
            {
                try
                {
                    result = action();
                }
                catch (Exception exception)
                {
                    error = exception;
                }
            })
            {
                IsBackground = true,
                Name = "NexDesk.Clipboard.STA"
            };

            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();

            if (!thread.Join(TimeSpan.FromSeconds(10)))
            {
                throw new BridgeException(
                    "Clipboard access timed out (another process may hold the clipboard).",
                    "clipboard_failed");
            }

            if (error != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
            }

            return result;
        }

        private static string ReadClipboard()
        {
            Exception? lastError = null;

            for (int attempt = 0; attempt < 10; attempt++)
            {
                try
                {
                    if (Clipboard.ContainsText(TextDataFormat.UnicodeText))
                    {
                        return Clipboard.GetText(TextDataFormat.UnicodeText) ?? string.Empty;
                    }

                    if (Clipboard.ContainsText())
                    {
                        return Clipboard.GetText() ?? string.Empty;
                    }

                    return string.Empty;
                }
                catch (ExternalException exception)
                {
                    lastError = exception;
                    Thread.Sleep(80);
                }
            }

            throw new BridgeException(
                "Clipboard could not be read. Another process may be holding it.",
                "clipboard_failed",
                lastError);
        }

        private static void WriteClipboard(string text)
        {
            Exception? lastError = null;

            for (int attempt = 0; attempt < 10; attempt++)
            {
                try
                {
                    Clipboard.SetText(text, TextDataFormat.UnicodeText);
                    return;
                }
                catch (ExternalException exception)
                {
                    lastError = exception;
                    Thread.Sleep(80);
                }
            }

            throw new BridgeException(
                "Clipboard could not be updated. Another process may be holding it.",
                "clipboard_failed",
                lastError);
        }
    }
}
