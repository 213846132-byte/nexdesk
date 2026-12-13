using System.Diagnostics;
using NexDesk.App.Services;
using Xunit;

namespace NexDesk.Windows.Tests;

public sealed class ManagedProcessTests
{
    [Fact]
    public async Task GatewayAndAgentRecoverSeparatelyWhileSignalingIsOffline()
    {
        const string profileVariable = "NEXDESK_CONFIG_DIR";
        const string serverVariable = "NEXDESK_SERVER";
        string? previousProfile = Environment.GetEnvironmentVariable(profileVariable);
        string? previousServer = Environment.GetEnvironmentVariable(serverVariable);
        string root = Path.Combine(Path.GetTempPath(), "nexdesk-managed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        string node = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(entry => Path.Combine(entry.Trim().Trim('"'), "node.exe"))
            .First(File.Exists);
        string child = Path.Combine(root, "fixture.cjs");
        await File.WriteAllTextAsync(child, Fixture, deadline.Token);
        string ui = Path.Combine(root, "apps", "desktop-ui", "dist");
        Directory.CreateDirectory(ui);
        await File.WriteAllTextAsync(Path.Combine(ui, "index.html"), "<title>Test</title>", deadline.Token);

        var manager = new LocalServicesManager(new(root, "", node, "", "", child, child, child));
        try
        {
            Environment.SetEnvironmentVariable(profileVariable, Path.Combine(root, ".nexdesk"));
            Environment.SetEnvironmentVariable(serverVariable, "wss://signaling.invalid/ws");
            await manager.StartAsync(meshPort: 18795, deadline.Token);
            int gateway = Pid(manager, LocalServicesManager.GatewayService);
            int agent = Pid(manager, LocalServicesManager.AgentService);
            await WaitUntilReadyAsync(manager, LocalServicesManager.AgentService, agent, deadline.Token);

            await TerminateAsync(agent, deadline.Token);
            int recoveredAgent = await WaitUntilReadyAsync(manager, LocalServicesManager.AgentService, agent, deadline.Token, replacement: true);
            Assert.Equal(gateway, Pid(manager, LocalServicesManager.GatewayService));

            await TerminateAsync(gateway, deadline.Token);
            await WaitUntilReadyAsync(manager, LocalServicesManager.GatewayService, gateway, deadline.Token, replacement: true);
            Assert.Equal(recoveredAgent, Pid(manager, LocalServicesManager.AgentService));
            Assert.Equal(1, manager.Snapshot().Recovery[LocalServicesManager.AgentService].Attempts);
            Assert.Equal(1, manager.Snapshot().Recovery[LocalServicesManager.GatewayService].Attempts);

            var repair = await new RemoteDiagnostics(manager).FixAsync("restart_services", "", deadline.Token);
            Assert.False(repair.Ok);
            Assert.Contains(repair.Checks, check => check.Id == "agent_online" && check.Status == "fail");
            Assert.Contains(repair.Checks, check => check.Id == "gateway_local" && check.Status == "warn");
        }
        finally
        {
            try { await manager.StopAsync(); }
            finally
            {
                Environment.SetEnvironmentVariable(profileVariable, previousProfile);
                Environment.SetEnvironmentVariable(serverVariable, previousServer);
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static int Pid(LocalServicesManager manager, string name) =>
        manager.Snapshot().Services.Single(service => service.Name == name && service.ExitCode == null).Pid!.Value;

    private static async Task<int> WaitUntilReadyAsync(LocalServicesManager manager, string name, int expected,
        CancellationToken cancellationToken, bool replacement = false)
    {
        while (true)
        {
            var snapshot = manager.Snapshot();
            var child = snapshot.Services.SingleOrDefault(service => service.Name == name && service.ExitCode == null);
            if (child?.Pid is int pid && (replacement ? pid != expected : pid == expected) &&
                snapshot.Recovery.TryGetValue(name, out var state) && state.HealthySince.HasValue && state.Attempts == (replacement ? 1 : 0))
                return pid;
            await Task.Delay(100, cancellationToken);
        }
    }

    private static async Task TerminateAsync(int pid, CancellationToken cancellationToken)
    {
        using var process = Process.GetProcessById(pid);
        process.Kill();
        await process.WaitForExitAsync(cancellationToken);
    }

    private const string Fixture = @"
const http = require('node:http');
const args = process.argv.slice(2);
const gateway = args.includes('gateway');
const flag = gateway ? '--port' : '--local-api-port';
const port = Number(args[args.indexOf(flag) + 1]);
const status = gateway ? { connectedToSignaling: false } : { online: false };
http.createServer((req, res) => {
  res.setHeader('Content-Type', 'application/json');
  res.end(JSON.stringify({ ...status, serverUrl: process.env.NEXDESK_SERVER }));
}).listen(port, '127.0.0.1');
";
}
