using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace UnityMcp;

/// <summary>
/// One tool as one editor advertises it through <c>unity.bridge.listTools</c>: the command it maps to and its input
/// schema, with the bridge's <c>port</c> parameter added.
/// </summary>
public sealed class EditorToolDefinition {
    public EditorToolDefinition(string name, string description, string command, JsonElement inputSchema) {
        Name = name;
        Description = description;
        Command = command;
        Fingerprint = $"{name}\n{description}\n{command}\n{inputSchema.GetRawText()}";
        ProtocolTool = new Tool { Name = name, Description = description, InputSchema = InjectPortParameter(inputSchema) };
    }

    public string Name { get; }
    public string Description { get; }
    public string Command { get; }

    /// <summary>The definition as the client sees it, <c>port</c> included; also what arguments are checked against.</summary>
    public Tool ProtocolTool { get; }

    /// <summary>Identity of the definition, to tell a changed one from the same one advertised again.</summary>
    public string Fingerprint { get; }

    private static JsonElement InjectPortParameter(JsonElement schema) {
        var root = JsonNode.Parse(schema.GetRawText()) as JsonObject ?? new JsonObject { ["type"] = "object" };
        if (root["properties"] is not JsonObject properties) {
            root["properties"] = properties = new JsonObject();
        }

        properties["port"] = new JsonObject {
            ["type"] = "integer",
            ["description"] = UnityTools.PortParamDescription,
        };

        return JsonSerializer.SerializeToElement(root);
    }
}

/// <summary>
/// Discovers the tools Unity editors advertise (#243) and keeps each editor's own list (#677). Editors on different
/// plugin versions can advertise the same tool with a different command or schema, so a call resolves the definition
/// from its target editor's list, never from another editor's.
/// </summary>
/// <remarks>
/// <para>
/// The client sees one registered tool per name, the union over all editors. A name several editors offer is shown
/// with the definition of the lowest port that offers it, which changes only when that editor's own definition does,
/// so connecting another editor does not re-register anything. The SDK raises <c>notifications/tools/list_changed</c>
/// off collection changes; a refresh defers them into one.
/// </para>
/// <para>
/// Native (attributed) tools win name collisions: registration skips names that already exist.
/// </para>
/// </remarks>
public sealed class DynamicToolManager {
    private readonly UnityConnectionPool m_Pool;
    private readonly Func<McpServerPrimitiveCollection<McpServerTool>?> m_Collection;
    private readonly Func<IReadOnlyList<EditorInstance>> m_Editors;
    private readonly ILogger m_Logger;
    private readonly ConcurrentDictionary<int, IReadOnlyDictionary<string, EditorToolDefinition>> m_ByPort = new();
    private readonly ConcurrentDictionary<int, Task> m_Refreshing = new();
    private readonly Dictionary<string, UnityProxyTool> m_Registered = new(StringComparer.Ordinal);
    private readonly object m_ReconcileLock = new();
    private Task m_InitialDiscovery = Task.CompletedTask;

    public DynamicToolManager(UnityConnectionPool pool, IServiceProvider services, ILogger<DynamicToolManager> logger)
        : this(pool, () => services.GetRequiredService<IOptions<McpServerOptions>>().Value.ToolCollection, EditorDiscovery.GetAvailableEditors, logger) { }

    internal DynamicToolManager(UnityConnectionPool pool, Func<McpServerPrimitiveCollection<McpServerTool>?> collection,
                                Func<IReadOnlyList<EditorInstance>> editors, ILogger logger) {
        m_Pool = pool;
        m_Collection = collection;
        m_Editors = editors;
        m_Logger = logger;
    }

    public UnityConnectionPool Pool => m_Pool;

    /// <summary>The running editors, as the discovery file lists them.</summary>
    public IReadOnlyList<EditorInstance> GetEditors() => m_Editors();

    /// <summary>Subscribe to pool connection events and discover every running editor's tools. Call once at startup.</summary>
    public void Attach() {
        // Every (re)open, including the reconnect after a domain reload, may come with a changed tool set.
        m_Pool.ConnectionOpened += (port, connection) => _ = RefreshSafeAsync(port, connection);
        m_InitialDiscovery = DiscoverRunningEditorsAsync();
    }

    /// <summary>Wait until the startup discovery has finished, or <paramref name="timeout"/> has passed.</summary>
    public Task WaitForInitialDiscoveryAsync(TimeSpan timeout, CancellationToken ct) =>
        Task.WhenAny(m_InitialDiscovery, Task.Delay(timeout, ct));

    /// <summary>The registered tool for <paramref name="name"/>, if any editor offers it.</summary>
    public bool TryGetRegistered(string name, out UnityProxyTool tool) {
        lock (m_ReconcileLock) {
            return m_Registered.TryGetValue(name, out tool!);
        }
    }

    private async Task DiscoverRunningEditorsAsync() {
        // Best-effort: no editor running just means discovery waits for the first real connection.
        await Task.WhenAll(m_Editors().Select(async editor => {
            try {
                var connection = await m_Pool.AcquireAsync(editor.Port, CancellationToken.None);

                // Opening the connection started a refresh; wait for it. One that was already open did not.
                if (m_Refreshing.TryGetValue(editor.Port, out var refreshing)) {
                    await refreshing;
                } else if (!m_ByPort.ContainsKey(editor.Port)) {
                    await RefreshSafeAsync(editor.Port, connection);
                }
            } catch (Exception ex) {
                m_Logger.LogDebug(ex, "Initial tool discovery for the editor on port {Port} failed", editor.Port);
            }
        }));
    }

    private Task RefreshSafeAsync(int port, IUnityConnection unity) {
        var refresh = RunSafeAsync();
        m_Refreshing[port] = refresh;
        return refresh;

        async Task RunSafeAsync() {
            try {
                await RefreshAsync(port, unity, CancellationToken.None);
            } catch (Exception ex) {
                m_Logger.LogWarning(ex, "Tool discovery for the editor on port {Port} failed", port);
            }
        }
    }

    /// <summary>Fetch the editor's advertised tools, store them as that editor's list and update the registered tools.</summary>
    public async Task RefreshAsync(int port, IUnityConnection unity, CancellationToken ct) {
        var response = await unity.SendAsync("unity.bridge.listTools", null, ct);
        var definitions = new Dictionary<string, EditorToolDefinition>(StringComparer.Ordinal);

        if (response is { Success: true, Result: { } result } && result.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array) {
            foreach (var element in tools.EnumerateArray()) {
                var name = element.TryGetProperty("name", out var n) ? n.GetString() : null;
                var description = element.TryGetProperty("description", out var d) ? d.GetString() : null;
                var command = element.TryGetProperty("command", out var c) ? c.GetString() : null;
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(command) || !element.TryGetProperty("inputSchema", out var schema)) {
                    m_Logger.LogWarning("Skipping malformed tool descriptor from port {Port}: {Json}", port, element.GetRawText());
                    continue;
                }

                definitions[name] = new EditorToolDefinition(name, description ?? string.Empty, command, schema);
            }
        } else {
            // A plugin without discovery: it offers no editor-advertised tools.
            m_Logger.LogDebug("Editor on port {Port} does not support unity.bridge.listTools", port);
        }

        m_ByPort[port] = definitions;
        Reconcile();
    }

    /// <summary>
    /// The definition of <paramref name="name"/> as the editor on <paramref name="port"/> advertises it, fetching that
    /// editor's list first if it isn't known yet; null when that editor doesn't offer the tool.
    /// </summary>
    public async Task<EditorToolDefinition?> ResolveAsync(int port, string name, IUnityConnection unity, CancellationToken ct) {
        if (!m_ByPort.ContainsKey(port) && m_Refreshing.TryGetValue(port, out var refreshing)) {
            await refreshing;
        }

        if (!m_ByPort.ContainsKey(port)) {
            await RefreshAsync(port, unity, ct);
        }

        return m_ByPort.TryGetValue(port, out var definitions) && definitions.TryGetValue(name, out var definition) ? definition : null;
    }

    /// <summary>The names of the tools the editor on <paramref name="port"/> advertises, as last fetched.</summary>
    public IReadOnlyList<string> ToolsOf(int port) =>
        m_ByPort.TryGetValue(port, out var definitions) ? definitions.Keys.Order(StringComparer.Ordinal).ToList() : [];

    /// <summary>Register the union of every running editor's tools, each with its lowest-port definition.</summary>
    private void Reconcile() {
        var collection = m_Collection();
        if (collection is null) {
            m_Logger.LogWarning("Server has no tool collection; dynamic tools cannot be registered");
            return;
        }

        lock (m_ReconcileLock) {
            // Forget editors that have quit, so a tool only they offered goes away.
            var running = m_Editors().Select(editor => editor.Port).ToHashSet();
            foreach (var port in m_ByPort.Keys.Where(port => !running.Contains(port)).ToList()) {
                m_ByPort.TryRemove(port, out _);
                m_Refreshing.TryRemove(port, out _);
            }

            var shown = new Dictionary<string, EditorToolDefinition>(StringComparer.Ordinal);
            foreach (var (_, definitions) in m_ByPort.OrderBy(entry => entry.Key)) {
                foreach (var (name, definition) in definitions) {
                    shown.TryAdd(name, definition);
                }
            }

            // The collection raises tools/list_changed on every add and remove; one per reconcile is enough.
            using var batch = collection.DeferChangedEvents();

            foreach (var (name, registered) in m_Registered.ToList()) {
                if (!shown.TryGetValue(name, out var definition) || definition.Fingerprint != registered.Fingerprint) {
                    collection.Remove(registered);
                    m_Registered.Remove(name);
                    if (definition is null) m_Logger.LogInformation("Removed dynamic tool '{Name}'", name);
                }
            }

            foreach (var (name, definition) in shown) {
                if (m_Registered.ContainsKey(name)) continue;

                var tool = new UnityProxyTool(this, definition);
                if (collection.TryAdd(tool)) {
                    m_Registered[name] = tool;
                    m_Logger.LogInformation("Registered dynamic tool '{Name}' -> {Command}", name, definition.Command);
                } else {
                    // A native (attributed) tool owns this name and shadows the dynamic one.
                    m_Logger.LogDebug("Dynamic tool '{Name}' shadowed by a native tool", name);
                }
            }
        }
    }
}
