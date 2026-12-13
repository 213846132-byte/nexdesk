using System.Text.Json;

namespace NexDesk.BootPresence;

internal static class PresenceProtocol
{
    internal static byte[] Registration(PresenceConfig config) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        type = "agent.register",
        mode = "owned",
        ownerToken = config.OwnerToken,
        deviceId = config.DeviceId,
        trustIdentity = config.TrustIdentity,
        name = config.Label,
        hostname = "boot-presence",
        platform = "win32",
        endpoints = Array.Empty<object>(),
        stream = new { apolloInstalled = false, steamInstalled = false },
        allowAssistCode = false,
    });

    internal static byte[] Heartbeat(string deviceId) =>
        JsonSerializer.SerializeToUtf8Bytes(new { type = "agent.heartbeat", deviceId });

    internal static bool IsRegistered(JsonElement message, string id) =>
        Field(message, "type") == "agent.registered" && Field(message, "deviceId") == id;

    internal static byte[]? RejectSession(JsonElement message)
    {
        if (Field(message, "type") != "session.direct_grant" ||
            Field(message, "sessionId") is not { Length: > 0 and <= 128 } sessionId)
            return null;
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "session.close",
            sessionId,
            reason = "boot_presence_only",
        });
    }

    private static string? Field(JsonElement message, string key) =>
        message.ValueKind == JsonValueKind.Object && message.TryGetProperty(key, out var field) &&
        field.ValueKind == JsonValueKind.String ? field.GetString() : null;
}
