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

            if (args.Length > 0 && string.Equals(args[0].Trim(), "stream-h264", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    DxgiH264StreamCommand.Run(new CommandLine(args[1..]));
                    return 0;
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { ok = false, error = error.Message }));
                    return error is UsageException ? 2 : 1;
                }
            }

            return CommandRouter.Execute(args);
        }
    }
}
