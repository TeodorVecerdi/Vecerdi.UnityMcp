using System.Text.Json;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using UnityMcp;
using Xunit;

namespace UnityMcp.Tests;

/// <summary>
/// Background calls (#555): the handle a tool returns, how it reaches a client with and without MCP tasks, and how
/// its state is read back from a scripted editor.
/// </summary>
public sealed class BackgroundWorkTests {
    private const int Port = 9100;

    private Func<string, object?, UnityResponse> m_Editor = (command, _) => throw new InvalidOperationException($"Unexpected {command}");
    private bool m_EditorReachable = true;
    private EditorInstance? m_Registered = new() { Port = Port, ProjectName = "Project" };
    private readonly List<(string Command, string? Parameters)> m_Sent = [];

    private BackgroundWork CreateWork() {
        var pool = new UnityConnectionPool(_ => new ScriptedUnityConnection((command, parameters) => {
            if (!m_EditorReachable) throw new UnityConnectionLostException("gone");
            m_Sent.Add((command, parameters is null ? null : JsonSerializer.Serialize(parameters)));
            return m_Editor(command, parameters);
        }));
        return new BackgroundWork(pool, _ => m_Registered, TimeSpan.FromMilliseconds(1));
    }

    private static UnityResponse Ok(object result) {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(result));
        return new UnityResponse { Id = "1", Success = true, Result = document.RootElement.Clone() };
    }

    private static UnityResponse Fail(string code, string message) => new() { Id = "1", Success = false, Error = new UnityError { Code = code, Message = message } };

    private static string Text(CallToolResult result) => ((TextContentBlock)result.Content[0]).Text;

    private static BackgroundHandle TestRun => new(Port, BackgroundHandle.Test, "abc123");
    private static BackgroundHandle Invocation => new(Port, BackgroundHandle.Invocation, "feca9602a63c");

    // --- Handles ---

    [Fact]
    public void TaskId_RoundTrips() {
        Assert.Equal("9100-test-abc123", TestRun.TaskId);
        Assert.True(BackgroundHandle.TryParse("9100-test-abc123", out var parsed));
        Assert.Equal(TestRun, parsed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc123")]
    [InlineData("9100-build-1")]
    [InlineData("port-test-1")]
    [InlineData("9100-test-")]
    public void TaskId_FromElsewhere_IsRefused(string? taskId) => Assert.False(BackgroundHandle.TryParse(taskId, out _));

    [Fact]
    public void ClientWithTasks_GetsATask() {
        var outcome = McpTasksEndpoint.Upgrade(TestRun.Started("Started Unity test run."), clientSupportsTasks: true);

        Assert.True(outcome.IsAlternate);
        var task = Assert.IsType<CreateTaskResult>(outcome.Alternate);
        Assert.Equal("9100-test-abc123", task.TaskId);
        Assert.Equal(McpTaskStatus.Working, task.Status);
    }

    [Fact]
    public void ClientWithoutTasks_GetsTheHandleAsText() {
        var outcome = McpTasksEndpoint.Upgrade(TestRun.Started("Started Unity test run."), clientSupportsTasks: false);

        Assert.False(outcome.IsAlternate);
        Assert.Contains("taskId: 9100-test-abc123", Text(outcome.Result!));
        Assert.Contains("get_background_result", Text(outcome.Result!));
        Assert.Null(outcome.Result!.Meta);
    }

    [Fact]
    public void OrdinaryResult_IsNeverATask() {
        var outcome = McpTasksEndpoint.Upgrade(UnityTools.Success("done"), clientSupportsTasks: true);
        Assert.False(outcome.IsAlternate);
    }

    // --- Test runs ---

    [Fact]
    public async Task RunningTestRun_ReportsProgress() {
        m_Editor = (_, _) => Ok(new { status = "running", summary = "Unity tests RUNNING: 263 passed of 264 ran\nstatus: running\nrunning: Some.Test\nrunId: abc123\n" });

        var state = await CreateWork().GetAsync(TestRun, CancellationToken.None);

        Assert.Equal(BackgroundStatus.Working, state.Status);
        Assert.Equal("263 passed of 264 ran; running: Some.Test", state.Message);
        Assert.Equal(("unity.bridge.getTestRunStatus", """{"runId":"abc123"}"""), m_Sent.Single());
    }

    [Fact]
    public async Task FinishedTestRun_CompletesWithItsSummary() {
        m_Editor = (_, _) => Ok(new { status = "failed", summary = "Unity tests FAILED: 1 failed, 2 passed of 3 ran" });

        var task = await McpTasksEndpoint.GetAsync(CreateWork(), TestRun.TaskId, CancellationToken.None);

        var completed = Assert.IsType<CompletedTaskResult>(task);
        Assert.Contains("1 failed, 2 passed", completed.Result.GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task CancelledTestRun_IsACancelledTask() {
        m_Editor = (_, _) => Ok(new { status = "cancelled", summary = "Unity tests CANCELLED" });
        Assert.IsType<CancelledTaskResult>(await McpTasksEndpoint.GetAsync(CreateWork(), TestRun.TaskId, CancellationToken.None));
    }

    [Fact]
    public async Task TestRunTheEditorForgot_FailsInsteadOfBeingUnknown() {
        m_Editor = (_, _) => Fail("INVALID_PARAMS", "No test run found for runId 'abc123'.");

        var failed = Assert.IsType<FailedTaskResult>(await McpTasksEndpoint.GetAsync(CreateWork(), TestRun.TaskId, CancellationToken.None));
        Assert.Contains("no record of test run abc123", failed.StatusMessage);
    }

    [Fact]
    public async Task Cancel_GoesToTheEditor_ForTestRunsOnly() {
        m_Editor = (_, _) => Ok("cancelled");
        var work = CreateWork();

        await work.CancelAsync(Invocation, CancellationToken.None);
        Assert.Empty(m_Sent);

        await work.CancelAsync(TestRun, CancellationToken.None);
        Assert.Equal(("unity.editor.cancelTestRun", """{"runId":"abc123"}"""), m_Sent.Single());
    }

    // --- Invocations ---

    [Fact]
    public async Task RunningInvocation_IsWorking() {
        m_Editor = (_, _) => Ok(new { status = "running", method = "Delay(Int32)", elapsedSeconds = 7.8 });

        var state = await CreateWork().GetAsync(Invocation, CancellationToken.None);

        Assert.Equal(BackgroundStatus.Working, state.Status);
        Assert.Equal("Delay(Int32) has been running for 8s.", state.Message);
    }

    [Fact]
    public async Task InterruptedInvocation_CompletesAsAnError() {
        m_Editor = (_, _) => Fail("EXECUTION_FAILED", "Invocation 'Delay(Int32)' was interrupted by a domain reload after 15s");

        var state = await CreateWork().GetAsync(Invocation, CancellationToken.None);

        Assert.Equal(BackgroundStatus.Completed, state.Status);
        Assert.True(state.Result!.IsError);
        Assert.Contains("interrupted by a domain reload", Text(state.Result));
    }

    [Fact]
    public async Task Wait_PollsUntilTheInvocationFinishes() {
        var polls = 0;
        m_Editor = (_, _) => ++polls < 2
            ? Ok(new { status = "running", method = "M()", elapsedSeconds = 1 })
            : Ok(new { status = "completed", method = "M()", returnValue = 42 });

        var result = await CreateWork().WaitAsync(Invocation, CancellationToken.None);

        Assert.NotEqual(true, result.IsError);
        Assert.Contains("\"returnValue\": 42", Text(result));
    }

    // --- The editor is away ---

    [Fact]
    public async Task EditorReloading_KeepsTheTaskWorking() {
        m_EditorReachable = false;
        m_Registered = new EditorInstance { Port = Port, ProjectName = "Project", State = EditorInstanceState.Reloading };

        var state = await CreateWork().GetAsync(TestRun, CancellationToken.None);

        Assert.Equal(BackgroundStatus.Working, state.Status);
    }

    [Fact]
    public async Task EditorGone_LosesTheTask() {
        m_EditorReachable = false;
        m_Registered = null;

        var failed = Assert.IsType<FailedTaskResult>(await McpTasksEndpoint.GetAsync(CreateWork(), TestRun.TaskId, CancellationToken.None));
        Assert.Contains("no longer running", failed.StatusMessage);
    }

    [Fact]
    public async Task IdFromAnotherServer_Fails() =>
        Assert.IsType<FailedTaskResult>(await McpTasksEndpoint.GetAsync(CreateWork(), "0b5c-some-other-id", CancellationToken.None));

    // --- Compiles ---

    [Fact]
    public async Task Compile_IsWorkingUntilItsJobEnds() {
        var gate = new TaskCompletionSource<CallToolResult>();
        var work = CreateWork();

        var handle = work.StartCompile(Port, _ => gate.Task);
        Assert.Equal(BackgroundStatus.Working, (await work.GetAsync(handle, CancellationToken.None)).Status);

        gate.SetResult(UnityTools.Success("Compilation completed successfully with no errors."));
        var state = await work.GetAsync(handle, CancellationToken.None);
        while (state.Status == BackgroundStatus.Working) {
            await Task.Delay(5);
            state = await work.GetAsync(handle, CancellationToken.None);
        }

        Assert.Contains("no errors", Text(state.Result!));
    }

    [Fact]
    public async Task CompileOfAnEarlierBridge_ReportsFromTheConsole() {
        var requestedAt = DateTimeOffset.UtcNow.AddSeconds(-30);
        m_Editor = (command, _) => command switch {
            "unity.bridge.getCompilationStatus" => ScriptedUnityConnection.CompilationStatusResponse(false, false),
            "unity.bridge.getLogs" => ScriptedUnityConnection.LogsResponse(
                ("error", "Assets/Old.cs(1,1): error CS0001: before the compile", requestedAt.AddSeconds(-5)),
                ("error", "Assets/New.cs(2,2): error CS0002: from the compile", requestedAt.AddSeconds(5))),
            _ => throw new InvalidOperationException(command),
        };

        var handle = new BackgroundHandle(Port, BackgroundHandle.Compile, requestedAt.ToUnixTimeMilliseconds().ToString());
        var state = await CreateWork().GetAsync(handle, CancellationToken.None);

        Assert.Equal(BackgroundStatus.Completed, state.Status);
        Assert.Contains("CS0002", Text(state.Result!));
        Assert.DoesNotContain("CS0001", Text(state.Result!));
    }
}
