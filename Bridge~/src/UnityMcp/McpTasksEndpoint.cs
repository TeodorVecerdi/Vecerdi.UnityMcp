using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace UnityMcp;

/// <summary>
/// Serves background work as MCP tasks (the <c>io.modelcontextprotocol/tasks</c> extension, SEP-2663) to clients that
/// declare it on the request (#555). A tool that started background work returns its <see cref="BackgroundHandle"/>;
/// here that becomes a task whose id is the handle, and <c>tasks/get</c> and <c>tasks/cancel</c> are answered from the
/// editor through <see cref="BackgroundWork"/>.
/// </summary>
/// <remarks>
/// The SDK's own <c>WithTasks</c> isn't used: it keeps the tool call running in this process and its outcome in a
/// store here, so a client that resumes its session against a new bridge process would find its tasks unknown. With
/// the handle as the id, the bridge keeps nothing. A client that doesn't declare the extension (a subagent, an older
/// protocol revision) gets the tool's ordinary result, which names the handle and <c>get_background_result</c>.
/// </remarks>
internal static class McpTasksEndpoint {
    private const string FirstRevisionWithTasks = "2026-07-28";

    public static void Register(McpServerOptions options, BackgroundWork work) {
        options.Capabilities ??= new ServerCapabilities();
        options.Capabilities.Extensions ??= new Dictionary<string, object>();
        options.Capabilities.Extensions.TryAdd(TasksProtocol.ExtensionId, new JsonObject());

        options.RequestHandlers ??= [];
        options.RequestHandlers.Add(new McpServerRequestHandler {
            Method = TasksProtocol.MethodTasksGet,
            RoutingNameParameter = "taskId",
            Handler = async (context, ct) => JsonSerializer.SerializeToNode(await GetAsync(work, TaskIdOf(context.Params), ct), McpTasksJsonContext.Default.GetTaskResult),
        });
        options.RequestHandlers.Add(new McpServerRequestHandler {
            Method = TasksProtocol.MethodTasksCancel,
            RoutingNameParameter = "taskId",
            Handler = async (context, ct) => {
                // Cancellation is cooperative: acknowledge, and the next tasks/get says what became of the work.
                if (BackgroundHandle.TryParse(TaskIdOf(context.Params), out var handle)) {
                    try {
                        await work.CancelAsync(handle, ct);
                    } catch (Exception ex) when (ex is not OperationCanceledException) {
                        // The editor is away; the task's state will say so.
                    }
                }

                return JsonSerializer.SerializeToNode(new CancelTaskResult(), McpTasksJsonContext.Default.CancelTaskResult);
            },
        });
        options.RequestHandlers.Add(new McpServerRequestHandler {
            Method = TasksProtocol.MethodTasksUpdate,
            RoutingNameParameter = "taskId",
            // No task here ever asks for input, so there is nothing to resolve.
            Handler = (_, _) => new ValueTask<JsonNode?>(JsonSerializer.SerializeToNode(new UpdateTaskResult(), McpTasksJsonContext.Default.UpdateTaskResult)),
        });

        // Outside the ordinary call-tool filters, so the argument check and the tool itself have run by the time the
        // result is looked at: a bad argument is an immediate error, never a failed task.
        options.Filters.Request.CallToolWithAlternateFilters.Add(async (request, next, ct) => {
            var outcome = await next(request, ct);
            return outcome.IsAlternate || outcome.Result is not { } result ? outcome : Upgrade(result, ClientSupportsTasks(request.JsonRpcRequest));
        });
    }

    /// <summary>A result that carries a handle becomes a task for a client that supports them, and stays as it is otherwise.</summary>
    internal static ResultOrAlternate<CallToolResult> Upgrade(CallToolResult result, bool clientSupportsTasks) {
        if (BackgroundHandle.Take(result) is not { } handle || !clientSupportsTasks) return result;

        var now = DateTimeOffset.UtcNow;
        return ResultOrAlternate<CallToolResult>.FromAlternate(new CreateTaskResult {
            TaskId = handle.TaskId,
            Status = McpTaskStatus.Working,
            CreatedAt = now,
            LastUpdatedAt = now,
            PollIntervalMs = handle.PollIntervalMs,
        }, McpTasksJsonContext.Default.CreateTaskResult);
    }

    /// <summary>Whether this request may be answered with a task: a revision that has them, and the extension declared.</summary>
    internal static bool ClientSupportsTasks(JsonRpcRequest request) {
        if (string.CompareOrdinal(request.Context?.ProtocolVersion, FirstRevisionWithTasks) < 0) return false;
        if (request.Context?.ClientCapabilities?.Extensions?.ContainsKey(TasksProtocol.ExtensionId) == true) return true;

        return request.Params?["_meta"]?["io.modelcontextprotocol/clientCapabilities"]?["extensions"] is JsonObject extensions
               && extensions.ContainsKey(TasksProtocol.ExtensionId);
    }

    internal static async Task<GetTaskResult> GetAsync(BackgroundWork work, string taskId, CancellationToken ct) {
        var now = DateTimeOffset.UtcNow;

        // An id this bridge can't place is answered as a failed task, not as a protocol error: a client keeps
        // retrying "unknown task" for minutes before giving up, and the work is not coming back.
        if (!BackgroundHandle.TryParse(taskId, out var handle)) {
            return Failed(taskId, now, $"'{taskId}' is not a task of this server.");
        }

        var state = await work.GetAsync(handle, ct);
        GetTaskResult task = state.Status switch {
            BackgroundStatus.Working => new WorkingTaskResult {
                TaskId = taskId, CreatedAt = now, LastUpdatedAt = now, PollIntervalMs = handle.PollIntervalMs, StatusMessage = state.Message,
            },
            BackgroundStatus.Completed => new CompletedTaskResult {
                TaskId = taskId, CreatedAt = now, LastUpdatedAt = now,
                Result = JsonSerializer.SerializeToElement(state.Result!, McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(CallToolResult))),
            },
            BackgroundStatus.Cancelled => new CancelledTaskResult { TaskId = taskId, CreatedAt = now, LastUpdatedAt = now, StatusMessage = state.Message },
            _ => Failed(taskId, now, state.Message),
        };

        task.ResultType = "complete";
        return task;
    }

    private static FailedTaskResult Failed(string taskId, DateTimeOffset now, string message) => new() {
        TaskId = taskId,
        CreatedAt = now,
        LastUpdatedAt = now,
        StatusMessage = message,
        ResultType = "complete",
        Error = JsonSerializer.SerializeToElement(
            new JsonRpcErrorDetail { Code = (int)McpErrorCode.InternalError, Message = message },
            McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(JsonRpcErrorDetail))),
    };

    private static string TaskIdOf(JsonNode? parameters) =>
        parameters?["taskId"]?.GetValue<string>() ?? throw new McpProtocolException("params.taskId is required", McpErrorCode.InvalidParams);
}
