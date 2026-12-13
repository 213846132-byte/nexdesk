using NexDesk.App.Services;
using Xunit;

namespace NexDesk.Windows.Tests;

public sealed class SignalingConfigTests : IDisposable
{
    private const string Hosted = "wss://signaling.example.com/ws";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "nexdesk-config-" + Guid.NewGuid().ToString("N"));
    private string AgentDirectory => Path.Combine(_directory, "legacy-agent");

    [Fact]
    public void CleanSetupDefaultsToLoopbackAndCanOptIntoHosted()
    {
        var local = DesktopSignalingConfig.Resolve(_directory, AgentDirectory, null, null);
        Assert.Equal("ws://127.0.0.1:18790/ws", local.ServerUrl);
        Assert.Null(local.OwnerToken);
        var config = DesktopSignalingConfig.Resolve(_directory, AgentDirectory, null, null, Hosted);
        Assert.Equal(Hosted, config.ServerUrl);
        Assert.Null(config.OwnerToken);
        Assert.NotEqual(AgentDirectory, config.AgentDirectory);

        DesktopSignalingConfig.Prepare(config);
        Assert.Equal("{\"ownerToken\":null}", File.ReadAllText(Path.Combine(config.Directory, "config.json")));
        Assert.False(File.Exists(Path.Combine(_directory, "config.json")));
        Assert.Equal(config, DesktopSignalingConfig.Resolve(_directory, AgentDirectory, null, null, Hosted));
    }

    [Fact]
    public void UnboundLegacyProfileStaysLocalAndHostedOverrideUsesAnSeparateProfile()
    {
        WriteConfig(_directory, "{\"controllerId\":\"legacy-controller\",\"ownerToken\":\"legacy-owner\"," +
            "\"savedHosts\":[{\"trustToken\":\"legacy-trust\"}]}");
        Directory.CreateDirectory(AgentDirectory);
        File.WriteAllText(Path.Combine(AgentDirectory, "identity.json"), "legacy-identity");

        var local = DesktopSignalingConfig.Resolve(_directory, AgentDirectory, null, null);
        Assert.Equal("ws://127.0.0.1:18790/ws", local.ServerUrl);
        Assert.Equal("legacy-owner", local.OwnerToken);
        Assert.Equal(AgentDirectory, local.AgentDirectory);

        var hosted = DesktopSignalingConfig.Resolve(_directory, AgentDirectory, Hosted, "legacy-environment-token", Hosted);
        DesktopSignalingConfig.Prepare(hosted);
        Assert.Null(hosted.OwnerToken);
        Assert.NotEqual(AgentDirectory, hosted.AgentDirectory);
        Assert.False(File.Exists(Path.Combine(hosted.AgentDirectory, "identity.json")));
        Assert.Contains("legacy-trust", File.ReadAllText(Path.Combine(_directory, "config.json")));
    }

    [Fact]
    public void SelfHostedConfigAndLaterGatewayConfigAreRespected()
    {
        WriteConfig(_directory, "{\"serverUrl\":\"wss://self.invalid/ws\",\"ownerToken\":\"nxa_self\"}");
        var explicitConfig = DesktopSignalingConfig.Resolve(_directory, AgentDirectory, null, null);
        Assert.Equal("wss://self.invalid/ws", explicitConfig.ServerUrl);
        Assert.Equal("nxa_self", explicitConfig.OwnerToken);

        var envOverride = DesktopSignalingConfig.Resolve(_directory, AgentDirectory, "wss://override.invalid/ws", "env-token");
        Assert.Equal("wss://override.invalid/ws", envOverride.ServerUrl);
        Assert.Equal("env-token", envOverride.OwnerToken);
        Assert.Equal(envOverride.ServerUrl, DesktopSignalingConfig.Refresh(envOverride).ServerUrl);

        WriteConfig(_directory, "{\"serverUrl\":\"wss://changed.invalid/ws\",\"ownerToken\":null}");
        var updated = DesktopSignalingConfig.Refresh(explicitConfig);
        Assert.Equal("wss://changed.invalid/ws", updated.ServerUrl);
        Assert.Null(updated.OwnerToken);
    }

    private static void WriteConfig(string directory, string json)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "config.json"), json);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
