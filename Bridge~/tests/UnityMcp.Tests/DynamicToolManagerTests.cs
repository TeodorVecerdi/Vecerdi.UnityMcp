using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using UnityMcp;
using Xunit;

namespace UnityMcp.Tests;

/// <summary>
/// Editor-advertised tools resolved per target editor (#677): two scripted editors advertise the same tool with
/// different commands and schemas, as editors on different plugin versions do.
/// </summary>
public sealed class DynamicToolManagerTests {
    private const int OldEditor = 9100;
    private const int NewEditor = 9101;

    private readonly McpServerPrimitiveCollection<McpServerTool> m_Collection = new();
    private readonly List<int> m_Running = [OldEditor, NewEditor];
    private readonly Dictionary<int, List<(string Command, string? Parameters)>> m_Sent = new() { [OldEditor] = [], [NewEditor] = [] };
    private readonly Dictionary<int, string> m_ToolLists = new() {
        // The older plugin: get_logs takes only count, and clear_logs doesn't exist yet.
        [OldEditor] = """
            {"tools":[
              {"name":"get_logs","description":"old","command":"unity.debug.getLogs","inputSchema":{"type":"object","properties":{"count":{"type":"integer"}}}},
              {"name":"get_play_mode_state","description":"same","command":"unity.editor.getPlayModeState","inputSchema":{"type":"object","properties":{}}}
            ]}
            """,
        [NewEditor] = """
            {"tools":[
              {"name":"get_logs","description":"new","command":"unity.logs.get","inputSchema":{"type":"object","properties":{"count":{"type":"integer"},"filter":{"type":"string"}}}},
              {"name":"get_play_mode_state","description":"same","command":"unity.editor.getPlayModeState","inputSchema":{"type":"object","properties":{}}},
              {"name":"clear_logs","description":"new","command":"unity.logs.clear","inputSchema":{"type":"object","properties":{}}}
            ]}
            """,
    };

    private DynamicToolManager CreateManager() {
        var pool = new UnityConnectionPool(port => new ScriptedUnityConnection((command, parameters) => {
            m_Sent[port].Add((command, parameters is null ? null : JsonSerializer.Serialize(parameters)));
            var result = command == "unity.bridge.listTools" ? m_ToolLists[port] : $"\"{command}@{port}\"";
            using var document = JsonDocument.Parse(result);
            return new UnityResponse { Id = "1", Success = true, Result = document.RootElement.Clone() };
        }));

        var editors = () => (IReadOnlyList<EditorInstance>)m_Running.Select(port => new EditorInstance { Port = port, ProjectName = $"Project{port}" }).ToList();
        return new DynamicToolManager(pool, () => m_Collection, editors, NullLogger.Instance);
    }

    private static Dictionary<string, JsonElement> Args(object arguments) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(arguments))!;

    private static string Text(CallToolResult result) => ((TextContentBlock)result.Content[0]).Text;

    private async Task<DynamicToolManager> DiscoverAsync() {
        var manager = CreateManager();
        manager.Attach();
        await manager.WaitForInitialDiscoveryAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        return manager;
    }

    private UnityProxyTool Registered(string name) => (UnityProxyTool)m_Collection.Single(tool => tool.ProtocolTool.Name == name);

    [Fact]
    public async Task RegistersTheUnionOfNames_WithTheLowestPortsDefinition() {
        await DiscoverAsync();

        Assert.Equal(["clear_logs", "get_logs", "get_play_mode_state"], m_Collection.Select(t => t.ProtocolTool.Name).Order());
        Assert.Equal("old", Registered("get_logs").ProtocolTool.Description);
        Assert.Equal("new", Registered("clear_logs").ProtocolTool.Description);
    }

    [Fact]
    public async Task ACall_SendsTheTargetEditorsOwnCommand() {
        await DiscoverAsync();
        var tool = Registered("get_logs");

        Assert.Equal("unity.debug.getLogs@9100", Text(await tool.InvokeCoreAsync(Args(new { port = OldEditor }), CancellationToken.None)));
        Assert.Equal("unity.logs.get@9101", Text(await tool.InvokeCoreAsync(Args(new { port = NewEditor }), CancellationToken.None)));
    }

    [Fact]
    public async Task Arguments_AreCheckedAgainstTheTargetEditorsSchema() {
        await DiscoverAsync();
        var tool = Registered("get_logs"); // registered with the old schema, which has no 'filter'

        var onNew = await tool.InvokeCoreAsync(Args(new { port = NewEditor, filter = "x" }), CancellationToken.None);
        Assert.False(onNew.IsError);
        Assert.Equal("{\"filter\":\"x\"}", m_Sent[NewEditor].Last().Parameters);

        var onOld = await tool.InvokeCoreAsync(Args(new { port = OldEditor, filter = "x" }), CancellationToken.None);
        Assert.True(onOld.IsError);
        Assert.StartsWith("unknown argument 'filter'", Text(onOld));
    }

    [Fact]
    public async Task AToolTheTargetDoesNotOffer_FailsWithWhatItDoesOffer() {
        await DiscoverAsync();

        var result = await Registered("clear_logs").InvokeCoreAsync(Args(new { port = OldEditor }), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Equal("'Project9100' (port 9100) doesn't offer 'clear_logs': its MCP plugin is a different version from the editor " +
                     "that advertised it. It offers: get_logs, get_play_mode_state.", Text(result));
        Assert.DoesNotContain(m_Sent[OldEditor], sent => sent.Command == "unity.logs.clear");
    }

    [Fact]
    public async Task AnotherEditorConnecting_DoesNotReRegisterAnything() {
        m_Running.Remove(NewEditor);
        var manager = await DiscoverAsync();
        var changes = 0;
        m_Collection.Changed += (_, _) => changes++;
        var registered = Registered("get_logs");

        m_Running.Add(NewEditor);
        await manager.Pool.AcquireAsync(NewEditor);
        await manager.ResolveAsync(NewEditor, "get_logs", manager.Pool.GetConnection(NewEditor), CancellationToken.None);

        Assert.Same(registered, Registered("get_logs"));
        Assert.Equal(1, changes); // clear_logs appeared: one notification for the whole refresh
    }

    [Fact]
    public async Task AToolOnlyAQuitEditorOffered_IsRemovedOnTheNextRefresh() {
        var manager = await DiscoverAsync();

        m_Running.Remove(NewEditor);
        await manager.RefreshAsync(OldEditor, manager.Pool.GetConnection(OldEditor), CancellationToken.None);

        Assert.DoesNotContain(m_Collection, tool => tool.ProtocolTool.Name == "clear_logs");
        Assert.Contains(m_Collection, tool => tool.ProtocolTool.Name == "get_logs");
    }

    [Fact]
    public async Task ARefreshThatChangesNothing_RaisesNoChange() {
        var manager = await DiscoverAsync();
        var changes = 0;
        m_Collection.Changed += (_, _) => changes++;

        await manager.RefreshAsync(NewEditor, manager.Pool.GetConnection(NewEditor), CancellationToken.None);

        Assert.Equal(0, changes);
    }
}
