using System.Text.Json;
using NexDesk.App.Services;
using Xunit;

namespace NexDesk.Windows.Tests;

public sealed class InviteStatusTests
{
    [Theory]
    [InlineData("busy", "ok")]
    [InlineData("disabled", "ok")]
    [InlineData("waiting", "warn")]
    [InlineData("locked", "warn")]
    [InlineData("ready", "warn")]
    public void OnlineRegistrationDoesNotProveInviteValidity(string assistState, string expected)
    {
        const string serverUrl = "ws://127.0.0.1:18790/ws";
        var gateway = JsonSerializer.SerializeToElement(new {serverUrl});
        var status = JsonSerializer.SerializeToElement(new {online=true,serverUrl,assistState});
        Assert.Equal(expected, RemoteDiagnostics.CheckAgent(status, gateway).Status);
    }

    [Theory]
    [InlineData(-3600, "warn")]
    [InlineData(3600, "ok")]
    public void DiagnosticsCheckExpiryWithoutPrintingCredentials(int seconds, string expected)
    {
        const string serverUrl = "ws://127.0.0.1:18790/ws";
        var gateway = JsonSerializer.SerializeToElement(new {serverUrl});
        var status = JsonSerializer.SerializeToElement(new {online=true,serverUrl,assistState="ready",assistCode="111-222-333",
            pin="541231",expiresAt=DateTimeOffset.UtcNow.AddSeconds(seconds).ToUnixTimeMilliseconds()});
        var result = RemoteDiagnostics.CheckAgent(status, gateway);
        Assert.Equal(expected, result.Status);
        Assert.DoesNotContain("541231",result.Detail);
        Assert.DoesNotContain("111-222-333",result.Detail);
    }
}
