using System;
using System.Collections.Generic;
using System.Text.Json;
using Vecerdi.UnityMcp.Protocol;

namespace Vecerdi.UnityMcp.Commands;

/// <summary>
/// Command: unity.managed.getInvocationResult - Poll an invocation started by unity.bridge.invokeManagedMethod that
/// outlived its wait (#387). Outcomes stay readable as often as needed (#556); see <see cref="PendingInvocationRegistry"/>.
/// </summary>
public sealed class GetInvocationResultCommand : IMcpCommandHandler, IMcpToolProvider {
    public string Command => "unity.managed.getInvocationResult";

    public McpToolDescriptor ToolDescriptor { get; } = new(
        "get_invocation_result",
        "Poll a pending invoke_managed_method call by its invocationId until its status is 'completed' (with returnValue) or it " +
        "reports the failure. Outcomes can be read again; the editor keeps its last 50 across domain reloads and forgets them " +
        "when it quits. A call still running when the editor reloads its code is reported as interrupted.",
        """{"type":"object","properties":{"invocationId":{"type":"string","description":"The invocationId returned by a pending invoke_managed_method call"}},"required":["invocationId"]}""");

    public McpResponse Execute(McpRequest request) {
        var invocationId = request.GetParam<string>("invocationId");
        if (string.IsNullOrWhiteSpace(invocationId)) {
            return McpResponse.Fail(request.Id, McpErrorCodes.InvalidParams, "invocationId is required");
        }

        var (outcome, runningMethod, elapsed) = PendingInvocationRegistry.Find(invocationId);
        if (runningMethod is not null) {
            return McpResponse.Ok(request.Id, new Dictionary<string, object?> {
                ["status"] = "running",
                ["method"] = runningMethod,
                ["elapsedSeconds"] = Math.Round(elapsed.TotalSeconds, 1),
            });
        }

        if (outcome is null) {
            return McpResponse.Fail(request.Id, McpErrorCodes.InvalidParams,
                $"Unknown invocationId '{invocationId}'. The editor keeps its last {PendingInvocationRegistry.MaxOutcomes} outcomes " +
                "until it quits, so this one is older than that or from before an editor restart.");
        }

        var ran = Math.Round((outcome.FinishedAtUtc - outcome.StartedAtUtc).TotalSeconds, 1);
        switch (outcome.Status) {
            case InvocationStatus.Interrupted:
                return McpResponse.Fail(request.Id, McpErrorCodes.ExecutionFailed,
                    $"Invocation '{outcome.Method}' was interrupted by a domain reload after {ran}s; it did not finish and its result is lost.");
            case InvocationStatus.Cancelled:
                return McpResponse.Fail(request.Id, McpErrorCodes.ExecutionFailed, $"Invocation '{outcome.Method}' was cancelled.");
            case InvocationStatus.Failed:
                return McpResponse.Fail(request.Id, McpErrorCodes.ExecutionFailed, $"Invocation '{outcome.Method}' failed: {outcome.ErrorMessage}",
                    new { exception = outcome.ExceptionType, stackTrace = outcome.StackTrace });
        }

        var result = new Dictionary<string, object?> {
            ["status"] = "completed",
            ["method"] = outcome.Method,
            ["returnValue"] = outcome.ReturnValueJson is { } json ? JsonDocument.Parse(json).RootElement.Clone() : null,
        };

        if (outcome.ReturnValueDroppedChars is { } dropped) {
            result["note"] = $"The return value ({dropped} characters of JSON) was too large to keep across a domain reload.";
        }

        return McpResponse.Ok(request.Id, result);
    }
}
