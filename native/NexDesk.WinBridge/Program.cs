using System;
using NexDesk.WinBridge.Cli;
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

            return CommandRouter.Execute(args);
        }
    }
}
