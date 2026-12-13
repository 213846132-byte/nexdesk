using System.Security.Principal;
using System.ServiceProcess;

namespace NexDesk.BootPresence;

internal static class Program
{
    internal const string ServiceName = "NexDeskBootPresence";

    private static int Main(string[] args)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (args.Length != 1 || args[0] != "--service" ||
            identity.User?.IsWellKnown(WellKnownSidType.LocalServiceSid) != true)
        {
            Console.Error.WriteLine("Run this program through Windows Services as NT AUTHORITY\\LocalService.");
            return 2;
        }

        using var service = new BootPresenceService();
        ServiceBase.Run(service);
        return service.ExitCode;
    }
}
