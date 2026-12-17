using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using Unity.Scripting.LifecycleManagement;
using UnityEditor.TestTools.TestRunner.Api;
using Vecerdi.Extensions.Lifetime;

namespace Vecerdi.UnityMcp.Commands;

/// <summary>
/// The editor's test runs: those started through <c>run_tests</c> and those started anywhere else, such as the Test
/// Runner window (#606). One observer registered on every code load (<see cref="McpTestRunObserver"/>) feeds the
/// active run; the Test Framework itself carries a run across a domain reload, and so does this store (#556).
/// </summary>
/// <remarks>
/// <para>
/// Retention: the last <see cref="MaxRuns"/> runs, within a size budget, oldest finished first; a running run is
/// never evicted. No time limit, reading doesn't evict, and a recompile doesn't either. Everything is forgotten when
/// the editor quits, along with the runs it describes.
/// </para>
/// <para>
/// A run the Test Framework drops without finishing it (a resume that fails after a reload, a cancel from the Test
/// Runner window) would read <c>running</c> forever and block every later <c>run_tests</c>. The store checks such a
/// run against the framework on the first editor update after each code load, whenever its status is read, and
/// before starting a run, and marks it <c>interrupted</c> once the framework says it runs nothing.
/// </para>
/// </remarks>
[NoAutoStaticsCleanup]
internal static class McpTestRunStore {
    public const int MaxRuns = 20;
    private const int MaxFailuresKept = 25;
    private const int MaxMessageChars = 4_000;
    private const int MaxStackFrames = 20;
    private const int MaxStackChars = 8_000;
    private const long MaxStoredChars = 1_000_000;
    private const string SnapshotKey = "Vecerdi.UnityMcp.TestRuns";

    private static readonly Lock s_Lock = new();
    private static List<TestRunRecord> s_Runs = [];
    private static string? s_ActiveRunId;
    private static bool s_CheckedSinceLoad;

    /// <summary>Restore the runs from before the reload and start observing. Once per code load, on the main thread.</summary>
    public static void Initialize() {
        if (SessionSnapshot.Restore<TestRunSnapshot>(SnapshotKey) is { } snapshot) {
            s_Runs = snapshot.Runs;
            s_ActiveRunId = snapshot.ActiveRunId;
        }

        SessionSnapshot.SaveOnReload(nameof(McpTestRunStore), SnapshotKey, () => {
            lock (s_Lock) {
                return new TestRunSnapshot { Runs = s_Runs.ToList(), ActiveRunId = s_ActiveRunId };
            }
        });

        // Callbacks don't survive a reload (the framework keeps them in an unserialized list), but a run in progress
        // does: registering again on every load re-attaches to it, and to runs this editor didn't start. Unregistered
        // when the code stops, in case a framework version keeps the list across a reload.
        var observer = new McpTestRunObserver();
        TestRunnerApi.RegisterTestCallback(observer);
        CodeLifetime.OnStopping(nameof(McpTestRunObserver), _ => TestRunnerApi.UnregisterTestCallback(observer));
    }

    /// <summary>
    /// Called every editor update. The first one after a code load checks the active run: the framework resumes its jobs
    /// in an InitializeOnLoadMethod, so by then a run it still has is running again and one it dropped is gone. Not
    /// delayCall, which waits for the editor to get focus, and an editor driven by an agent often has none.
    /// </summary>
    public static void OnEditorUpdate() {
        if (s_CheckedSinceLoad) return;
        s_CheckedSinceLoad = true;
        lock (s_Lock) {
            ReconcileActiveRun(unknownMeansStopped: false);
        }
    }

    // --- Starting, cancelling and reading runs ---

    /// <summary>
    /// Record a run_tests run about to start, unless another run is in progress: one the store records
    /// (<paramref name="blockingRunId"/> names it), or a job the framework has that no record covers (it is null).
    /// </summary>
    public static bool TryBeginMcpRun(Filter filter, [NotNullWhen(true)] out string? runId, out string? blockingRunId) {
        lock (s_Lock) {
            // Here an unknown framework state gives the stale run up: blocking run_tests for good is worse.
            ReconcileActiveRun(unknownMeansStopped: true);
            if (Active() is { } running) {
                runId = null;
                blockingRunId = running.RunId;
                return false;
            }

            // The framework can be busy with a job the store has no record for: one still cleaning up after it
            // finished or was cancelled, or one started elsewhere that hasn't reported RunStarted yet. Execute doesn't
            // check, and two jobs at once would report into the same record.
            if (IsTestRunnerBusy() is true) {
                runId = null;
                blockingRunId = null;
                return false;
            }

            var run = new TestRunRecord {
                RunId = Guid.NewGuid().ToString("N"),
                Source = TestRunSource.Mcp,
                Mode = filter.testMode.ToString(),
                Filter = FilterRecord.From(filter),
                Status = TestRunStatus.Running,
                CreatedAtUtc = DateTimeOffset.UtcNow,
            };

            Add(run);
            s_ActiveRunId = run.RunId;
            runId = run.RunId;
            blockingRunId = null;
            return true;
        }
    }

    public static void SetSession(string runId, string sessionId) {
        lock (s_Lock) {
            if (Find(runId) is { } run) run.SessionId = sessionId;
        }
    }

    /// <summary>Forget a run whose start failed.</summary>
    public static void Abandon(string runId) {
        lock (s_Lock) {
            s_Runs.RemoveAll(run => run.RunId == runId);
            if (s_ActiveRunId == runId) s_ActiveRunId = null;
        }
    }

    public static bool TryGetRunningRun([NotNullWhen(true)] out TestRunRecord? run) {
        lock (s_Lock) {
            ReconcileActiveRun(unknownMeansStopped: false);
            run = Active();
            return run is not null;
        }
    }

    /// <summary>The most recent run of any source.</summary>
    public static bool TryGetLatestRunId([NotNullWhen(true)] out string? runId) {
        lock (s_Lock) {
            runId = s_Runs.Count > 0 ? s_Runs[^1].RunId : null;
            return runId is not null;
        }
    }

    public static bool TryGetRunSummary(string runId, [NotNullWhen(true)] out string? status, [NotNullWhen(true)] out string? summary) {
        lock (s_Lock) {
            // A run dropped without RunFinished would otherwise read running to every poller, for good.
            if (Active()?.RunId == runId) ReconcileActiveRun(unknownMeansStopped: false);

            if (Find(runId) is not { } run) {
                status = null;
                summary = null;
                return false;
            }

            status = run.Status;
            summary = run.GetSummary();
            return true;
        }
    }

    /// <summary>
    /// Finish a run the Test Runner accepted a cancel for. A cancelled job only runs its cleanup tasks
    /// (test-framework 1.9: <c>RunOnCancel</c>), never <c>RunFinishedInvocationEvent</c>, so no
    /// <see cref="OnRunFinished"/> arrives and the run would otherwise stay running for good.
    /// </summary>
    public static void MarkCancelled(string runId) {
        lock (s_Lock) {
            if (Find(runId) is not { } run) return;
            Finish(run, TestRunStatus.Cancelled, "Cancelled by request; the Test Runner skips the tests that had not run yet.");
        }
    }

    // --- Events from the observer (main thread) ---

    public static void OnRunStarted(ITestAdaptor testsToRun) {
        lock (s_Lock) {
            // A run with no run_tests run waiting for it was started somewhere else.
            if (Active() is not { StartedAtUtc: null } run) {
                if (Active() is { } stale) Finish(stale, TestRunStatus.Interrupted, "Another test run started while this one was still marked running.");

                run = new TestRunRecord {
                    RunId = Guid.NewGuid().ToString("N"),
                    Source = TestRunSource.External,
                    Mode = SafeMode(testsToRun),
                    Status = TestRunStatus.Running,
                    CreatedAtUtc = DateTimeOffset.UtcNow,
                };

                Add(run);
                s_ActiveRunId = run.RunId;
            }

            run.StartedAtUtc = DateTimeOffset.UtcNow;
            run.LastUpdatedUtc = run.StartedAtUtc;
            run.TotalDiscoveredTests = SafeTestCaseCount(testsToRun);
        }
    }

    public static void OnTestStarted(ITestAdaptor test) {
        lock (s_Lock) {
            if (Active() is not { } run) return;
            run.ExecutedTests++;
            run.LastUpdatedUtc = DateTimeOffset.UtcNow;
            run.LastStartedTest = test.FullName;
        }
    }

    public static void OnTestFinished(ITestResultAdaptor result) {
        lock (s_Lock) {
            if (Active() is not { } run) return;
            run.LastUpdatedUtc = DateTimeOffset.UtcNow;

            switch (result.TestStatus) {
                case TestStatus.Passed:
                    run.Passed++;
                    break;
                case TestStatus.Failed:
                    run.Failed++;
                    if (run.FailedTests.Count < MaxFailuresKept) {
                        run.FailedTests.Add(new TestFailure {
                            Name = result.Test.FullName,
                            Message = Truncate(result.Message, MaxMessageChars),
                            StackTrace = TrimStack(result.StackTrace),
                            DurationMs = Math.Max(0, (result.EndTime - result.StartTime).TotalMilliseconds),
                        });
                    }

                    break;
                case TestStatus.Skipped:
                    run.Skipped++;
                    break;
                case TestStatus.Inconclusive:
                    run.Inconclusive++;
                    break;
                default:
                    run.Other++;
                    break;
            }
        }
    }

    public static void OnRunFinished(ITestResultAdaptor result) {
        lock (s_Lock) {
            if (Active() is not { } run) return;

            // The final tree is authoritative: totals counted event by event could be off after a resume.
            run.Passed = result.PassCount;
            run.Failed = result.FailCount;
            run.Skipped = result.SkipCount;
            run.Inconclusive = result.InconclusiveCount;
            // A failure outside any test case (a OneTimeSetUp or TearDown) fails the run without counting a test.
            var failed = run.Failed > 0 || result.TestStatus == TestStatus.Failed;
            Finish(run, failed ? TestRunStatus.Failed : TestRunStatus.Passed, string.IsNullOrWhiteSpace(result.Message) ? null : result.Message);
        }
    }

    public static void OnRunError(string message) {
        lock (s_Lock) {
            if (Active() is { } run) Finish(run, TestRunStatus.Error, message);
        }
    }

    // --- Internals (callers hold the lock) ---

    private static TestRunRecord? Find(string runId) => s_Runs.FirstOrDefault(run => string.Equals(run.RunId, runId, StringComparison.OrdinalIgnoreCase));

    private static TestRunRecord? Active() => s_ActiveRunId is { } id && Find(id) is { Status: TestRunStatus.Running } run ? run : null;

    private static void Finish(TestRunRecord run, string status, string? message) {
        run.Status = status;
        if (message is not null) run.RunMessage = Truncate(message, MaxMessageChars);
        run.FinishedAtUtc = DateTimeOffset.UtcNow;
        run.LastUpdatedUtc = run.FinishedAtUtc;
        if (s_ActiveRunId == run.RunId) s_ActiveRunId = null;
        Evict();
    }

    /// <summary>
    /// Mark the active run interrupted if the Test Framework no longer runs anything. When the framework's state can't
    /// be read (a version without the internal probe), only <paramref name="unknownMeansStopped"/> gives the run up.
    /// </summary>
    private static void ReconcileActiveRun(bool unknownMeansStopped) {
        if (Active() is not { } run) return;

        var busy = IsTestRunnerBusy();
        if (busy is false || busy is null && unknownMeansStopped) {
            Finish(run, TestRunStatus.Interrupted,
                "The Test Runner no longer has this run: it was dropped across a domain reload, or cancelled from the Test Runner window.");
        }
    }

    private static readonly MethodInfo? s_IsRunActive =
        typeof(TestRunnerApi).GetMethod("IsRunActive", BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null);

    /// <summary>Whether the Test Framework has a job running (internal <c>TestRunnerApi.IsRunActive</c>); null if unknown.</summary>
    private static bool? IsTestRunnerBusy() {
        try {
            return s_IsRunActive?.Invoke(null, null) as bool?;
        } catch {
            return null;
        }
    }

    private static void Add(TestRunRecord run) {
        s_Runs.Add(run);
        Evict();
    }

    private static void Evict() {
        while (s_Runs.Count > MaxRuns || s_Runs.Sum(run => run.EstimatedChars) > MaxStoredChars && s_Runs.Count > 1) {
            var oldestFinished = s_Runs.FindIndex(run => run.Status != TestRunStatus.Running);
            if (oldestFinished < 0) return;
            s_Runs.RemoveAt(oldestFinished);
        }
    }

    private static string? Truncate(string? text, int maxChars) =>
        text is null || text.Length <= maxChars ? text : text[..maxChars] + $"\n... ({text.Length - maxChars} more characters)";

    /// <summary>The first frames of a stack: enough to find the failing line, and where an exception came from.</summary>
    private static string? TrimStack(string? stackTrace) {
        if (string.IsNullOrWhiteSpace(stackTrace)) return null;

        var frames = stackTrace.Split('\n');
        var kept = frames.Length > MaxStackFrames
            ? string.Join("\n", frames.Take(MaxStackFrames)) + $"\n... ({frames.Length - MaxStackFrames} more frames)"
            : stackTrace;
        return Truncate(kept, MaxStackChars);
    }

    private static int SafeTestCaseCount(ITestAdaptor testsToRun) {
        try {
            return testsToRun.TestCaseCount;
        } catch {
            return 0;
        }
    }

    private static string SafeMode(ITestAdaptor testsToRun) {
        try {
            return testsToRun.TestMode.ToString();
        } catch {
            return "unknown";
        }
    }

    internal sealed class TestRunSnapshot {
        public List<TestRunRecord> Runs { get; set; } = [];
        public string? ActiveRunId { get; set; }
    }
}

internal static class TestRunStatus {
    public const string Running = "running";
    public const string Passed = "passed";
    public const string Failed = "failed";
    public const string Error = "error";
    public const string Cancelled = "cancelled";
    public const string Interrupted = "interrupted";
}

internal static class TestRunSource {
    public const string Mcp = "mcp";
    public const string External = "external";
}

/// <summary>One test run, as plain data so it survives a domain reload.</summary>
internal sealed class TestRunRecord {
    public string RunId { get; set; } = string.Empty;
    public string Source { get; set; } = TestRunSource.Mcp;
    public string SessionId { get; set; } = string.Empty;
    public string Status { get; set; } = TestRunStatus.Running;
    public string Mode { get; set; } = string.Empty;
    public FilterRecord? Filter { get; set; }
    public int TotalDiscoveredTests { get; set; }
    public int ExecutedTests { get; set; }
    public int Passed { get; set; }
    public int Failed { get; set; }
    public int Skipped { get; set; }
    public int Inconclusive { get; set; }
    public int Other { get; set; }
    public string? LastStartedTest { get; set; }
    public string? RunMessage { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset? StartedAtUtc { get; set; }
    public DateTimeOffset? LastUpdatedUtc { get; set; }
    public DateTimeOffset? FinishedAtUtc { get; set; }
    public List<TestFailure> FailedTests { get; set; } = [];

    /// <summary>Rough size, for the store's budget: the failure text dominates.</summary>
    internal long EstimatedChars => 256 + FailedTests.Sum(f => (long)f.Name.Length + (f.Message?.Length ?? 0) + (f.StackTrace?.Length ?? 0)) + (RunMessage?.Length ?? 0);

    public string GetSummary() {
        var sb = new StringBuilder();

        // 'ran' (executed) is the count the filter actually matched and ran; 'discovered' is the ENTIRE test
        // tree in the editor (all modes), which is NOT the filter-matched count - keeping them as separate
        // labelled numbers stops "5 passed" from being mistaken for "the filter matched exactly those 5".
        var summaryLine = Failed > 0
            ? $"Unity tests {Status.ToUpperInvariant()}: {Failed} failed, {Passed} passed of {ExecutedTests} ran"
            : $"Unity tests {Status.ToUpperInvariant()}: {Passed} passed of {ExecutedTests} ran";

        if (Skipped > 0 || Inconclusive > 0 || Other > 0) {
            summaryLine += $" | skipped {Skipped}, inconclusive {Inconclusive}, other {Other}";
        }

        sb.AppendLine(summaryLine);
        sb.AppendLine($"status: {Status}");
        sb.AppendLine($"matched & ran: {ExecutedTests}, passed: {Passed}, failed: {Failed}, skipped: {Skipped}, inconclusive: {Inconclusive}, other: {Other}");
        sb.AppendLine($"discovered (entire test tree, all modes - NOT the filter-matched count): {TotalDiscoveredTests}");

        if (Source == TestRunSource.External) {
            sb.AppendLine($"source: started outside the MCP (the Test Runner window or another tool), {Mode}; its filter isn't known");
        } else {
            sb.AppendLine($"resolved filter: {FilterRecord.Describe(Filter)}");
            if (ExecutedTests == 0 && Status is not (TestRunStatus.Running or TestRunStatus.Cancelled or TestRunStatus.Interrupted)) {
                sb.AppendLine("WARNING: the filter matched 0 tests - check the resolved filter above (wrong assembly/test name or mode?).");
            }
        }

        if (Status == TestRunStatus.Running && LastStartedTest is not null) {
            sb.AppendLine($"running: {LastStartedTest}");
        }

        sb.AppendLine($"runId: {RunId}");

        if (!string.IsNullOrWhiteSpace(RunMessage)) {
            sb.AppendLine();
            sb.AppendLine($"message: {RunMessage}");
        }

        if (FailedTests.Count > 0) {
            sb.AppendLine();
            sb.AppendLine(Failed > FailedTests.Count ? $"failures (the first {FailedTests.Count} of {Failed}):" : "failures:");

            foreach (var failure in FailedTests) {
                sb.AppendLine($"- {failure.Name}");
                if (!string.IsNullOrWhiteSpace(failure.Message)) {
                    sb.AppendLine($"  message:\n{failure.Message}");
                    sb.AppendLine();
                }

                if (!string.IsNullOrWhiteSpace(failure.StackTrace)) {
                    sb.AppendLine($"  stack: {failure.StackTrace}");
                    sb.AppendLine();
                }
            }
        }

        return sb.ToString();
    }
}

internal sealed class TestFailure {
    public string Name { get; set; } = string.Empty;
    public string? Message { get; set; }
    public string? StackTrace { get; set; }
    public double DurationMs { get; set; }
}

/// <summary>The filter a run_tests run was started with, as plain data.</summary>
internal sealed class FilterRecord {
    public string TestMode { get; set; } = string.Empty;
    public string[] AssemblyNames { get; set; } = [];
    public string[] TestNames { get; set; } = [];
    public string[] CategoryNames { get; set; } = [];
    public string[] GroupNames { get; set; } = [];
    public string? TargetPlatform { get; set; }

    public static FilterRecord From(Filter filter) => new() {
        TestMode = filter.testMode.ToString(),
        AssemblyNames = filter.assemblyNames ?? [],
        TestNames = filter.testNames ?? [],
        CategoryNames = filter.categoryNames ?? [],
        GroupNames = filter.groupNames ?? [],
        TargetPlatform = filter.targetPlatform?.ToString(),
    };

    public static string Describe(FilterRecord? filter) {
        if (filter is null) return "(none reported)";

        var scoping = new List<string>();
        Append("assemblyNames", filter.AssemblyNames);
        Append("testNames", filter.TestNames);
        Append("categoryNames", filter.CategoryNames);
        Append("groupNames", filter.GroupNames);
        if (filter.TargetPlatform is { } targetPlatform) scoping.Add($"targetPlatform={targetPlatform}");

        var parts = new List<string> { $"testMode={filter.TestMode}" };
        parts.AddRange(scoping);
        if (scoping.Count == 0) parts.Add("no name/assembly/category/group filter - runs everything in this mode");
        return string.Join(", ", parts);

        void Append(string name, string[] values) {
            if (values.Length > 0) scoping.Add($"{name}=[{string.Join(", ", values)}]");
        }
    }
}
