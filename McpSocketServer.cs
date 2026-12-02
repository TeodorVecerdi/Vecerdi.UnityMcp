#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Vecerdi.UnityMcp;

/// <summary>
/// The editor's WebSocket server, on the runtime's own <see cref="WebSocket"/> (#678). websocket-sharp, which this
/// replaces, dispatched a message that arrived during its open handshake through delegate <c>BeginInvoke</c>, which
/// CoreCLR does not support, so a fresh editor dropped the bridge's first connection. A <see cref="TcpListener"/> on
/// loopback, a hand-written HTTP upgrade and <see cref="WebSocket.CreateFromStream(Stream, bool, string, TimeSpan)"/>
/// (the overload netstandard 2.1 has, implemented on Unity's Mono and on CoreCLR) do the same job on both runtimes.
/// </summary>
/// <remarks>
/// <para>
/// Free of Unity references so the bridge's tests can run it against the real client. Every loop runs on the thread
/// pool and never resumes on the caller's synchronization context: the editor starts the server on the main thread,
/// and a continuation queued there would hold the unloading code alive or deadlock a stop that waits for it.
/// </para>
/// <para>
/// Messages reach the handler on a pool thread. <see cref="McpSocketConnection.Send"/> only queues: one loop per
/// connection writes the queue in order, so the main thread never waits on a socket.
/// </para>
/// </remarks>
internal sealed class McpSocketServer {
    /// <summary>The largest message accepted from a client; a bigger one closes the connection with 1009.</summary>
    public const int MaxMessageBytes = 16 * 1024 * 1024;

    private const int MaxHandshakeBytes = 8 * 1024;
    private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private readonly Action<McpSocketConnection, string> m_OnMessage;
    private readonly ILogger m_Logger;
    private readonly byte[]? m_Token;
    private readonly List<TcpListener> m_Listeners = new();
    private readonly List<Task> m_AcceptLoops = new();
    private readonly ConcurrentDictionary<McpSocketConnection, byte> m_Connections = new();
    private readonly CancellationTokenSource m_Stopping = new();
    private Task? m_Stopped;

    /// <param name="token">
    /// The bearer token every client has to present (#679), published in the editor's discovery entry; null accepts
    /// any loopback client.
    /// </param>
    public McpSocketServer(int port, Action<McpSocketConnection, string> onMessage, ILogger logger, string? token) {
        Port = port;
        m_OnMessage = onMessage;
        m_Logger = logger;
        m_Token = token is null ? null : Encoding.UTF8.GetBytes(token);
    }

    public int Port { get; }

    /// <summary>Open WebSocket connections (handshakes in progress not counted).</summary>
    public int ConnectionCount => m_Connections.Keys.Count(static connection => connection.IsOpen);

    /// <summary>How long a client has to complete the HTTP upgrade before it is dropped.</summary>
    internal TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How long a stop waits for a connection's queued messages and close frame before aborting it.</summary>
    internal TimeSpan CloseTimeout { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Whether <paramref name="port"/> is free on every loopback address the server listens on. Probing only IPv4
    /// would call a port free that another editor holds on <c>::1</c>, where clients asking for <c>localhost</c> go
    /// first.
    /// </summary>
    public static bool IsPortAvailable(int port) {
        try {
            var listeners = Bind(port);
            foreach (var listener in listeners) listener.Stop();
            return listeners.Count > 0;
        } catch (SocketException) {
            return false;
        }
    }

    /// <summary>Listen on <c>::1</c> and <c>127.0.0.1</c>; throws if the port is taken on either.</summary>
    public void Start() {
        m_Listeners.AddRange(Bind(Port));
        if (m_Listeners.Count == 0) {
            throw new SocketException((int)SocketError.AddressNotAvailable);
        }

        foreach (var listener in m_Listeners) {
            m_AcceptLoops.Add(Task.Run(() => AcceptLoopAsync(listener)));
        }
    }

    private static List<TcpListener> Bind(int port) {
        var listeners = new List<TcpListener>();
        var addresses = Socket.OSSupportsIPv6 ? new[] { IPAddress.IPv6Loopback, IPAddress.Loopback } : new[] { IPAddress.Loopback };
        foreach (var address in addresses) {
            var listener = new TcpListener(address, port);
            try {
                listener.Start();
                listeners.Add(listener);
            } catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressNotAvailable or SocketError.AddressFamilyNotSupported) {
                // This address family isn't configured on the machine: listen on the other one only.
            } catch {
                foreach (var started in listeners) started.Stop();
                throw;
            }
        }

        return listeners;
    }

    /// <summary>
    /// Stop accepting, flush what each connection has queued, close it with "going away" and abort what doesn't close
    /// within <see cref="CloseTimeout"/>. Returns at once; the task completes when every loop has ended. Idempotent.
    /// </summary>
    public Task StopAsync() {
        lock (m_Connections) {
            if (m_Stopped is not null) return m_Stopped;

            m_Stopping.Cancel();
            foreach (var listener in m_Listeners) listener.Stop();

            var closing = m_Connections.Keys.Select(connection => connection.CloseAsync(WebSocketCloseStatus.EndpointUnavailable, "server stopping", CloseTimeout));
            return m_Stopped = Task.WhenAll(m_AcceptLoops.Concat(closing));
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener) {
        while (!m_Stopping.IsCancellationRequested) {
            TcpClient client;
            try {
                // No token on this overload: StopAsync stops the listener, which ends the wait with an exception.
                client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
            } catch (Exception ex) when (ex is ObjectDisposedException or SocketException or InvalidOperationException) {
                if (!m_Stopping.IsCancellationRequested) m_Logger.LogWarning(ex, "Accepting MCP connections on {Endpoint} failed", listener.LocalEndpoint);
                return;
            }

            // Bound to loopback only, so this never fires; it covers a listener widened by mistake.
            if (client.Client.RemoteEndPoint is not IPEndPoint { Address: var remote } || !IPAddress.IsLoopback(remote)) {
                m_Logger.LogWarning("Refused an MCP connection from {Remote}, which is not a loopback address", client.Client.RemoteEndPoint);
                client.Dispose();
                continue;
            }

            var connection = new McpSocketConnection(this, client);
            lock (m_Connections) {
                if (m_Stopped is not null) {
                    client.Dispose();
                    return;
                }

                m_Connections[connection] = 0;
            }

            // The task owns the connection from here: RunConnectionAsync disposes it when its loops have ended.
#pragma warning disable CA2025
            _ = Task.Run(() => RunConnectionAsync(connection));
#pragma warning restore CA2025
        }
    }

    private async Task RunConnectionAsync(McpSocketConnection connection) {
        try {
            await connection.RunAsync().ConfigureAwait(false);
        } catch (Exception ex) {
            m_Logger.LogWarning(ex, "MCP connection failed");
        } finally {
            m_Connections.TryRemove(connection, out _);
            connection.Dispose();
        }
    }

    internal void OnMessage(McpSocketConnection connection, string message) {
        try {
            m_OnMessage(connection, message);
        } catch (Exception ex) {
            m_Logger.LogError(ex, "The MCP message handler threw");
        }
    }

    internal ILogger Logger => m_Logger;
    internal byte[]? Token => m_Token;
    internal CancellationToken Stopping => m_Stopping.Token;

    /// <summary>
    /// Read the client's upgrade request and answer it. Returns the response to send, and whether it switches
    /// protocols. Pure, for tests.
    /// </summary>
    /// <param name="token">The UTF-8 bearer token the request has to carry, or null when none is required.</param>
    internal static (string Response, bool Accepted) Handshake(string request, byte[]? token) {
        var lines = request.Split(new[] { "\r\n" }, StringSplitOptions.None);
        var requestLine = lines[0].Split(' ');
        if (requestLine.Length != 3 || requestLine[0] != "GET" || !requestLine[2].StartsWith("HTTP/1.1", StringComparison.Ordinal)) {
            return (Status("400 Bad Request"), false);
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1)) {
            if (line.Length == 0) break;
            var colon = line.IndexOf(':');
            if (colon <= 0) return (Status("400 Bad Request"), false);
            headers[line.Substring(0, colon).Trim()] = line.Substring(colon + 1).Trim();
        }

        // Browsers always send Origin; the bridge never does. Refusing it keeps web pages from reaching a server that
        // runs arbitrary code (invoke_managed_method) through the user's browser.
        if (headers.ContainsKey("Origin")) return (Status("403 Forbidden"), false);

        // Checked before anything else about the request, so a client without the token learns nothing more.
        if (token is not null && !HasBearerToken(headers, token)) {
            return (Status("401 Unauthorized", "WWW-Authenticate: Bearer\r\n"), false);
        }

        if (requestLine[1] != "/") return (Status("404 Not Found"), false);

        if (!headers.TryGetValue("Upgrade", out var upgrade) || !HasToken(upgrade, "websocket")
            || !headers.TryGetValue("Connection", out var connection) || !HasToken(connection, "upgrade")
            || !headers.TryGetValue("Sec-WebSocket-Key", out var key) || !IsValidKey(key)) {
            return (Status("400 Bad Request"), false);
        }

        if (!headers.TryGetValue("Sec-WebSocket-Version", out var version) || version != "13") {
            return (Status("426 Upgrade Required", "Sec-WebSocket-Version: 13\r\n"), false);
        }

        // RFC 6455 defines Sec-WebSocket-Accept as a SHA-1 digest; it is not a security use.
#pragma warning disable CA5350
        using var sha1 = SHA1.Create();
#pragma warning restore CA5350
        var accept = Convert.ToBase64String(sha1.ComputeHash(Encoding.ASCII.GetBytes(key + WebSocketGuid)));
        return ("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                $"Sec-WebSocket-Accept: {accept}\r\n\r\n", true);

        static string Status(string status, string extraHeaders = "") =>
            $"HTTP/1.1 {status}\r\n{extraHeaders}Content-Length: 0\r\nConnection: close\r\n\r\n";

        static bool HasToken(string value, string token) =>
            value.Split(',').Any(part => string.Equals(part.Trim(), token, StringComparison.OrdinalIgnoreCase));

        static bool HasBearerToken(Dictionary<string, string> headers, byte[] expected) {
            if (!headers.TryGetValue("Authorization", out var authorization)) return false;
            const string scheme = "Bearer ";
            if (!authorization.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) return false;
            var presented = Encoding.UTF8.GetBytes(authorization.Substring(scheme.Length).Trim());
            return CryptographicOperations.FixedTimeEquals(presented, expected);
        }

        static bool IsValidKey(string value) {
            try {
                return Convert.FromBase64String(value).Length == 16;
            } catch (FormatException) {
                return false;
            }
        }
    }

    /// <summary>Read the upgrade request: bytes up to the blank line, at most <see cref="MaxHandshakeBytes"/>.</summary>
    internal static async Task<string?> ReadHandshakeAsync(Stream stream) {
        var buffer = new byte[MaxHandshakeBytes];
        var length = 0;
        while (length < buffer.Length) {
            var read = await stream.ReadAsync(buffer.AsMemory(length), CancellationToken.None).ConfigureAwait(false);
            if (read == 0) return null;
            length += read;

            var end = IndexOfHeaderEnd(buffer, length);
            if (end >= 0) {
                // A client may not send frames before it has the 101; trailing bytes mean it isn't a WebSocket client.
                return end == length ? Encoding.ASCII.GetString(buffer, 0, end) : null;
            }
        }

        return null;
    }

    private static int IndexOfHeaderEnd(byte[] buffer, int length) {
        for (var i = 3; i < length; i++) {
            if (buffer[i - 3] == '\r' && buffer[i - 2] == '\n' && buffer[i - 1] == '\r' && buffer[i] == '\n') return i + 1;
        }

        return -1;
    }
}

/// <summary>One client of <see cref="McpSocketServer"/>: its handshake, receive loop and ordered send queue.</summary>
internal sealed class McpSocketConnection : IDisposable {
    private readonly McpSocketServer m_Server;
    private readonly TcpClient m_Client;
    private readonly ConcurrentQueue<string> m_Outgoing = new();
    // Never disposed: Send and CloseAsync can still release it from other threads after the send loop has ended, and
    // it holds no handle to free while nothing reads AvailableWaitHandle.
#pragma warning disable CA2213
    private readonly SemaphoreSlim m_OutgoingSignal = new(0);
#pragma warning restore CA2213
    private readonly TaskCompletionSource<bool> m_Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WebSocket? m_Socket;
    private volatile bool m_Closing;
    private WebSocketCloseStatus m_CloseStatus = WebSocketCloseStatus.NormalClosure;
    private string m_CloseDescription = "";
    private TimeSpan m_CloseTimeout = TimeSpan.FromMilliseconds(500);

    internal McpSocketConnection(McpSocketServer server, TcpClient client) {
        m_Server = server;
        m_Client = client;
    }

    public bool IsOpen => m_Socket?.State == WebSocketState.Open && !m_Closing;

    /// <summary>Queue a text message. Never blocks; dropped once the connection is closing.</summary>
    public bool Send(string text) {
        if (m_Closing) return false;
        m_Outgoing.Enqueue(text);
        m_OutgoingSignal.Release();
        return true;
    }

    internal async Task RunAsync() {
        var stream = m_Client.GetStream();

        // Mono's socket reads ignore a cancellation token once started, so the timeout closes the socket instead.
        string? request;
        using (new Timer(static state => ((TcpClient)state!).Dispose(), m_Client, m_Server.HandshakeTimeout, Timeout.InfiniteTimeSpan)) {
            try {
                request = await McpSocketServer.ReadHandshakeAsync(stream).ConfigureAwait(false);
            } catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException) {
                m_Server.Logger.LogDebug("An MCP client sent no complete upgrade request in time: {Message}", ex.Message);
                return;
            }
        }

        if (request is null) return;

        var (response, accepted) = McpSocketServer.Handshake(request, m_Server.Token);
        var responseBytes = Encoding.ASCII.GetBytes(response);
        try {
            await stream.WriteAsync(responseBytes.AsMemory(), CancellationToken.None).ConfigureAwait(false);
        } catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException) {
            return; // The handshake timeout closed the socket as the request completed.
        }

        if (!accepted) {
            m_Server.Logger.LogWarning("Refused an MCP connection: {Status}", response.Substring(0, response.IndexOf('\r')));
            return;
        }

        // No keepalive: on loopback it detects nothing, and Mono's implementation pings from a timer it never stops.
        m_Socket = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.Zero);
        var sending = Task.Run(SendLoopAsync);

        // A stop that began during the handshake found no socket to close; close this one now, through the send loop.
        if (m_Server.Stopping.IsCancellationRequested) {
            BeginClose(WebSocketCloseStatus.EndpointUnavailable, "server stopping", TimeSpan.FromMilliseconds(500));
        } else {
            m_Server.Logger.LogDebug("MCP client connected. Connections: {Count}", m_Server.ConnectionCount);
        }

        try {
            await ReceiveLoopAsync(m_Socket).ConfigureAwait(false);
        } finally {
            // However receiving ended, let the send loop flush and close, then wait for it.
            BeginClose(m_CloseStatus, m_CloseDescription, m_CloseTimeout);
            await sending.ConfigureAwait(false);
            m_Server.Logger.LogDebug("MCP client disconnected.");
        }
    }

    private async Task ReceiveLoopAsync(WebSocket socket) {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (socket.State == WebSocketState.Open) {
            ValueWebSocketReceiveResult result;
            try {
                result = await socket.ReceiveAsync(buffer.AsMemory(), CancellationToken.None).ConfigureAwait(false);
            } catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or IOException or OperationCanceledException) {
                // The client went away without a close frame (the bridge aborts its socket when it disconnects), or a
                // stop aborted ours.
                m_Server.Logger.LogDebug("MCP connection ended without a close handshake: {Message}", ex.Message);
                return;
            }

            if (result.MessageType == WebSocketMessageType.Close) return;

            if (message.Length + result.Count > McpSocketServer.MaxMessageBytes) {
                m_Server.Logger.LogWarning("Closing an MCP connection that sent a message over {Max} bytes", McpSocketServer.MaxMessageBytes);
                m_CloseStatus = WebSocketCloseStatus.MessageTooBig;
                m_CloseDescription = "message too big";
                return;
            }

            message.Write(buffer.AsSpan(0, result.Count));
            if (!result.EndOfMessage) continue;

            if (result.MessageType == WebSocketMessageType.Text) {
                m_Server.OnMessage(this, Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length));
            }

            message.SetLength(0);
        }
    }

    private async Task SendLoopAsync() {
        var socket = m_Socket!;
        try {
            while (true) {
                await m_OutgoingSignal.WaitAsync().ConfigureAwait(false);
                while (m_Outgoing.TryDequeue(out var text)) {
                    var bytes = Encoding.UTF8.GetBytes(text);
                    await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None).ConfigureAwait(false);
                }

                if (m_Closing) break;
            }

            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived) {
                using var timeout = new CancellationTokenSource(m_CloseTimeout);
                await socket.CloseOutputAsync(m_CloseStatus, m_CloseDescription, timeout.Token).ConfigureAwait(false);
            }
        } catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or IOException or OperationCanceledException) {
            m_Server.Logger.LogDebug("Sending on an MCP connection failed: {Message}", ex.Message);
        } finally {
            // Ends the receive loop if it is still waiting, and drops the TCP connection.
            socket.Abort();
            m_Client.Dispose();
            m_Finished.TrySetResult(true);
        }
    }

    private void BeginClose(WebSocketCloseStatus status, string description, TimeSpan timeout) {
        if (m_Closing) return;
        m_CloseStatus = status;
        m_CloseDescription = description;
        m_CloseTimeout = timeout;
        m_Closing = true;
        m_OutgoingSignal.Release();
    }

    /// <summary>Flush queued messages, send a close frame and abort; completes when the connection is gone.</summary>
    internal Task CloseAsync(WebSocketCloseStatus status, string description, TimeSpan timeout) {
        if (m_Socket is null) {
            // Still in the handshake: nothing to flush.
            m_Client.Dispose();
            return Task.CompletedTask;
        }

        BeginClose(status, description, timeout);
        return m_Finished.Task;
    }

    public void Dispose() {
        m_Socket?.Dispose();
        m_Client.Dispose();
    }
}
