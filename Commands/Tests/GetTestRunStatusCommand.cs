using Vecerdi.UnityMcp.Protocol;

namespace Vecerdi.UnityMcp.Commands;

/// <summary>
/// Get status and results of a test run.
/// </summary>
public sealed class GetTestRunStatusCommand : IMcpCommandHandler, IMcpToolProvider {
    public string Command => "unity.editor.getTestRunStatus";

    public McpToolDescriptor ToolDescriptor { get; } = new(
        "get_test_run_status",
        "Get the status and results of a Unity test run. Pass the runId run_tests returned; without one it reports the editor's latest run, including runs started from the Test Runner window. Runs survive domain reloads; the editor keeps its last 20 and forgets them when it quits.",
        """{"type":"object","properties":{"runId":{"description":"Optional run identifier returned by run_tests","type":["string","null"],"default":null}}}"""
    );

    public McpResponse Execute(McpRequest request) {
        var runId = request.GetParam<string>("runId");
        if (string.IsNullOrWhiteSpace(runId)) {
            if (!McpTestRunStore.TryGetLatestRunId(out runId)) {
                return McpResponse.Fail(request.Id, McpErrorCodes.InvalidParams,
                    "runId is required when no previous test run exists.");
            }
        }

        if (!McpTestRunStore.TryGetRunSummary(runId, out _, out var summary)) {
            return McpResponse.Fail(request.Id, McpErrorCodes.InvalidParams, $"No test run found for runId '{runId}'.");
        }

        return McpResponse.Ok(request.Id, summary);
    }
}
