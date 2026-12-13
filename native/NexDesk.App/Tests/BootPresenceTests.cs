using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using NexDesk.BootPresence;
using Xunit;

namespace NexDesk.Windows.Tests;

public sealed class BootPresenceTests
{
    [Theory]
    [InlineData(false, "wss://signaling.invalid/ws")]
    [InlineData(true, "ws://signaling.invalid/ws")]
    [InlineData(true, "wss://user:secret@signaling.invalid/ws")]
    [InlineData(true, "wss://signaling.invalid/ws?secret=1")]
    public void RequiresExplicitEnablementAndCredentialSafeEndpoint(bool enabled, string url)
    {
        Assert.Throws<InvalidOperationException>(() => ReadConfig(enabled, url));
    }

    [Fact]
    public void RegistrationHasDedicatedIdentityAndOmitsControlAndNetworkDetails()
    {
        var config = ReadConfig(true, "wss://signaling.invalid/ws");
        using var frame = JsonDocument.Parse(PresenceProtocol.Registration(config));
        var root = frame.RootElement;
        Assert.Equal("agent.register", root.GetProperty("type").GetString());
        Assert.Equal(config.DeviceId, root.GetProperty("deviceId").GetString());
        Assert.Equal(config.OwnerToken, root.GetProperty("ownerToken").GetString());
        Assert.False(root.GetProperty("allowAssistCode").GetBoolean());
        Assert.Equal(0, root.GetProperty("endpoints").GetArrayLength());
        Assert.False(root.TryGetProperty("macAddresses", out _));
        Assert.False(root.TryGetProperty("directControlPort", out _));
        Assert.False(root.TryGetProperty("trustedIds", out _));
    }

    [Theory]
    [InlineData("rpc.request")]
    [InlineData("video.frame")]
    [InlineData("assist.request")]
    [InlineData("trust.verify")]
    public void CommandAndSessionPayloadsAreIgnored(string type)
    {
        using var message = JsonDocument.Parse(JsonSerializer.Serialize(new { type, sessionId = "s_example" }));
        Assert.Null(PresenceProtocol.RejectSession(message.RootElement));
    }

    [Fact]
    public void SignalingGrantIsClosedWithoutReturningItsCredential()
    {
        using var message = JsonDocument.Parse("{\"type\":\"session.direct_grant\",\"sessionId\":\"sess_test\"," +
            "\"directToken\":\"secret-grant-token\"}");
        using var close = JsonDocument.Parse(PresenceProtocol.RejectSession(message.RootElement)!);
        Assert.Equal("session.close", close.RootElement.GetProperty("type").GetString());
        Assert.Equal("sess_test", close.RootElement.GetProperty("sessionId").GetString());
        Assert.DoesNotContain("secret-grant-token", close.RootElement.GetRawText());
    }

    [Fact]
    public async Task RegistersAndClosesAControlGrantOverTls()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        // Schannel needs a key handle that survives acquisition; this imports a disposable key without installing a certificate.
        using var certificate = new X509Certificate2(generated.Export(X509ContentType.Pfx), (string?)null,
            X509KeyStorageFlags.UserKeySet);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var config = ReadConfig(true, $"wss://127.0.0.1:{port}/ws");
            using var handler = PresenceClient.CreateTransport();
            handler.SslOptions.RemoteCertificateValidationCallback = (_, presented, _, _) =>
                presented?.GetCertHashString() == certificate.Thumbprint;
            using var http = new HttpClient(handler, disposeHandler: false);
            var server = ServeRegistrationAsync(listener, certificate, config.DeviceId, timeout.Token);
            var client = new PresenceClient(config, http).ConnectAndServeAsync(timeout.Token);
            await Task.WhenAll(server, client);
        }
        finally { listener.Stop(); }
    }

    private static async Task ServeRegistrationAsync(TcpListener listener, X509Certificate2 certificate, string deviceId,
        CancellationToken cancellationToken)
    {
        using var tcp = await listener.AcceptTcpClientAsync(cancellationToken);
        using var stream = new SslStream(tcp.GetStream());
        await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, cancellationToken);
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        Assert.Equal("GET /ws HTTP/1.1", await reader.ReadLineAsync().WaitAsync(cancellationToken));
        string? key = null;
        string? line;
        while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync().WaitAsync(cancellationToken)))
        {
            if (line.StartsWith("Sec-WebSocket-Key: ", StringComparison.OrdinalIgnoreCase)) key = line[19..].Trim();
        }
        Assert.NotNull(key);
        var proof = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(
            key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Accept: {proof}\r\n\r\n"),
            cancellationToken);
        using var socket = WebSocket.CreateFromStream(stream, true, null, Timeout.InfiniteTimeSpan);
        using var register = await ReceiveFrameAsync(socket, cancellationToken);
        Assert.Equal("agent.register", register.RootElement.GetProperty("type").GetString());
        Assert.Equal(deviceId, register.RootElement.GetProperty("deviceId").GetString());
        await SendFrameAsync(socket, new { type = "agent.registered", deviceId }, cancellationToken);
        await SendFrameAsync(socket, new { type = "session.direct_grant", sessionId = "sess_test" }, cancellationToken);
        using var close = await ReceiveFrameAsync(socket, cancellationToken);
        Assert.Equal("session.close", close.RootElement.GetProperty("type").GetString());
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "test complete", cancellationToken);
    }

    private static async Task<JsonDocument> ReceiveFrameAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var bytes = new byte[4096];
        int length = 0;
        ValueWebSocketReceiveResult part;
        do
        {
            part = await socket.ReceiveAsync(bytes.AsMemory(length), cancellationToken);
            Assert.Equal(WebSocketMessageType.Text, part.MessageType);
            length += part.Count;
            Assert.InRange(length, 1, bytes.Length - 1);
        } while (!part.EndOfMessage);
        return JsonDocument.Parse(bytes.AsMemory(0, length));
    }

    private static ValueTask SendFrameAsync(WebSocket socket, object frame, CancellationToken cancellationToken) =>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(frame).AsMemory(), WebSocketMessageType.Text, true, cancellationToken);

    private static PresenceConfig ReadConfig(bool enabled, string serverUrl)
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            enabled, serverUrl,
            ownerToken = "test-owner-token",
            deviceId = "boot-" + Guid.NewGuid(),
            trustIdentity = new string('a', 64),
            label = "Test workstation",
        }));
        return PresenceConfig.Parse(json.RootElement);
    }
}
