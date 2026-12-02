using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using UnityMcp;

var builder = Host.CreateApplicationBuilder(args);

// Configure logging to stderr (MCP uses stdout for protocol messages)
builder.Logging.ClearProviders();
builder.Logging.AddConsole(options => {
    options.LogToStandardErrorThreshold = LogLevel.Trace;
});

// Set minimum log level based on environment
var logLevel = Environment.GetEnvironmentVariable("UNITY_MCP_LOG_LEVEL") switch {
    "debug" => LogLevel.Debug,
    "trace" => LogLevel.Trace,
    "warning" => LogLevel.Warning,
    "error" => LogLevel.Error,
    _ => LogLevel.Information,
};
builder.Logging.SetMinimumLevel(logLevel);

// Register the connection pool as a singleton. It lazily opens one connection per editor
// port, so multiple concurrent consumers of this bridge can each target a different editor.
builder.Services.AddSingleton(new UnityConnectionPool());

// Dynamic tool discovery (#243): editors advertise agent-facing tools via unity.bridge.listTools;
// the manager reconciles them into the server's tool collection whenever a connection (re)opens.
builder.Services.AddSingleton<DynamicToolManager>();

// Calls made with background: true (#555): read by their handle, and served as MCP tasks to clients that declare the
// tasks extension.
builder.Services.AddSingleton<BackgroundWork>();
builder.Services.AddOptions<McpServerOptions>().Configure<BackgroundWork>(McpTasksEndpoint.Register);

// Register MCP server with stdio transport and tools from this assembly
builder.Services
    .AddMcpServer()
    .WithStdioServerTransport()
    .WithToolsFromAssembly()
    .WithRequestFilters(filters => filters.AddCallToolFilter(next => async (request, ct) => {
        // A call that arrives before the startup discovery has found the editors' tools (a client that calls without
        // listing first) waits for it rather than failing with "Unknown tool".
        if (request.MatchedPrimitive is null && request.Params?.Name is { } name
            && request.Services?.GetService<DynamicToolManager>() is { } dynamicTools) {
            await dynamicTools.WaitForInitialDiscoveryAsync(TimeSpan.FromSeconds(10), ct);
            if (dynamicTools.TryGetRegistered(name, out var discovered)) {
                request.MatchedPrimitive = discovered;
            }
        }

        // Reject arguments a tool does not declare (#675): the SDK would drop them silently, so a misnamed filter or
        // port ran the call without it and reported success. An editor-advertised tool checks against its target
        // editor's own schema instead (#677), once it knows which editor that is.
        if (request.MatchedPrimitive is McpServerTool tool and not UnityProxyTool
            && ArgumentValidator.Validate(tool.ProtocolTool, request.Params?.Arguments) is { } error) {
            return ErrorResult(error);
        }

        try {
            return await next(request, ct);
        } catch (Exception ex) when (ex is not McpProtocolException && !(ex is OperationCanceledException && ct.IsCancellationRequested)) {
            // The SDK turns an escaped exception into "An error occurred invoking '<tool>'." and drops the message,
            // which is the only part that says what went wrong (a timeout, the editor closing the connection
            // mid-reload). Return it instead, and log it as the SDK would have.
            request.Services?.GetService<ILoggerFactory>()?.CreateLogger("UnityMcp.Tools")
                .LogError(ex, "Tool '{Tool}' threw", request.Params?.Name);
            return ErrorResult($"'{request.Params?.Name}' failed with {ex.GetType().Name}: {ex.Message}");
        }
    }));

var host = builder.Build();
host.Services.GetRequiredService<DynamicToolManager>().Attach();
await host.RunAsync();

static CallToolResult ErrorResult(string text) => new() { Content = [new TextContentBlock { Text = text }], IsError = true };
