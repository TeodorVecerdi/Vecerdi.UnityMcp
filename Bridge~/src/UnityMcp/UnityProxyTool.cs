using System.Text.Encodings.Web;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace UnityMcp;

/// <summary>
/// A tool an editor advertises (#243). The registered definition only guides the client: a call resolves its target
/// editor, then takes the command and the schema its arguments are checked against from that editor's own list
/// (#677), so editors on different plugin versions each get the call they understand. The bridge's <c>port</c>
/// parameter is stripped before forwarding.
/// </summary>
public sealed class UnityProxyTool : McpServerTool {
    private static readonly JsonSerializerOptions s_OutputJson = new() {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly DynamicToolManager m_Manager;

    public UnityProxyTool(DynamicToolManager manager, EditorToolDefinition definition) {
        m_Manager = manager;
        Fingerprint = definition.Fingerprint;
        ProtocolTool = definition.ProtocolTool;
    }

    /// <summary>Identity of the definition this tool was registered with.</summary>
    public string Fingerprint { get; }

    public override Tool ProtocolTool { get; }

    public override IReadOnlyList<object> Metadata => [];

    public override ValueTask<CallToolResult> InvokeAsync(RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken = default) =>
        new(InvokeCoreAsync(request.Params?.Arguments, cancellationToken));

    internal async Task<CallToolResult> InvokeCoreAsync(IDictionary<string, JsonElement>? arguments, CancellationToken cancellationToken) {
        var name = ProtocolTool.Name;
        int? port = null;
        if (arguments is not null && arguments.TryGetValue("port", out var portValue)
            && portValue.ValueKind == JsonValueKind.Number && portValue.TryGetInt32(out var parsedPort)) {
            port = parsedPort;
        }

        var editors = m_Manager.GetEditors();
        var resolution = PortResolver.Resolve(port, editors);
        if (resolution.Error is { } resolveError) {
            return Result(resolveError, isError: true);
        }

        var targetPort = resolution.Port!.Value;
        var (unity, connectionError) = await EditorAvailability.AcquireAsync(m_Manager.Pool, targetPort, cancellationToken);
        if (connectionError is not null) {
            return Result(connectionError, isError: true);
        }

        var definition = await m_Manager.ResolveAsync(targetPort, name, unity!, cancellationToken);
        if (definition is null) {
            var project = editors.FirstOrDefault(e => e.Port == targetPort)?.ProjectName ?? "Unity Editor";
            var offered = m_Manager.ToolsOf(targetPort);
            return Result(
                $"'{project}' (port {targetPort}) doesn't offer '{name}': its MCP plugin is a different version from the " +
                $"editor that advertised it. It offers: {(offered.Count > 0 ? string.Join(", ", offered) : "no editor-advertised tools")}.",
                isError: true);
        }

        // Checked against the target editor's own schema, not the registered one (#675, #677).
        if (ArgumentValidator.Validate(definition.ProtocolTool, arguments) is { } argumentError) {
            return Result(argumentError, isError: true);
        }

        var parameters = arguments?.Where(argument => argument.Key != "port").ToDictionary(argument => argument.Key, argument => argument.Value);
        var response = await unity!.SendAsync(definition.Command, parameters is { Count: > 0 } ? parameters : null, cancellationToken);
        if (!response.Success) {
            var errorText = response.Error is not null
                ? $"Unity error [{response.Error.Code}]: {response.Error.Message}"
                : "Unity command failed with unknown error";
            return Result(errorText, isError: true);
        }

        if (response.Result is not { } result)
            return Result("OK.", isError: false);
        if (result.ValueKind is JsonValueKind.String)
            return Result(result.GetString()!, isError: false);
        return Result(JsonSerializer.Serialize(result, s_OutputJson), isError: false);
    }

    private static CallToolResult Result(string text, bool isError) => new() {
        Content = [new TextContentBlock { Text = text }],
        IsError = isError,
    };
}
