using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Unity.Scripting.LifecycleManagement;
using UnityEditor;
using UnityEditor.Compilation;
using Vecerdi.Extensions.Lifetime;
using Vecerdi.Extensions.UnityCore.Logging;
using Vecerdi.UnityMcp.Commands;
using Vecerdi.UnityMcp.Protocol;

namespace Vecerdi.UnityMcp;

/// <summary>
/// WebSocket server that handles MCP requests in the Unity Editor.
/// </summary>
[InitializeOnLoad]
[NoAutoStaticsCleanup]
public sealed class McpEditorServer {
    private static McpEditorServer? s_Instance;

    public static McpEditorServer Instance => s_Instance ??= new McpEditorServer();
    public static bool IsRunning => s_Instance?.m_IsRunning ?? false;
    public static int Port => s_Instance?.m_Port ?? 0;
    public static int ConnectionCount => s_Instance?.m_Server?.ConnectionCount ?? 0;

    /// <summary>Lifecycle state advertised in the discovery file (<see cref="EditorInstanceState"/>).</summary>
    public static string AdvertisedState => s_Instance?.m_AdvertisedState ?? EditorInstanceState.Ready;

    /// <summary>Console entries currently held for <c>get_logs</c>, and how many were dropped since startup.</summary>
    public static (int Count, int Dropped) LogBufferStats => s_Instance is { } server ? (server.m_LogBuffer.Count, server.m_LogBuffer.DroppedSinceStart) : (0, 0);

    /// <summary>Every registered command handler, for display; those implementing <see cref="IMcpToolProvider"/> are exposed to agents as tools.</summary>
    public static IEnumerable<IMcpCommandHandler> RegisteredHandlers => s_Instance?.m_Commands.Handlers ?? [];

    private readonly McpCommandRegistry m_Commands = new();
    private readonly LogBuffer m_LogBuffer = new();
    private readonly ConcurrentQueue<(McpRequest Request, Action<McpResponse> SendResponse)> m_PendingRequests = new();
    private readonly ILogger<McpEditorServer> m_Logger = Loggers.For<McpEditorServer>();

    private McpSocketServer? m_Server;
    private bool m_IsRunning;
    private int m_Port;
    private string m_AdvertisedState = EditorInstanceState.Ready;
    private int m_CompilationErrorCount;

    private static readonly JsonSerializerOptions s_JsonOptions = new() {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    static McpEditorServer() {
        // Asset import workers (Unity 6.3+) are full editor instances: they load the project's editor assemblies
        // and run [InitializeOnLoad] like the main editor does. A server started there would register itself in
        // the discovery file and evict the real editor's entry (same project path), so never start one.
        if (AssetDatabase.IsAssetImportWorkerProcess()) {
            return;
        }

        // Test runs and invocation outcomes carried across the reload that just happened (#556), and the observer that
        // records every test run in the editor (#606).
        McpTestRunStore.Initialize();
        PendingInvocationRegistry.Initialize();

        // Auto-start on editor load - use both delayCall and update to ensure
        // server starts even if editor doesn't have focus
        EditorApplication.delayCall += TryStartServer;

        // Also try to start on update (will be a no-op if already running)
        // This ensures the server starts even when Unity doesn't have focus
        EditorApplication.update += OnEditorUpdate;

        // A code reload only suspends the server: the socket goes down but the discovery entry stays, flagged
        // 'reloading', so the stdio bridge can tell "wait a moment" from "the editor is gone". Quitting unregisters.
        CodeLifetime.OnStopping(nameof(McpEditorServer), static ending => {
            if (ending == CodeLifetimeEnd.Reload) {
                s_Instance?.m_LogBuffer.Dispose();
                s_Instance?.Suspend();
            } else {
                s_Instance?.Stop();
            }
        });

        // Advertise script compilation with its start time; the bridge uses it as the diagnostics marker when it
        // joins a compile it did not trigger. A compile with errors ends in 'ready' (no reload follows); a clean one
        // stays 'compiling' until the code lifetime's reload stop turns it into 'reloading', so a reloading entry
        // only carries a compilation start when that compile is what caused the reload.
        CompilationPipeline.compilationStarted += _ => s_Instance?.OnCompilationStarted();
        CompilationPipeline.assemblyCompilationFinished += (_, messages) => s_Instance?.OnAssemblyCompiled(messages);
        CompilationPipeline.compilationFinished += _ => s_Instance?.OnCompilationFinished();
    }

    private static bool s_StartupAttempted;

    private static void TryStartServer() {
        if (!IsRunning) {
            Instance.Start();
        }
    }

    private static void OnEditorUpdate() {
        // Process pending requests on main thread
        ProcessPendingRequests();

        // Record invocations that finished since the last update, while their results are fresh.
        PendingInvocationRegistry.Sweep();
        McpTestRunStore.OnEditorUpdate();

        // Try to start server if not yet started (handles case where editor wasn't focused)
        if (!s_StartupAttempted) {
            s_StartupAttempted = true;
            if (!IsRunning) {
                Instance.Start();
            }
        }
    }

    private McpEditorServer() {
        RegisterCommands();
    }

    private void RegisterCommands() {
        // unity.bridge.* - called by name from the bridge's native tools; renaming one breaks that bridge
        m_Commands.Register(new BridgeListToolsCommand(m_Commands)); // dynamic tool discovery (#243)
        m_Commands.Register(new BridgeRecompileCommand());
        m_Commands.Register(new BridgeGetCompilationStatusCommand());
        m_Commands.Register(new BridgeRefreshAssetsCommand());
        m_Commands.Register(new BridgeGetLogsCommand(m_LogBuffer));
        m_Commands.Register(new BridgeInvokeManagedMethodCommand());
        m_Commands.Register(new BridgeRunTestsCommand());
        m_Commands.Register(new BridgeGetTestRunStatusCommand());

        // Agent-facing tools (IMcpToolProvider) - reached through unity.bridge.listTools, so their command names are free to change
        m_Commands.Register(new GetLogsCommand(m_LogBuffer));
        m_Commands.Register(new ClearLogsCommand(m_LogBuffer, m_Logger));
        m_Commands.Register(new GetPlayModeStateCommand());
        m_Commands.Register(new SetPlayModeCommand());
        m_Commands.Register(new ExecuteMenuItemCommand());
        m_Commands.Register(new GetInvocationResultCommand());
        m_Commands.Register(new GetTestRunStatusCommand());
        m_Commands.Register(new CancelTestRunCommand());
    }

    public void Start(int port = -1) {
        if (m_IsRunning) {
            m_Logger.LogDebug("Server already running on port {Port}", m_Port);
            return;
        }

        var token = McpAccessToken.GetOrCreate();

        // If no port specified, use dynamic allocation
        if (port == -1) {
            port = EditorInstanceRegistry.RegisterInstance(token, m_Logger);
            if (port == -1) {
                m_Logger.LogError("Failed to allocate port for MCP server");
                return;
            }
        }

        m_Port = port;

        try {
            m_Server = new McpSocketServer(port, OnMessage, m_Logger, token);
            m_Server.Start();
            m_IsRunning = true;

            m_Logger.LogDebug("Server started on ws://localhost:{Port}/", port);
        } catch (Exception ex) {
            m_Logger.LogError(ex, "Failed to start server");
            m_IsRunning = false;
        }
    }

    /// <summary>Stops the server and removes this editor from the discovery file. For quitting.</summary>
    public void Stop() {
        if (!m_IsRunning) return;

        m_Logger.LogDebug("Stopping server...");
        EditorInstanceRegistry.UnregisterInstance(m_Port, m_Logger);
        StopServer();
        m_Logger.LogDebug("Server stopped");
    }

    /// <summary>Stops the server for a domain reload, leaving the discovery entry in place as 'reloading'.</summary>
    private void Suspend() {
        if (!m_IsRunning) return;

        m_Logger.LogDebug("Suspending server for domain reload...");
        var reloadFollowsCompilation = m_AdvertisedState == EditorInstanceState.Compiling;
        AdvertiseState(EditorInstanceState.Reloading, clearCompilationStartedAt: !reloadFollowsCompilation);
        StopServer();
    }

    private void OnCompilationStarted() {
        m_CompilationErrorCount = 0;
        AdvertiseState(EditorInstanceState.Compiling, DateTime.UtcNow);
    }

    private void OnAssemblyCompiled(CompilerMessage[] messages) {
        foreach (var message in messages) {
            if (message.type == CompilerMessageType.Error) {
                m_CompilationErrorCount++;
            }
        }
    }

    private void OnCompilationFinished() {
        // Errors mean no reload is coming, so the editor is usable again right away. A clean compile is followed
        // by a domain reload, which Suspend advertises; staying 'compiling' until then keeps the two states honest.
        if (m_CompilationErrorCount > 0) {
            AdvertiseState(EditorInstanceState.Ready);
        }
    }

    private void StopServer() {
        // Returns at once: connections flush their queued responses and close on the thread pool, and the code
        // lifetime waits for that (within its stop budget) before the code unloads.
        if (m_Server is { } server) {
            CodeLifetime.Track(nameof(McpEditorServer), server.StopAsync());
        }

        m_Server = null;
        m_IsRunning = false;
    }

    private void AdvertiseState(string state, DateTime? compilationStartedAt = null, bool clearCompilationStartedAt = false) {
        if (!m_IsRunning) return;
        m_AdvertisedState = state;
        EditorInstanceRegistry.UpdateState(m_Port, state, compilationStartedAt, clearCompilationStartedAt, m_Logger);
    }

    /// <summary>A text message from a client, on a pool thread: parse it and queue it for the main thread.</summary>
    private void OnMessage(McpSocketConnection connection, string message) {
        McpRequest? request;
        try {
            request = JsonSerializer.Deserialize<McpRequest>(message, s_JsonOptions);
        } catch (JsonException ex) {
            m_Logger.LogWarning(ex, "Failed to parse MCP request");
            var error = McpResponse.Fail("", McpErrorCodes.InvalidParams, $"Invalid JSON: {ex.Message}");
            connection.Send(JsonSerializer.Serialize(error, s_JsonOptions));
            return;
        }

        if (request is null) return;
        QueueRequest(request, response => connection.Send(JsonSerializer.Serialize(response, s_JsonOptions)));
    }

    internal void QueueRequest(McpRequest request, Action<McpResponse> sendResponse) {
        m_PendingRequests.Enqueue((request, sendResponse));
    }

    private static void ProcessPendingRequests() {
        if (s_Instance == null) return;

        // Process up to 10 requests per frame to avoid blocking
        for (var i = 0; i < 10 && s_Instance.m_PendingRequests.TryDequeue(out var item); i++) {
            var (request, sendResponse) = item;
            var response = s_Instance.m_Commands.Execute(request);
            sendResponse(response);
        }
    }
}
