using System;
using System.IO;
using System.Text.Json;

namespace NexDesk.App.Services;

internal sealed record ServiceConfig(
    string Directory, string AgentDirectory, string ServerUrl, string? OwnerToken, bool Isolated, string? FileServer);

internal static class DesktopSignalingConfig
{
    private static string? HostedServer => Clean(Environment.GetEnvironmentVariable("NEXDESK_HOSTED_SERVER"));
    private const string LegacyLocalServer = "ws://127.0.0.1:18790/ws";

    internal static ServiceConfig Read(string runtimeRoot)
    {
        var directory = Path.GetFullPath(Clean(Environment.GetEnvironmentVariable("NEXDESK_CONFIG_DIR")) ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nexdesk"));
        var agentDirectory = Path.GetFullPath(Clean(Environment.GetEnvironmentVariable("NEXDESK_AGENT_DATA_DIR")) ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NexDesk", "agent"), runtimeRoot);
        return Resolve(directory, agentDirectory, Clean(Environment.GetEnvironmentVariable("NEXDESK_SERVER")),
            Clean(Environment.GetEnvironmentVariable("NEXDESK_OWNER_TOKEN")), HostedServer);
    }

    internal static ServiceConfig Resolve(string directory, string agentDirectory, string? explicitServer, string? environmentToken, string? hostedServer = null)
    {
        var original = ReadFile(directory);
        var url = explicitServer ?? original.Url;
        var isolated = Path.Combine(directory, "desktop-hosted");
        if (url == null && !File.Exists(Path.Combine(isolated, "config.json")) &&
            (original.HasIdentity || environmentToken != null || HasAgentIdentity(agentDirectory)))
            url = LegacyLocalServer;
        if (url == null || (SameServer(url, hostedServer) && !SameServer(original.Url, hostedServer)))
        {
            // Keep unbound controller credentials, saved hosts and device trust in their original profile.
            var profile = ReadFile(isolated);
            if (explicitServer != null && profile.Url != null && !SameServer(profile.Url, explicitServer))
            {
                isolated = Path.Combine(isolated, "explicit-official");
                profile = ReadFile(isolated);
            }
            url = Validate(explicitServer ?? profile.Url ?? hostedServer ?? LegacyLocalServer);
            return new(isolated, Path.Combine(isolated, "agent"), url,
                SameServer(profile.Url, url) ? profile.Token : null, true, profile.Url);
        }

        url = Validate(url);
        return new(directory, agentDirectory, url, ResolveToken(original, url, environmentToken, explicitServer, hostedServer), false, original.Url);
    }

    internal static ServiceConfig Refresh(ServiceConfig active, string? currentGatewayUrl = null)
    {
        var profile = ReadFile(active.Directory);
        var url = Validate(currentGatewayUrl ?? (profile.Url != active.FileServer ? profile.Url : null) ?? active.ServerUrl);
        var environmentUrl = Clean(Environment.GetEnvironmentVariable("NEXDESK_SERVER"));
        var environmentToken = active.Isolated ? null : Clean(Environment.GetEnvironmentVariable("NEXDESK_OWNER_TOKEN"));
        return active with
        {
            ServerUrl = url,
            FileServer = profile.Url,
            OwnerToken = active.Isolated && !SameServer(profile.Url, url) ? null :
                ResolveToken(profile, url, environmentToken, environmentUrl, HostedServer),
        };
    }

    internal static void Prepare(ServiceConfig config)
    {
        if (!config.Isolated) return;
        Directory.CreateDirectory(config.Directory);
        var path = Path.Combine(config.Directory, "config.json");
        if (File.Exists(path)) return;
        // The legacy Gateway would otherwise use its development token for an empty profile.
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, "{\"ownerToken\":null}");
            try { File.Move(temporary, path); }
            catch (IOException) when (File.Exists(path)) { }
        }
        finally { File.Delete(temporary); }
    }

    internal static bool SameServer(string? first, string? second) =>
        Uri.TryCreate(first, UriKind.Absolute, out var a) && Uri.TryCreate(second, UriKind.Absolute, out var b) &&
        a.Scheme == b.Scheme && a.Host == b.Host && a.Port == b.Port &&
        (a.AbsolutePath == "/" ? "/ws" : a.AbsolutePath) == (b.AbsolutePath == "/" ? "/ws" : b.AbsolutePath) &&
        a.Query == b.Query;

    private static string? ResolveToken(FileConfig profile, string url, string? environmentToken, string? environmentUrl, string? hostedServer)
    {
        if (profile.SignedOut) return null;
        var saved = SameServer(profile.Url, url) ? profile.Token : null;
        if (saved?.StartsWith("nxa_", StringComparison.Ordinal) == true) return saved;
        bool environmentMatches = SameServer(environmentUrl, url) ||
            environmentUrl == null && !SameServer(url, hostedServer);
        return (environmentMatches ? environmentToken : null) ?? saved ??
            (profile.Url == null && !SameServer(url, hostedServer) ? profile.Token : null);
    }

    private static string Validate(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var server) || server.Scheme is not ("ws" or "wss") ||
            server.Host.Length == 0 || server.UserInfo.Length > 0 || server.Fragment.Length > 0)
            throw new InvalidOperationException("NexDesk 信令地址必须是有效的 ws:// 或 wss:// 地址。");
        return url;
    }

    private static FileConfig ReadFile(string directory)
    {
        var path = Path.Combine(directory, "config.json");
        try
        {
            using var config = JsonDocument.Parse(File.ReadAllText(path));
            var value = config.RootElement;
            var url = value.TryGetProperty("serverUrl", out var server) && server.ValueKind == JsonValueKind.String
                ? Clean(server.GetString()) : null;
            value.TryGetProperty("ownerToken", out var token);
            string? owner = token.ValueKind == JsonValueKind.String ? Clean(token.GetString()) : null;
            bool hasIdentity = owner != null ||
                value.TryGetProperty("controllerId", out var controller) && controller.ValueKind == JsonValueKind.String ||
                value.TryGetProperty("savedHosts", out var hosts) && hosts.ValueKind == JsonValueKind.Array && hosts.GetArrayLength() > 0 ||
                value.TryGetProperty("mode", out var mode) && mode.ValueKind == JsonValueKind.String && mode.GetString() == "owned";
            return new(url, owner, token.ValueKind == JsonValueKind.Null, hasIdentity);
        }
        catch (FileNotFoundException) { return new(null, null, false, false); }
        catch (DirectoryNotFoundException) { return new(null, null, false, false); }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException)
        {
            throw new InvalidOperationException("无法读取 NexDesk 信令配置，请检查 config.json 是否为有效的 JSON 对象。", error);
        }
    }

    private static bool HasAgentIdentity(string directory) =>
        File.Exists(Path.Combine(directory, "identity.json")) || File.Exists(Path.Combine(directory, "trusted-controllers.json"));

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private sealed record FileConfig(string? Url, string? Token, bool SignedOut, bool HasIdentity);
}
