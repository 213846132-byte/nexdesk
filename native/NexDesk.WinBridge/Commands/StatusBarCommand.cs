using System;
using System.Text.Json;
using System.Threading;
using System.Windows.Forms;
using NexDesk.WinBridge.Cli;
using NexDesk.WinBridge.Ui;

namespace NexDesk.WinBridge.Commands
{
    internal static class StatusBarCommand
    {
        public static void Run(CommandLine commandLine)
        {
            commandLine.EnsureOnly("controller", "scopes");

            string rawController = commandLine.RequireString("controller");
            if (string.IsNullOrWhiteSpace(rawController))
            {
                throw new UsageException("--controller must not be empty.");
            }

            // Validate scopes even though the compact bar only shows the controller label.
            _ = PermissionScopes.Parse(commandLine.OptionalString("scopes"));
            string controller = TextSanitizer.SingleLine(rawController, 60, "未知控制端");

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);

            using var form = new StatusBarForm(controller);
            form.DisconnectRequested += (_, __) =>
            {
                int exitCode = 0;
                try
                {
                    JsonOut.Write(new
                    {
                        @event = "revoke",
                        reason = "user_clicked_disconnect"
                    });
                }
                catch
                {
                    // stdout is gone; still terminate immediately.
                    exitCode = 1;
                }

                Environment.Exit(exitCode);
            };

            form.Shown += (_, __) => StartInputLoop(form);
            Application.Run(form);
        }

        private static void StartInputLoop(StatusBarForm form)
        {
            var thread = new Thread(() =>
            {
                try
                {
                    while (true)
                    {
                        string? line = Console.In.ReadLine();
                        if (line == null)
                        {
                            // Controller closed the pipe: never leave an orphaned top-most bar.
                            break;
                        }

                        if (string.IsNullOrWhiteSpace(line))
                        {
                            continue;
                        }

                        try
                        {
                            using JsonDocument document = JsonDocument.Parse(line);
                            JsonElement root = document.RootElement;
                            if (root.ValueKind != JsonValueKind.Object)
                            {
                                ConsoleSetup.Log("status-bar: ignored a non-object stdin line.");
                                continue;
                            }

                            if (root.TryGetProperty("close", out JsonElement close)
                                && close.ValueKind == JsonValueKind.True)
                            {
                                form.RequestCloseFromAnyThread();
                                return;
                            }

                            if (root.TryGetProperty("activity", out JsonElement activity)
                                && activity.ValueKind == JsonValueKind.String)
                            {
                                form.UpdateActivityFromAnyThread(activity.GetString() ?? string.Empty);
                            }
                        }
                        catch (JsonException exception)
                        {
                            ConsoleSetup.Log(
                                "status-bar: ignored malformed stdin JSON: " + exception.Message);
                        }
                    }
                }
                catch (Exception exception)
                {
                    ConsoleSetup.Log("status-bar: stdin loop failed: " + exception.Message);
                }

                form.RequestCloseFromAnyThread();
            })
            {
                IsBackground = true,
                Name = "NexDesk.StatusBar.Stdin"
            };

            thread.Start();
        }
    }
}
