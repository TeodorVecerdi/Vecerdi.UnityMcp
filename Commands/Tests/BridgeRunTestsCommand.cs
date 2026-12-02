using System;
using UnityEditor;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;
using Vecerdi.UnityMcp.Protocol;
using Object = UnityEngine.Object;

namespace Vecerdi.UnityMcp.Commands;

/// <summary>
/// Command: unity.bridge.runTests - Start a Unity Test Runner execution.
/// </summary>
public sealed class BridgeRunTestsCommand : IMcpCommandHandler {
    public string Command => "unity.bridge.runTests";

    public McpResponse Execute(McpRequest request) {
        if (EditorApplication.isCompiling || EditorApplication.isUpdating) {
            return McpResponse.Fail(request.Id, McpErrorCodes.NotSupported,
                "Cannot start tests while Unity is compiling or updating.");
        }

        var parseModeResult = ParseTestMode(request.GetParam<string>("testMode"), out var testMode, out var modeError);
        if (!parseModeResult) {
            return McpResponse.Fail(request.Id, McpErrorCodes.InvalidParams, modeError ?? "Invalid testMode.");
        }

        var parseTargetPlatformResult = ParseBuildTarget(request.GetParam<string>("targetPlatform"), out var targetPlatform, out var platformError);
        if (!parseTargetPlatformResult) {
            return McpResponse.Fail(request.Id, McpErrorCodes.InvalidParams, platformError ?? "Invalid targetPlatform.");
        }

        var filter = new Filter {
            testMode = testMode,
            assemblyNames = request.GetParam<string[]>("assemblyNames") ?? [],
            testNames = request.GetParam<string[]>("testNames") ?? [],
            categoryNames = request.GetParam<string[]>("categoryNames") ?? [],
            groupNames = request.GetParam<string[]>("groupNames") ?? [],
            targetPlatform = targetPlatform,
        };

        if (!McpTestRunStore.TryBeginMcpRun(filter, out var runId, out var blockingRunId)) {
            return blockingRunId is not null
                ? McpResponse.Fail(request.Id, McpErrorCodes.NotSupported, $"A test run is already in progress (runId: {blockingRunId}).")
                // Usually the previous run's job, still cleaning up for a moment after it finished: the bridge retries.
                : McpResponse.Fail(request.Id, McpErrorCodes.Busy,
                    "The Test Runner is still busy with a job, usually the previous run finishing up, or a run started elsewhere.");
        }

        // The run's events reach the store through the observer registered on every code load, so this API object
        // is only needed to schedule the job.
        var api = ScriptableObject.CreateInstance<TestRunnerApi>();
        try {
            var sessionId = api.Execute(new ExecutionSettings { filters = [filter] });
            McpTestRunStore.SetSession(runId, sessionId);

            return McpResponse.Ok(request.Id, new {
                runId,
                sessionId,
                status = "running",
                filter = FilterRecord.From(filter),
            });
        } catch (Exception ex) {
            McpTestRunStore.Abandon(runId);
            return McpResponse.Fail(request.Id, McpErrorCodes.ExecutionFailed,
                $"Failed to start test run: {ex.Message}",
                new { exception = ex.GetType().FullName, stackTrace = ex.StackTrace });
        } finally {
            Object.DestroyImmediate(api);
        }
    }

    private static bool ParseTestMode(string? rawMode, out TestMode mode, out string? error) {
        if (string.IsNullOrWhiteSpace(rawMode)) {
            mode = TestMode.EditMode;
            error = null;
            return true;
        }

        if (Enum.TryParse(rawMode, true, out mode)) {
            error = null;
            return true;
        }

        if (string.Equals(rawMode, "edit", StringComparison.OrdinalIgnoreCase)) {
            mode = TestMode.EditMode;
            error = null;
            return true;
        }

        if (string.Equals(rawMode, "play", StringComparison.OrdinalIgnoreCase)) {
            mode = TestMode.PlayMode;
            error = null;
            return true;
        }

        error = $"Invalid testMode '{rawMode}'. Valid values: EditMode, PlayMode.";
        return false;
    }

    private static bool ParseBuildTarget(string? rawTarget, out BuildTarget? target, out string? error) {
        if (string.IsNullOrWhiteSpace(rawTarget)) {
            target = null;
            error = null;
            return true;
        }

        if (Enum.TryParse<BuildTarget>(rawTarget, true, out var parsed)) {
            target = parsed;
            error = null;
            return true;
        }

        error = $"Invalid targetPlatform '{rawTarget}'. Expected UnityEditor.BuildTarget enum name.";
        target = null;
        return false;
    }
}
