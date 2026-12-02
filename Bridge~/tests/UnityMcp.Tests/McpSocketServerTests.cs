using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Vecerdi.UnityMcp;
using Xunit;

namespace UnityMcp.Tests;

/// <summary>
/// The editor's WebSocket server (#678), linked from the plugin, against the bridge's real <see cref="UnityClient"/>.
/// The handler answers each request with its command as the result, the shape the editor's dispatch produces.
/// </summary>
public sealed class McpSocketServerTests {
    private const string Token = "test-token-0123456789abcdef";

    private static (McpSocketServer Server, int Port) StartServer(Action<McpSocketConnection, string>? onMessage = null, string? token = null) {
        var port = FreePort();
        var server = new McpSocketServer(port, onMessage ?? Echo, NullLogger.Instance, token);
        server.Start();
        return (server, port);
    }

    private static void Echo(McpSocketConnection connection, string message) {
        using var request = JsonDocument.Parse(message);
        var id = request.RootElement.GetProperty("id").GetString();
        var command = request.RootElement.GetProperty("command").GetString();
        connection.Send(JsonSerializer.Serialize(new { id, success = true, result = command }));
    }

    private static int FreePort() {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    [Fact]
    public async Task FirstMessage_SentRightAfterConnecting_IsAnswered() {
        // The CoreCLR failure: websocket-sharp dropped a connection whose first message beat its OnOpen.
        var (server, port) = StartServer();
        try {
            for (var i = 0; i < 20; i++) {
                await using var client = new UnityClient($"ws://localhost:{port}/", TimeSpan.FromSeconds(5));
                await client.ConnectAsync();
                var response = await client.SendAsync("unity.test.first");
                Assert.Equal("unity.test.first", response.Result?.GetString());
            }
        } finally {
            await server.StopAsync();
        }
    }

    [Fact]
    public async Task SeveralClients_AreServedIndependently() {
        var (server, port) = StartServer();
        try {
            var clients = Enumerable.Range(0, 4).Select(_ => new UnityClient($"ws://localhost:{port}/", TimeSpan.FromSeconds(5))).ToList();
            await Task.WhenAll(clients.Select(c => c.ConnectAsync()));
            var responses = await Task.WhenAll(clients.SelectMany((c, i) => Enumerable.Range(0, 10).Select(j => c.SendAsync($"cmd.{i}.{j}"))));

            Assert.Equal(40, responses.Length);
            Assert.All(responses, r => Assert.True(r.Success));
            Assert.Equal(4, server.ConnectionCount);
            foreach (var client in clients) await client.DisposeAsync();
        } finally {
            await server.StopAsync();
        }
    }

    [Fact]
    public async Task ListensOnIPv6AndIPv4Loopback() {
        var (server, port) = StartServer();
        try {
            foreach (var host in new[] { "127.0.0.1", "[::1]" }) {
                await using var client = new UnityClient($"ws://{host}:{port}/", TimeSpan.FromSeconds(5));
                await client.ConnectAsync();
                Assert.True((await client.SendAsync("ping")).Success);
            }

            Assert.False(McpSocketServer.IsPortAvailable(port));
        } finally {
            await server.StopAsync();
        }

        Assert.True(McpSocketServer.IsPortAvailable(port));
    }

    [Fact]
    public async Task LargeResponse_ArrivesWhole() {
        var payload = new string('x', 3 * 1024 * 1024);
        var (server, port) = StartServer((connection, message) => {
            var id = JsonDocument.Parse(message).RootElement.GetProperty("id").GetString();
            connection.Send(JsonSerializer.Serialize(new { id, success = true, result = payload }));
        });
        try {
            await using var client = new UnityClient($"ws://localhost:{port}/", TimeSpan.FromSeconds(10));
            await client.ConnectAsync();
            var response = await client.SendAsync("big");
            Assert.Equal(payload.Length, response.Result?.GetString()?.Length);
        } finally {
            await server.StopAsync();
        }
    }

    [Fact]
    public async Task Stop_FlushesQueuedResponses_ThenClosesClients() {
        McpSocketServer? self = null;
        var (server, port) = StartServer((connection, message) => {
            Echo(connection, message);
            _ = self!.StopAsync(); // the reload starts right after the response is queued
        });
        self = server;

        await using var client = new UnityClient($"ws://localhost:{port}/", TimeSpan.FromSeconds(5));
        var lost = new TaskCompletionSource();
        client.ConnectionLost += () => lost.TrySetResult();
        await client.ConnectAsync();

        var response = await client.SendAsync("last");
        Assert.Equal("last", response.Result?.GetString());

        var stopped = server.StopAsync();
        Assert.Same(stopped, await Task.WhenAny(stopped, Task.Delay(2000)));
        Assert.Same(lost.Task, await Task.WhenAny(lost.Task, Task.Delay(2000)));
    }

    [Fact]
    public async Task Stop_WithASilentClientMidHandshake_CompletesPromptly() {
        var (server, port) = StartServer();
        using var silent = new TcpClient();
        await silent.ConnectAsync(IPAddress.Loopback, port);
        await Task.Delay(100);

        var stopped = server.StopAsync();
        Assert.Same(stopped, await Task.WhenAny(stopped, Task.Delay(2000)));
    }

    [Fact]
    public async Task SilentClient_IsDroppedAfterTheHandshakeTimeout() {
        var (server, port) = StartServer();
        server.HandshakeTimeout = TimeSpan.FromMilliseconds(200);
        try {
            using var silent = new TcpClient();
            await silent.ConnectAsync(IPAddress.Loopback, port);
            var stream = silent.GetStream();
            var read = stream.ReadAsync(new byte[1], 0, 1);
            Assert.Same(read, await Task.WhenAny(read, Task.Delay(3000)));
        } finally {
            await server.StopAsync();
        }
    }

    [Fact]
    public async Task OversizedMessage_ClosesTheConnection() {
        var (server, port) = StartServer();
        try {
            using var socket = new ClientWebSocket();
            await socket.ConnectAsync(new Uri($"ws://localhost:{port}/"), CancellationToken.None);
            var chunk = new byte[1024 * 1024];
            for (var i = 0; i <= McpSocketServer.MaxMessageBytes / chunk.Length; i++) {
                try {
                    await socket.SendAsync(chunk, WebSocketMessageType.Text, endOfMessage: false, CancellationToken.None);
                } catch (WebSocketException) {
                    break;
                }
            }

            var result = await socket.ReceiveAsync(new byte[64], new CancellationTokenSource(3000).Token);
            Assert.Equal(WebSocketMessageType.Close, result.MessageType);
            Assert.Equal(WebSocketCloseStatus.MessageTooBig, result.CloseStatus);
        } finally {
            await server.StopAsync();
        }
    }

    [Fact]
    public async Task BrowserOrigin_IsRefused() {
        var (server, port) = StartServer();
        try {
            using var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("Origin", "https://example.com");
            await Assert.ThrowsAnyAsync<WebSocketException>(() => socket.ConnectAsync(new Uri($"ws://localhost:{port}/"), CancellationToken.None));
        } finally {
            await server.StopAsync();
        }
    }

    [Theory]
    [InlineData("POST / HTTP/1.1\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n", "400")]
    [InlineData("GET / HTTP/1.1\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 8\r\n\r\n", "426")]
    [InlineData("GET / HTTP/1.1\r\nUpgrade: websocket\r\nConnection: keep-alive\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n", "400")]
    [InlineData("GET / HTTP/1.1\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: short\r\nSec-WebSocket-Version: 13\r\n\r\n", "400")]
    [InlineData("GET /other HTTP/1.1\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n", "404")]
    public void Handshake_RefusesMalformedRequests(string request, string status) {
        var (response, accepted) = McpSocketServer.Handshake(request, null);
        Assert.False(accepted);
        Assert.StartsWith($"HTTP/1.1 {status}", response);
    }

    [Fact]
    public void Handshake_AcceptsTheRfc6455Example() {
        // RFC 6455 section 1.3: this key yields this accept value.
        var (response, accepted) = McpSocketServer.Handshake(
            "GET / HTTP/1.1\r\nHost: localhost\r\nUpgrade: websocket\r\nConnection: keep-alive, Upgrade\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n", null);
        Assert.True(accepted);
        Assert.Contains("Sec-WebSocket-Accept: s3pPLMBiTxaQ9kYGzzhZRbK+xOo=\r\n", response);
    }

    private const string ValidUpgrade =
        "GET / HTTP/1.1\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n";

    [Theory]
    [InlineData(null)]
    [InlineData("Authorization: Bearer wrong-token\r\n")]
    [InlineData("Authorization: Basic dGVzdA==\r\n")]
    public void Handshake_WithoutTheToken_IsUnauthorized(string? authorization) {
        var (response, accepted) = McpSocketServer.Handshake(ValidUpgrade + authorization + "\r\n", Encoding.UTF8.GetBytes(Token));
        Assert.False(accepted);
        Assert.StartsWith("HTTP/1.1 401", response);
        Assert.Contains("WWW-Authenticate: Bearer\r\n", response);
    }

    [Fact]
    public void Handshake_ChecksTheTokenBeforeThePath() {
        var request = ValidUpgrade.Replace("GET / ", "GET /other ") + "\r\n";
        Assert.StartsWith("HTTP/1.1 401", McpSocketServer.Handshake(request, Encoding.UTF8.GetBytes(Token)).Response);
    }

    [Fact]
    public void Handshake_WithTheToken_Switches() {
        var (_, accepted) = McpSocketServer.Handshake(ValidUpgrade + $"Authorization: Bearer {Token}\r\n\r\n", Encoding.UTF8.GetBytes(Token));
        Assert.True(accepted);
    }

    [Fact]
    public async Task Client_WithTheToken_IsServed() {
        var (server, port) = StartServer(token: Token);
        try {
            await using var client = new UnityClient($"ws://localhost:{port}/", TimeSpan.FromSeconds(5), () => Token);
            await client.ConnectAsync();
            Assert.Equal("ok", (await client.SendAsync("ok")).Result?.GetString());
        } finally {
            await server.StopAsync();
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("stale-token")]
    public async Task Client_WithoutTheToken_GetsAnAuthenticationError(string? token) {
        var (server, port) = StartServer(token: Token);
        try {
            await using var client = new UnityClient($"ws://localhost:{port}/", TimeSpan.FromSeconds(5), () => token);
            var ex = await Assert.ThrowsAsync<UnityAuthenticationException>(() => client.ConnectAsync());
            Assert.Contains("refused the connection's access token", ex.Message);
        } finally {
            await server.StopAsync();
        }
    }
}
