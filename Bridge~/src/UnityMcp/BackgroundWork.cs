using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;

namespace UnityMcp;

/// <summary>
/// Names a call that carries on after its tool call returned (#555): which editor runs it, what kind of work it is,
/// and the editor's own handle for it. Its <see cref="TaskId"/> is all the bridge needs to find the work again, so
/// a bridge process started later (a resumed session) can still answer for it.
/// </summary>
internal sealed record BackgroundHandle(int Port, string Kind, string Id) {
    public const string Test = "test";
    public const string Invocation = "inv";
    public const string Compile = "compile";

    /// <summary>Where a tool's result carries its handle, for the task filter to find; never sent to the client.</summary>
    private const string MetaKey = "unity-mcp/background";

    public string TaskId => $"{Port}-{Kind}-{Id}";

    /// <summary>How often a client should ask about this work.</summary>
    public int PollIntervalMs => Kind == Invocation ? 1000 : 2000;

    public static bool TryParse(string? taskId, out BackgroundHandle handle) {
        handle = null!;
        var parts = taskId?.Split('-', 3);
        if (parts is not { Length: 3 } || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var port)) return false;
        if (parts[1] is not (Test or Invocation or Compile) || parts[2].Length == 0) return false;

        handle = new BackgroundHandle(port, parts[1], parts[2]);
        return true;
    }

    /// <summary>
    /// The result of a call that started this work and returned without waiting. A client that supports MCP tasks
    /// gets a task instead (see <see cref="McpTasksEndpoint"/>); any other client gets this text, which says how to
    /// read the outcome.
    /// </summary>
    public CallToolResult Started(string what) => new() {
        Content = [new TextContentBlock { Text = $"{what}\ntaskId: {TaskId}\nRead the outcome with get_background_result." }],
        Meta = new JsonObject { [MetaKey] = TaskId },
    };

    /// <summary>The handle a tool's result carries, removed from it.</summary>
    public static BackgroundHandle? Take(CallToolResult result) {
        if (result.Meta is not { } meta || !meta.TryGetPropertyValue(MetaKey, out var node)) return null;

        meta.Remove(MetaKey);
        if (meta.Count == 0) result.Meta = null;
        return node is JsonValue value && value.TryGetValue<string>(out var taskId) && TryParse(taskId, out var handle) ? handle : null;
    }
}

internal enum BackgroundStatus {
    Working,
    Completed,
    Cancelled,

    /// <summary>Nothing can say how the work ended: the editor quit or restarted, or no longer keeps the record.</summary>
    Lost,
}

/// <summary>Where a piece of background work stands. <see cref="Result"/> is set once it is completed.</summary>
internal sealed record BackgroundState(BackgroundStatus Status, string Message, CallToolResult? Result = null);

/// <summary>
/// Reads and cancels background work by its handle. Test runs and invocations live in the editor, which keeps their
/// outcome across domain reloads (#556), so the bridge only asks. A compile is driven from the bridge: its job runs
/// here, and a bridge that doesn't know the job (it started later) reports from the editor's console instead.
/// </summary>
public sealed class BackgroundWork {
    private const int MaxCompileJobs = 20;

    private readonly UnityConnectionPool m_Pool;
    private readonly Func<int, EditorInstance?> m_FindEditor;
    private readonly TimeSpan m_RereadDelay;

    public BackgroundWork(UnityConnectionPool pool) : this(pool, port => EditorAvailability.FindEditor(port), EditorAvailability.PollInterval) { }

    internal BackgroundWork(UnityConnectionPool pool, Func<int, EditorInstance?> findEditor, TimeSpan rereadDelay) {
        m_Pool = pool;
        m_FindEditor = findEditor;
        m_RereadDelay = rereadDelay;
    }

    private readonly ConcurrentDictionary<string, Task<CallToolResult>> m_CompileJobs = new();
    private readonly ConcurrentQueue<string> m_CompileJobOrder = new();

    /// <summary>Start a compile that outlives the call. The handle's id is its start time, which is all a later bridge needs.</summary>
    internal BackgroundHandle StartCompile(int port, Func<CancellationToken, Task<CallToolResult>> compile) {
        var handle = new BackgroundHandle(port, BackgroundHandle.Compile, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
        m_CompileJobs[handle.TaskId] = Task.Run(async () => {
            try {
                return await compile(CancellationToken.None);
            } catch (Exception ex) {
                return UnityTools.Error($"sync_and_compile failed with {ex.GetType().Name}: {ex.Message}");
            }
        });

        m_CompileJobOrder.Enqueue(handle.TaskId);
        while (m_CompileJobOrder.Count > MaxCompileJobs && m_CompileJobOrder.TryDequeue(out var oldest)) {
            m_CompileJobs.TryRemove(oldest, out _);
        }

        return handle;
    }

    /// <summary>Poll until the work is no longer running, and return its outcome as a tool result.</summary>
    internal async Task<CallToolResult> WaitAsync(BackgroundHandle handle, CancellationToken ct) {
        var delay = TimeSpan.FromMilliseconds(250);
        while (true) {
            await Task.Delay(delay, ct);
            delay = TimeSpan.FromSeconds(1);

            var state = await GetAsync(handle, ct);
            if (state.Status != BackgroundStatus.Working) return ToToolResult(state);
        }
    }

    /// <summary>A finished state as the tool result a waiting caller gets.</summary>
    internal static CallToolResult ToToolResult(BackgroundState state) => state.Status switch {
        BackgroundStatus.Completed => state.Result!,
        BackgroundStatus.Cancelled => UnityTools.Success(state.Message),
        BackgroundStatus.Working => UnityTools.Success($"Still running: {state.Message}"),
        _ => UnityTools.Error(state.Message),
    };

    internal async Task<BackgroundState> GetAsync(BackgroundHandle handle, CancellationToken ct) {
        if (handle.Kind == BackgroundHandle.Compile && m_CompileJobs.TryGetValue(handle.TaskId, out var job)) {
            return job.IsCompleted ? Completed(await job) : Working("Compiling.");
        }

        // With no open connection, ask the registry before connecting: a connect to an editor that has quit or is
        // reloading takes seconds to fail, and the registry already says which it is.
        if (!m_Pool.IsConnected(handle.Port) && m_FindEditor(handle.Port) is not { IsReloading: false }) {
            return await EditorAwayAsync(handle.Port, ct);
        }

        IUnityConnection unity;
        try {
            unity = await m_Pool.AcquireAsync(handle.Port, ct);
        } catch (UnityAuthenticationException ex) {
            return Lost(ex.Message);
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            return await EditorAwayAsync(handle.Port, ct);
        }

        try {
            return handle.Kind switch {
                BackgroundHandle.Test => await GetTestRunAsync(unity, handle.Id, ct),
                BackgroundHandle.Invocation => await GetInvocationAsync(unity, handle.Id, ct),
                _ => await GetUnknownCompileAsync(unity, handle, ct),
            };
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            // The connection dropped mid-question, which is how a domain reload looks from here.
            return await EditorAwayAsync(handle.Port, ct);
        }
    }

    /// <summary>Ask for the work to stop. Only test runs can be; for the rest this does nothing.</summary>
    internal async Task CancelAsync(BackgroundHandle handle, CancellationToken ct) {
        if (handle.Kind != BackgroundHandle.Test) return;

        var unity = await m_Pool.AcquireAsync(handle.Port, ct);
        await unity.SendAsync("unity.editor.cancelTestRun", new { runId = handle.Id }, ct);
    }

    private static async Task<BackgroundState> GetTestRunAsync(IUnityConnection unity, string runId, CancellationToken ct) {
        var response = await unity.SendAsync("unity.bridge.getTestRunStatus", new { runId }, ct);
        if (!response.Success) {
            return response.Error?.Code == "INVALID_PARAMS"
                ? Lost($"The editor has no record of test run {runId}: it was restarted since, or has had more than 20 test runs since.")
                : Completed(UnityTools.ToErrorResult(response)!);
        }

        var status = response.Result is { } result && result.TryGetProperty("status", out var s) ? s.GetString() ?? "unknown" : "unknown";
        var summary = response.Result is { } r && r.TryGetProperty("summary", out var text) && text.ValueKind == JsonValueKind.String
            ? text.GetString()!
            : $"Test run {runId} has status '{status}'.";

        return status switch {
            "running" => Working(TestProgress(summary)),
            "cancelled" => new BackgroundState(BackgroundStatus.Cancelled, summary),
            _ => Completed(UnityTools.Success(summary)),
        };
    }

    /// <summary>One line of a running run's summary: its counts, and the test it is on.</summary>
    internal static string TestProgress(string summary) {
        var lines = summary.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var headline = lines.Length > 0 ? lines[0].Replace("Unity tests RUNNING: ", "") : "Running tests.";
        var current = lines.FirstOrDefault(line => line.StartsWith("running: ", StringComparison.Ordinal));
        return current is null ? headline : $"{headline}; {current}";
    }

    private static async Task<BackgroundState> GetInvocationAsync(IUnityConnection unity, string invocationId, CancellationToken ct) {
        var response = await unity.SendAsync("unity.managed.getInvocationResult", new { invocationId }, ct);
        if (!response.Success) {
            return response.Error?.Code == "INVALID_PARAMS"
                ? Lost(response.Error.Message)
                : Completed(UnityTools.ToErrorResult(response)!);
        }

        if (response.Result is not { } result) return Completed(UnityTools.Success("Method invocation succeeded with no result payload."));

        if (result.TryGetProperty("status", out var status) && status.GetString() == "running") {
            var method = result.TryGetProperty("method", out var m) ? m.GetString() : "The method";
            var elapsed = result.TryGetProperty("elapsedSeconds", out var e) && e.TryGetDouble(out var seconds) ? $" for {seconds:F0}s" : "";
            return Working($"{method} has been running{elapsed}.");
        }

        return Completed(UnityTools.Success(UnityTools.Serialize(result)));
    }

    /// <summary>
    /// A compile this bridge process didn't start: the one that did is gone (the session was resumed). The compile was
    /// asked for at the time in the handle, so once the editor is idle, the errors logged since then are its outcome.
    /// </summary>
    private static async Task<BackgroundState> GetUnknownCompileAsync(IUnityConnection unity, BackgroundHandle handle, CancellationToken ct) {
        if (!long.TryParse(handle.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var startedMs)) {
            return Lost($"'{handle.TaskId}' is not a compile this bridge can identify.");
        }

        var status = await unity.SendAsync("unity.bridge.getCompilationStatus", null, ct);
        if (status is { Success: true, Result: { } result }
            && ((result.TryGetProperty("isCompiling", out var c) && c.GetBoolean()) || (result.TryGetProperty("isUpdating", out var u) && u.GetBoolean()))) {
            return Working("Compiling.");
        }

        var marker = DateTimeOffset.FromUnixTimeMilliseconds(startedMs);
        const string note = "The bridge that started this compile has exited, so this reports the errors logged since the compile was requested.";
        return Completed(await UnityTools.BuildFreshDiagnosticsResultAsync(unity, marker, settled: true, ct, note));
    }

    /// <summary>The editor can't be reached: reloading (the work carries on or is recorded as interrupted), or gone.</summary>
    private async Task<BackgroundState> EditorAwayAsync(int port, CancellationToken ct) {
        var editor = m_FindEditor(port);
        if (editor is null) {
            // One missing read is not proof: the entry is briefly absent while the editor re-registers after a reload.
            await Task.Delay(m_RereadDelay, ct);
            editor = m_FindEditor(port);
        }

        return editor is null
            ? Lost($"The Unity Editor on port {port} is no longer running, so the outcome of this call is unknown.")
            : Working($"Unity Editor '{editor.ProjectName}' is {editor.State} and not answering yet.");
    }

    private static BackgroundState Working(string message) => new(BackgroundStatus.Working, message);
    private static BackgroundState Lost(string message) => new(BackgroundStatus.Lost, message);
    private static BackgroundState Completed(CallToolResult result) => new(BackgroundStatus.Completed, "", result);
}
