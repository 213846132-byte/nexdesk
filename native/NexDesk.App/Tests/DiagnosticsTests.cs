using NexDesk.App.Services;
using Xunit;

namespace NexDesk.Windows.Tests;

public sealed class DiagnosticsTests
{
    [Fact]
    public void RepeatedCrashesExhaustAnIndependentBackoffBudget()
    {
        var now = DateTimeOffset.UtcNow;
        var state = new RecoveryStatus();
        for (int attempt = 0; attempt < RecoveryStatus.MaxAttempts; attempt++)
        {
            state = state.Observe(false, now);
            Assert.Null(state.RetryAt);
            state = state.Observe(false, now);
            Assert.Equal(now.AddSeconds(1 << attempt), state.RetryAt);
            Assert.False(state.CanRetry(now));
            now = state.RetryAt!.Value;
            Assert.True(state.CanRetry(now));
            state = state.RecordAttempt().Observe(true, now);
            Assert.Equal(attempt + 1, state.Attempts);
        }

        state = state.Observe(false, now).Observe(false, now);
        Assert.False(state.CanRetry(now.AddMinutes(5)));
        state = state.Observe(true, now).Observe(true, now.AddSeconds(31));
        Assert.Equal(0, state.Attempts);
    }

    [Fact]
    public void ExportContainsOnlyAllowedCheckAndRecoveryFields()
    {
        const string secret = "wss://127.0.0.1:9988/ws?token=secret";
        var report = RedactedDiagnosticReport.Create(new[]
        {
            new RemoteDiagnosticCheck("gateway_local", "C:\\Users\\Example\\diagnostics", "fail", secret, secret, secret, secret, secret),
            new RemoteDiagnosticCheck(secret, secret, "ok", secret),
            new RemoteDiagnosticCheck("agent_online", secret, secret, secret),
        }, new Dictionary<string, RecoveryStatus>
        {
            [LocalServicesManager.GatewayService] = new(4, 2),
            [LocalServicesManager.AgentService] = new(1, HealthySince: DateTimeOffset.UtcNow),
        });

        string json = report.ToJson();
        Assert.Single(report.Checks);
        Assert.Contains("\"gateway_local\"", json);
        Assert.Contains("\"automaticRetriesExhausted\": true", json);
        Assert.DoesNotContain("127.0.0.1", json);
        Assert.DoesNotContain("Users", json);
        Assert.DoesNotContain("secret", json);
    }

    [Fact]
    public void NativeStreamFirewallCheckReportsStateAndOneClickFix()
    {
        var ok = RemoteDiagnostics.CheckNativeStreamFirewall("ok");
        Assert.Equal("firewall_native_stream", ok.Id);
        Assert.Equal("ok", ok.Status);
        Assert.Null(ok.FixId);

        foreach (string state in new[] { "missing", "mismatch" })
        {
            var check = RemoteDiagnostics.CheckNativeStreamFirewall(state);
            Assert.Equal("firewall_native_stream", check.Id);
            Assert.Equal("warn", check.Status);
            Assert.Equal("allow_firewall_native_stream", check.FixId);
            Assert.Contains("NexDesk Native Stream Host UDP", check.Detail);
        }

        var unknown = RemoteDiagnostics.CheckNativeStreamFirewall(null);
        Assert.Equal("info", unknown.Status);
        Assert.Null(unknown.FixId);
    }
}
