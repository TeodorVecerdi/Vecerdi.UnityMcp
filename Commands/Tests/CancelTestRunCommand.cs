using System;
using UnityEditor.TestTools.TestRunner.Api;
using Vecerdi.UnityMcp.Protocol;

namespace Vecerdi.UnityMcp.Commands;

/// <summary>
/// Cancel an active Unity test run.
/// </summary>
public sealed class CancelTestRunCommand : IMcpCommandHandler, IMcpToolProvider {
    public string Command => "unity.editor.cancelTestRun";

    public McpToolDescriptor ToolDescriptor { get; } = new(
        "cancel_test_run",
        "Cancel the test run in progress (one started by run_tests). runId, if given, must be that run's.",
        """{"type":"object","properties":{"runId":{"description":"Optional run identifier returned by run_tests","type":["string","null"],"default":null}}}"""
    );

    public McpResponse Execute(McpRequest request) {
        if (!McpTestRunStore.TryGetRunningRun(out var run)) {
            return McpResponse.Fail(request.Id, McpErrorCodes.InvalidParams, "No test run is in progress.");
        }

        var runId = request.GetParam<string>("runId");
        if (!string.IsNullOrWhiteSpace(runId) && !string.Equals(runId, run.RunId, StringComparison.OrdinalIgnoreCase)) {
            return McpResponse.Fail(request.Id, McpErrorCodes.InvalidParams, $"Test run {runId} isn't running; the run in progress is {run.RunId}.");
        }

        if (run.Source == TestRunSource.External) {
            return McpResponse.Fail(request.Id, McpErrorCodes.NotSupported,
                $"Test run {run.RunId} was started outside the MCP; cancel it from the Test Runner window.");
        }

        try {
            if (!TestRunnerApi.CancelTestRun(run.SessionId)) {
                return McpResponse.Fail(request.Id, McpErrorCodes.InvalidParams, $"Test run {run.RunId} could not be cancelled: it has already finished or is already being cancelled.");
            }

            McpTestRunStore.MarkCancelled(run.RunId);
            return McpResponse.Ok(request.Id, $"Cancelled test run {run.RunId}. A test already in progress may still finish in the editor.");
        } catch (Exception ex) {
            return McpResponse.Fail(request.Id, McpErrorCodes.ExecutionFailed,
                $"Failed to cancel test run: {ex.Message}",
                new { exception = ex.GetType().FullName, stackTrace = ex.StackTrace }
            );
        }
    }
}
