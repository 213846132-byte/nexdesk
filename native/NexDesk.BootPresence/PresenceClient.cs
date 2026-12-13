using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NexDesk.BootPresence;

internal sealed class PresenceClient
{
    private static readonly HttpClient Http = new(CreateTransport());

    private readonly PresenceConfig _config;
    private readonly HttpClient _http;

    internal PresenceClient(PresenceConfig config, HttpClient? http = null) =>
        (_config, _http) = (config, http ?? Http);

    internal static SocketsHttpHandler CreateTransport() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
    };

    internal async Task RunAsync(CancellationToken stopping)
    {
        int delaySeconds = 2;
        while (!stopping.IsCancellationRequested)
        {
            var elapsed = Stopwatch.StartNew();
            try { await ConnectAndServeAsync(stopping); }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
            catch (Exception error) when (error is HttpRequestException or IOException or WebSocketException or
                JsonException or OperationCanceledException) { }

            if (elapsed.Elapsed >= TimeSpan.FromMinutes(1)) delaySeconds = 2;
            await Task.Delay(TimeSpan.FromSeconds(delaySeconds), stopping);
            delaySeconds = Math.Min(delaySeconds * 2, 60);
        }
    }

    internal async Task ConnectAndServeAsync(CancellationToken stopping)
    {
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        handshake.CancelAfter(TimeSpan.FromSeconds(10));
        using var response = await OpenSocketAsync(_config.Server, handshake.Token);
        using var socket = WebSocket.CreateFromStream(await response.Content.ReadAsStreamAsync(handshake.Token),
            isServer: false, subProtocol: null, keepAliveInterval: TimeSpan.FromSeconds(15));

        await SendAsync(socket, PresenceProtocol.Registration(_config), handshake.Token);
        var reply = await ReceiveAsync(socket, handshake.Token);
        if (!PresenceProtocol.IsRegistered(reply, _config.DeviceId))
            throw new WebSocketException("Boot presence registration was rejected.");

        // Refresh periodically so a silently broken network path cannot leave the worker stuck in a read.
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        connection.CancelAfter(TimeSpan.FromMinutes(10));
        var token = connection.Token;
        var read = ReceiveAsync(socket, token);
        var heartbeat = Task.Delay(TimeSpan.FromSeconds(15), token);
        try
        {
            while (true)
            {
                await Task.WhenAny(read, heartbeat);
                if (heartbeat.IsCompleted)
                {
                    await heartbeat;
                    await SendAsync(socket, PresenceProtocol.Heartbeat(_config.DeviceId), token);
                    heartbeat = Task.Delay(TimeSpan.FromSeconds(15), token);
                }
                if (read.IsCompleted)
                {
                    var frame = await read;
                    if (frame.ValueKind == JsonValueKind.Undefined) return;
                    if (PresenceProtocol.RejectSession(frame) is { } rejection)
                        await SendAsync(socket, rejection, token);
                    read = ReceiveAsync(socket, token);
                }
            }
        }
        finally
        {
            connection.Cancel();
            try { await read; }
            catch (Exception error) when (error is OperationCanceledException or IOException or WebSocketException or JsonException) { }
        }
    }

    private async Task<HttpResponseMessage> OpenSocketAsync(Uri url, CancellationToken cancellationToken)
    {
        string key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        // SHA-1 here is the digest required by the WebSocket handshake, separate from TLS.
        string expected = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(
            key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        using var request = new HttpRequestMessage(HttpMethod.Get, new UriBuilder(url) { Scheme = "https" }.Uri);
        request.Headers.Connection.Add("Upgrade");
        request.Headers.Upgrade.ParseAdd("websocket");
        request.Headers.Add("Sec-WebSocket-Key", key);
        request.Headers.Add("Sec-WebSocket-Version", "13");
        var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.SwitchingProtocols &&
            response.Headers.Connection.Contains("Upgrade", StringComparer.OrdinalIgnoreCase) &&
            response.Headers.Upgrade.Any(value => string.Equals(value.Name, "websocket", StringComparison.OrdinalIgnoreCase)) &&
            response.Headers.TryGetValues("Sec-WebSocket-Accept", out var accepts) && accepts.SequenceEqual(new[] { expected }))
            return response;
        response.Dispose();
        throw new WebSocketException("Boot presence could not establish a WebSocket.");
    }

    private static async Task SendAsync(WebSocket socket, byte[] message, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        await socket.SendAsync(message.AsMemory(), WebSocketMessageType.Text, true, deadline.Token);
    }

    private static async Task<JsonElement> ReceiveAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        int length = 0;
        while (length < buffer.Length)
        {
            var part = await socket.ReceiveAsync(buffer.AsMemory(length), cancellationToken);
            if (part.MessageType == WebSocketMessageType.Close) return default;
            if (part.MessageType != WebSocketMessageType.Text) break;
            length += part.Count;
            if (part.EndOfMessage)
            {
                using var json = JsonDocument.Parse(buffer.AsMemory(0, length));
                return json.RootElement.Clone();
            }
        }
        throw new WebSocketException("Unexpected boot presence message.");
    }
}
