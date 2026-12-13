using System.Text.Json;

namespace NexDesk.BootPresence;

internal sealed class PresenceConfig
{
    internal Uri Server { get; }
    internal string OwnerToken { get; }
    internal string DeviceId { get; }
    internal string TrustIdentity { get; }
    internal string Label { get; }

    private PresenceConfig(Uri server, string ownerToken, string deviceId, string trustIdentity, string label) =>
        (Server, OwnerToken, DeviceId, TrustIdentity, Label) = (server, ownerToken, deviceId, trustIdentity, label);

    internal static PresenceConfig Read(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length > 16_384) throw new InvalidOperationException("Invalid boot presence configuration.");
            using var reader = new StreamReader(file);
            using var json = JsonDocument.Parse(reader.ReadToEnd());
            return Parse(json.RootElement);
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("Unable to read the boot presence configuration.");
        }
    }

    internal static PresenceConfig Parse(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty("enabled", out var enabled) ||
            enabled.ValueKind != JsonValueKind.True)
            throw new InvalidOperationException("Boot presence has not been enabled by an administrator.");

        string token = Field(json, "ownerToken");
        string id = Field(json, "deviceId");
        string trust = Field(json, "trustIdentity");
        string label = Field(json, "label");
        if (!Uri.TryCreate(Field(json, "serverUrl"), UriKind.Absolute, out var server) || server.Scheme != "wss" ||
            server.Host.Length == 0 || server.UserInfo.Length > 0 || server.Fragment.Length > 0 || server.Query.Length > 0 ||
            token.Length is < 12 or > 2048 || token.Any(char.IsControl) ||
            !id.StartsWith("boot-", StringComparison.Ordinal) || !Guid.TryParseExact(id[5..], "D", out _) ||
            trust.Length != 64 || !trust.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') ||
            label.Length is < 1 or > 64 || label.Any(char.IsControl))
            throw new InvalidOperationException("Invalid boot presence configuration.");

        return new(server, token, id, trust, label + " (boot presence)");
    }

    private static string Field(JsonElement json, string key) =>
        json.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString()!.Trim() : "";
}
