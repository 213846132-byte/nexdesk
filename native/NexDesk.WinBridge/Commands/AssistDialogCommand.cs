using System;
using System.Windows.Forms;
using NexDesk.WinBridge.Cli;
using NexDesk.WinBridge.Ui;

namespace NexDesk.WinBridge.Commands
{
    internal static class AssistDialogCommand
    {
        public static void Run(CommandLine commandLine)
        {
            commandLine.EnsureOnly("controller", "scopes", "timeout");

            string rawController = commandLine.RequireString("controller");
            if (string.IsNullOrWhiteSpace(rawController))
            {
                throw new UsageException("--controller must not be empty.");
            }

            string controller = TextSanitizer.SingleLine(rawController, 80, "未知控制端");
            string[] requestedScopes = PermissionScopes.Parse(commandLine.OptionalString("scopes"));
            int timeoutSeconds = Math.Clamp(commandLine.OptionalInt("timeout", 60), 1, 3600);

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);

            using var form = new AssistDialogForm(controller, requestedScopes, timeoutSeconds);
            form.ShowDialog();

            AssistDialogResult result = form.Result;
            JsonOut.Write(new
            {
                approved = result.Approved,
                grantedScopes = result.GrantedScopes,
                trustController = result.TrustController,
                reason = result.Reason
            });
        }
    }
}
