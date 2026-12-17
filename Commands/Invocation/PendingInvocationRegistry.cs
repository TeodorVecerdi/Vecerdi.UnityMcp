using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Unity.Scripting.LifecycleManagement;

namespace Vecerdi.UnityMcp.Commands;

/// <summary>
/// Invocations that outlived <c>invoke_managed_method</c>'s wait, and their outcomes (#387, #556).
/// </summary>
/// <remarks>
/// <para>
/// A live invocation is its <see cref="Task"/>. A sweep on the main thread (every editor update, and before every
/// poll) turns a finished one into an <see cref="InvocationOutcome"/>: the return value serialized once, so every read
/// gives the same answer and the returned objects aren't kept alive, then drops the task. Outcomes are recorded by
/// polling <c>IsCompleted</c>, not by a continuation, which on CoreCLR could run unloaded code after a reload.
/// </para>
/// <para>
/// Retention: the last <see cref="MaxOutcomes"/> outcomes, within a size budget, oldest first. Reading an outcome
/// doesn't remove it, there is no time limit, and a recompile doesn't evict. Outcomes survive domain reloads; a task
/// still running when the code reloads dies with it and is recorded as <c>interrupted</c>, with its method and how
/// long it ran. Everything is forgotten when the editor quits. A return value too large to carry across a reload
/// (<see cref="MaxCarriedValueChars"/>) is replaced there by a note of its size.
/// </para>
/// </remarks>
[NoAutoStaticsCleanup]
internal static class PendingInvocationRegistry {
    public const int MaxOutcomes = 50;
    private const int MaxCarriedValueChars = 256 * 1024;
    private const long MaxStoredChars = 1_000_000;
    private const int MaxStackChars = 8_000;
    private const string SnapshotKey = "Vecerdi.UnityMcp.Invocations";

    private static readonly JsonSerializerOptions s_Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private sealed record Live(Task Task, string Method, DateTimeOffset StartedUtc);

    private static readonly Lock s_Lock = new();
    private static readonly Dictionary<string, Live> s_Live = [];
    private static List<InvocationOutcome> s_Outcomes = [];

    /// <summary>Restore the outcomes from before the reload. Once per code load, on the main thread.</summary>
    public static void Initialize() {
        if (SessionSnapshot.Restore<List<InvocationOutcome>>(SnapshotKey) is { } outcomes) {
            s_Outcomes = outcomes;
        }

        SessionSnapshot.SaveOnReload(nameof(PendingInvocationRegistry), SnapshotKey, () => {
            lock (s_Lock) {
                Sweep();
                var now = DateTimeOffset.UtcNow;
                foreach (var (id, live) in s_Live) {
                    Record(new InvocationOutcome {
                        Id = id,
                        Method = live.Method,
                        Status = InvocationStatus.Interrupted,
                        StartedAtUtc = live.StartedUtc,
                        FinishedAtUtc = now,
                    });
                }

                // Drop the tasks: nothing from this code load may stay reachable once it unloads.
                s_Live.Clear();
                return s_Outcomes.Select(outcome => outcome.ForCarrying(MaxCarriedValueChars)).ToList();
            }
        });
    }

    public static string Register(Task task, string method) {
        var id = Guid.NewGuid().ToString("N")[..12];
        lock (s_Lock) {
            s_Live[id] = new Live(task, method, DateTimeOffset.UtcNow);
        }

        return id;
    }

    /// <summary>Record the invocations that have finished. On the main thread: serializing reads Unity objects.</summary>
    public static void Sweep() {
        lock (s_Lock) {
            if (s_Live.Count == 0) return;

            foreach (var (id, live) in s_Live.Where(entry => entry.Value.Task.IsCompleted).ToList()) {
                s_Live.Remove(id);
                Record(Capture(id, live));
            }
        }
    }

    /// <summary>The invocation's state: running (with its method and start), an outcome, or null when unknown.</summary>
    public static (InvocationOutcome? Outcome, string? RunningMethod, TimeSpan Elapsed) Find(string id) {
        Sweep();
        lock (s_Lock) {
            if (s_Live.TryGetValue(id, out var live)) {
                return (null, live.Method, DateTimeOffset.UtcNow - live.StartedUtc);
            }

            return (s_Outcomes.FirstOrDefault(outcome => outcome.Id == id), null, default);
        }
    }

    /// <summary>Invocations still running.</summary>
    public static int Count {
        get {
            lock (s_Lock) {
                return s_Live.Count;
            }
        }
    }

    private static InvocationOutcome Capture(string id, Live live) {
        var outcome = new InvocationOutcome {
            Id = id,
            Method = live.Method,
            StartedAtUtc = live.StartedUtc,
            FinishedAtUtc = DateTimeOffset.UtcNow,
        };

        if (live.Task.IsCanceled) {
            outcome.Status = InvocationStatus.Cancelled;
        } else if (live.Task.IsFaulted) {
            var inner = live.Task.Exception?.GetBaseException() ?? new Exception("Unknown failure");
            outcome.Status = InvocationStatus.Failed;
            outcome.ErrorMessage = inner.Message;
            outcome.ExceptionType = inner.GetType().FullName;
            outcome.StackTrace = inner.StackTrace is { Length: > MaxStackChars } stack ? stack[..MaxStackChars] : inner.StackTrace;
        } else {
            outcome.Status = InvocationStatus.Completed;
            try {
                var value = BridgeInvokeManagedMethodCommand.SerializeResult(BridgeInvokeManagedMethodCommand.ExtractTaskResult(live.Task));
                outcome.ReturnValueJson = JsonSerializer.Serialize(value, s_Json);
            } catch (Exception ex) {
                outcome.Status = InvocationStatus.Failed;
                outcome.ErrorMessage = $"The method returned, but its result could not be serialized: {ex.Message}";
                outcome.ExceptionType = ex.GetType().FullName;
            }
        }

        return outcome;
    }

    private static void Record(InvocationOutcome outcome) {
        s_Outcomes.Add(outcome);
        while (s_Outcomes.Count > MaxOutcomes) s_Outcomes.RemoveAt(0);

        // Over budget: first reduce the largest return values to a note of their size, so one huge value doesn't
        // push out every other outcome (unread ones included), then evict the oldest.
        while (s_Outcomes.Sum(o => o.EstimatedChars) > MaxStoredChars) {
            var largest = s_Outcomes.Where(o => o.ReturnValueJson is { Length: > MaxCarriedValueChars })
                .OrderByDescending(o => o.ReturnValueJson!.Length).FirstOrDefault();
            if (largest is not null) {
                largest.ReturnValueDroppedChars = largest.ReturnValueJson!.Length;
                largest.ReturnValueJson = null;
            } else if (s_Outcomes.Count > 1) {
                s_Outcomes.RemoveAt(0);
            } else {
                break;
            }
        }
    }
}

internal static class InvocationStatus {
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
    public const string Interrupted = "interrupted";
}

/// <summary>How an invocation ended, as plain data so it survives a domain reload.</summary>
internal sealed class InvocationOutcome {
    public string Id { get; set; } = string.Empty;
    public string Method { get; set; } = string.Empty;
    public string Status { get; set; } = InvocationStatus.Completed;
    public DateTimeOffset StartedAtUtc { get; set; }
    public DateTimeOffset FinishedAtUtc { get; set; }

    /// <summary>The return value as JSON (<c>null</c> for a void method); absent when it was too large to keep.</summary>
    public string? ReturnValueJson { get; set; }

    /// <summary>Set instead of <see cref="ReturnValueJson"/> when the value was too large to keep, in memory or across a reload.</summary>
    public int? ReturnValueDroppedChars { get; set; }

    public string? ErrorMessage { get; set; }
    public string? ExceptionType { get; set; }
    public string? StackTrace { get; set; }

    internal long EstimatedChars => 256 + (ReturnValueJson?.Length ?? 0) + (ErrorMessage?.Length ?? 0) + (StackTrace?.Length ?? 0);

    /// <summary>This outcome as it crosses a reload: whole, unless its value is over <paramref name="maxValueChars"/>.</summary>
    internal InvocationOutcome ForCarrying(int maxValueChars) {
        if (ReturnValueJson is not { } json || json.Length <= maxValueChars) return this;

        var carried = (InvocationOutcome)MemberwiseClone();
        carried.ReturnValueJson = null;
        carried.ReturnValueDroppedChars = json.Length;
        return carried;
    }
}
