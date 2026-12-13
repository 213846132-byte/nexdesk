using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace NexDesk.App.Services;

internal sealed record RedactedDiagnosticReport(int Version, string GeneratedAt,
    RedactedDiagnosticReport.ReportCheck[] Checks, RedactedDiagnosticReport.ReportRecovery[] Recovery)
{
    private static readonly string[] CheckIds =
    {
        "runtime_files", "av_guard", "ports_and_stale", "gateway_local", "agent_online", "signaling_health", "firewall_direct",
    };

    internal static RedactedDiagnosticReport Create(IEnumerable<RemoteDiagnosticCheck> checks,
        IReadOnlyDictionary<string, RecoveryStatus> recovery) =>
        new(1, DateTimeOffset.UtcNow.ToString("O"),
            checks.Where(check => CheckIds.Contains(check.Id) && check.Status is "ok" or "warn" or "fail" or "info")
                .Select(check => new ReportCheck(check.Id, check.Status)).ToArray(),
            new[] { (Id: "gateway", Name: LocalServicesManager.GatewayService), (Id: "agent", Name: LocalServicesManager.AgentService) }
                .Where(service => recovery.ContainsKey(service.Name)).Select(service =>
                {
                    var state = recovery[service.Name];
                    return new ReportRecovery(service.Id, state.Attempts, state.HealthySince.HasValue,
                        state.Attempts >= RecoveryStatus.MaxAttempts && state.UnhealthyProbes >= 2);
                }).ToArray());

    internal string ToJson() => JsonSerializer.Serialize(this, new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    });

    internal sealed record ReportCheck(string Id, string Status);
    internal sealed record ReportRecovery(string Service, int Attempts, bool LocalApiReady, bool AutomaticRetriesExhausted);
}
