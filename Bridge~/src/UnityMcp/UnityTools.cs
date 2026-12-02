using System.ComponentModel;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace UnityMcp;

/// <summary>
/// MCP tools for interacting with Unity Editor.
/// </summary>
[McpServerToolType]
public sealed class UnityTools(UnityConnectionPool pool, BackgroundWork work) {
    internal const string PortParamDescription =
        "Unity Editor port. Omit when one editor is running; required when several are (list_editors shows them).";

    private const string BackgroundParamDescription =
        "Return at once instead of waiting. The outcome arrives as a background task where the client supports them, " +
        "and through get_background_result otherwise.";

    // Non-indented output: System.Text.Json's default encoder escapes '+', '<', '>', '&' and all non-ASCII to
    // \uXXXX, which mangles printable characters in returned strings. The relaxed encoder emits them verbatim.
    private static readonly JsonSerializerOptions s_OutputJson = new() {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // get_logs, clear_logs, get_test_run_status, cancel_test_run, execute_menu_item,
    // get_play_mode_state, set_play_mode, and get_invocation_result are served dynamically (#243):
    // the editor advertises them via unity.bridge.listTools and DynamicToolManager registers them on
    // connect. Only tools with bridge-side logic (multi-step waits, discovery) stay native here.

    private const string SyncAndCompileDescription =
        "Make code edits take effect: refresh assets, recompile, wait for the domain reload, and return only the " +
        "diagnostics of this compile. Includes the refresh, so don't call refresh_assets first. Takes up to ~3 minutes.";

    /// <summary>
    /// Unified refresh + recompile. Waits for in-flight compilation to settle, refreshes assets, forces a
    /// recompile, waits for completion, and reports only fresh compiler diagnostics.
    /// </summary>
    [McpServerTool(Name = "sync_and_compile"), Description(SyncAndCompileDescription)]
    public async Task<CallToolResult> SyncAndCompile(
        [Description(BackgroundParamDescription)] bool background = false,
        [Description(PortParamDescription)] int? port = null,
        CancellationToken ct = default
    ) {
        var resolution = PortResolver.Resolve(port, EditorDiscovery.GetAvailableEditors());
        if (resolution.Error is { } resolveError) return Error(resolveError);
        var targetPort = resolution.Port!.Value;

        // Snapshot the discovery entry BEFORE connecting. If the editor is mid-reload, AcquireAsync waits that reload
        // out, and by the time we could read the entry afterwards it says 'ready' - the very compile we should be
        // joining would have become invisible and we would force a second one.
        var entryAtArrival = EditorDiscovery.FindEditorByPort(targetPort);

        var (unity, connectionError) = await EditorAvailability.AcquireAsync(pool, targetPort, ct);
        if (connectionError is not null) return Error(connectionError);

        if (background) {
            return work
                .StartCompile(targetPort, jobCt => RunSyncAndCompileAsync(unity!, entryAtArrival, () => EditorDiscovery.FindEditorByPort(targetPort), jobCt))
                .Started("Compiling in the background.");
        }

        return await RunSyncAndCompileAsync(unity!, entryAtArrival, () => EditorDiscovery.FindEditorByPort(targetPort), ct);
    }

    /// <summary>
    /// The self-contained refresh -> wait -> compile -> wait -> fresh-diagnostics operation behind
    /// <c>sync_and_compile</c>. Never trips over an in-flight compile because it
    /// drains any pending import/compile before starting its own, and marks the log-buffer position so only
    /// diagnostics produced by this compile are returned.
    /// </summary>
    /// <param name="entryAtArrival">The editor's discovery entry as it was when the call arrived, before any connection wait; used to join a compile already in flight.</param>
    /// <param name="registryProbe">Re-reads the entry later, to notice a compile that started while we were still draining.</param>
    internal static async Task<CallToolResult> RunSyncAndCompileAsync(IUnityConnection unity, EditorInstance? entryAtArrival, Func<EditorInstance?> registryProbe, CancellationToken ct) {
        var arrivedAt = DateTimeOffset.UtcNow;

        // Step 0: Was a compile we did not start already running when the call arrived (the user focused the editor
        // a moment ago, say)? If the editor advertised when it started, join it instead of paying for a second one.
        if (DetectInFlightCompile(entryAtArrival) is { } inFlight) {
            return await JoinInFlightCompileAsync(unity, inFlight, ct);
        }

        // Drain any import/compile already in flight whose start we cannot place (older plugin, or a bare asset
        // import), so our forced recompile does not collide with it. Best-effort; a timeout here is not fatal.
        await WaitForCompilationIdleAsync(unity, TimeSpan.FromSeconds(60), ct);

        // A compile that began after we arrived (the editor got focus while we were draining) is just as joinable:
        // nothing has been sent yet, and its start time is on record even though the editor is idle again by now.
        if (registryProbe()?.CompilationStartedAt is { } startedMeanwhile && startedMeanwhile > arrivedAt) {
            return await JoinInFlightCompileAsync(unity, startedMeanwhile, ct);
        }

        // Step 1: Mark the buffer position. Only diagnostics stamped strictly after this are "fresh".
        var marker = DateTimeOffset.UtcNow;

        // Step 2: Trigger recompile. The plugin's recompile command refreshes the Asset Database and then
        // calls RequestScriptCompilation, so this single command performs both the refresh and the compile.
        try {
            var recompileResponse = await unity.SendAsync("unity.bridge.recompile", null, ct);
            if (!recompileResponse.Success && recompileResponse.Error is not null) {
                // e.g. "cannot recompile in play mode" - surface directly; nothing was triggered.
                return Error(recompileResponse.Error.Message);
            }
        } catch {
            // Expected - the connection can drop as the domain reloads.
        }

        // Step 3: Wait for Unity to come back after a possible domain reload.
        await Task.Delay(1000, ct);
        var reconnected = await unity.WaitForConnectionAsync(
            timeout: TimeSpan.FromSeconds(60),
            pollInterval: TimeSpan.FromMilliseconds(500),
            ct);
        if (!reconnected) {
            return Error("Timed out waiting for Unity to reconnect after recompile. The Editor may still be compiling or may have encountered a fatal error.");
        }

        // Step 4: Wait for compilation + asset import to finish.
        await Task.Delay(500, ct);
        var settled = await WaitForCompilationIdleAsync(unity, TimeSpan.FromSeconds(120), ct);

        // Step 5: Report only diagnostics produced after the marker.
        return await BuildFreshDiagnosticsResultAsync(unity, marker, settled, ct);
    }

    /// <summary>
    /// A compile that was already running when a <c>sync_and_compile</c> call arrived, as far as the discovery
    /// entry can tell: the editor is <c>compiling</c>, or <c>reloading</c> because of a compile, and it recorded
    /// when that compile started. Anything less (older plugin, a bare asset import, a reload no compile caused)
    /// yields null and the caller falls back to draining and forcing its own compile.
    /// </summary>
    internal static DateTimeOffset? DetectInFlightCompile(EditorInstance? entry) =>
        entry is { CompilationStartedAt: { } startedAt } && (entry.IsCompiling || entry.IsReloading) ? startedAt : null;

    /// <summary>
    /// Ride a compile that is already in flight instead of starting another: wait for it to settle, ask the asset
    /// database whether anything changed since it began (the editor's own dirty check), compile again only if that
    /// refresh kicked one off, and report every diagnostic since the original compile started.
    /// </summary>
    private static async Task<CallToolResult> JoinInFlightCompileAsync(IUnityConnection unity, DateTimeOffset compileStartedAt, CancellationToken ct) {
        // The marker is the in-flight compile's own start, so its errors count as fresh even though we did not ask
        // for them. Its per-assembly errors may already be in the buffer by now; that is exactly why the arrival
        // time would be the wrong marker.
        var marker = compileStartedAt;

        var settled = await WaitForCompilationIdleAsync(unity, TimeSpan.FromSeconds(120), ct);

        // Anything edited after that compile began is still unimported. Refresh; if Unity finds work, a second
        // compile (and possibly a reload) follows and the marker covers it too.
        var refreshTriggeredMore = true;
        try {
            var refreshResponse = await unity.SendAsync("unity.bridge.refreshAssets", null, ct);
            if (refreshResponse.Success) {
                await Task.Delay(250, ct);
                refreshTriggeredMore = await IsCompilingOrUpdatingAsync(unity, ct) != false;
            }
        } catch {
            // Connection dropped: the refresh itself started a reload.
        }

        if (refreshTriggeredMore) {
            await Task.Delay(1000, ct);
            var reconnected = await unity.WaitForConnectionAsync(TimeSpan.FromSeconds(60), TimeSpan.FromMilliseconds(500), ct);
            if (!reconnected) {
                return Error("Timed out waiting for Unity to reconnect after recompile. The Editor may still be compiling or may have encountered a fatal error.");
            }

            await Task.Delay(500, ct);
            settled = await WaitForCompilationIdleAsync(unity, TimeSpan.FromSeconds(120), ct);
        }

        var note = refreshTriggeredMore
            ? "Joined a compile that was already running; newer edits triggered a further compile."
            : "Joined a compile that was already running; no edits were newer than it, so no second compile was needed.";
        return await BuildFreshDiagnosticsResultAsync(unity, marker, settled, ct, note);
    }

    /// <summary>
    /// Poll compilation status until Unity reports neither compiling nor updating, surviving disconnects.
    /// Returns true when it settled, false on timeout.
    /// </summary>
    private static async Task<bool> WaitForCompilationIdleAsync(IUnityConnection unity, TimeSpan timeout, CancellationToken ct) {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested) {
            try {
                var statusResponse = await unity.SendAsync("unity.bridge.getCompilationStatus", null, ct);
                if (statusResponse is { Success: true, Result: not null }) {
                    var isCompiling = statusResponse.Result.Value.TryGetProperty("isCompiling", out var c) && c.GetBoolean();
                    var isUpdating = statusResponse.Result.Value.TryGetProperty("isUpdating", out var u) && u.GetBoolean();
                    if (!isCompiling && !isUpdating) return true;
                }
            } catch {
                await unity.WaitForConnectionAsync(TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(500), ct);
            }

            await Task.Delay(500, ct);
        }

        return false;
    }

    /// <summary>
    /// Fetch error logs, keep only those stamped after <paramref name="marker"/>, parse them into structured
    /// compiler diagnostics, and render the result. Success when no fresh errors; Error otherwise.
    /// </summary>
    internal static async Task<CallToolResult> BuildFreshDiagnosticsResultAsync(IUnityConnection unity, DateTimeOffset marker, bool settled, CancellationToken ct, string? note = null) {
        var prefix = note is null ? "" : note + "\n\n";
        UnityResponse logsResponse;
        try {
            logsResponse = await unity.SendAsync("unity.bridge.getLogs", new { count = 200, minLevel = "error" }, ct);
        } catch {
            return Error("Recompile triggered, but the console log could not be read to confirm the result. Check the Unity Editor manually.");
        }

        if (logsResponse is not { Success: true, Result: not null }) {
            return settled
                ? Success("Compilation completed. (Console log was unavailable, so no diagnostics could be confirmed.)")
                : Error("Compilation may still be running and diagnostics could not be read. Check the Unity Editor.");
        }

        var fresh = UnityLogRecord.Since(UnityLogRecord.ReadAll(logsResponse.Result.Value), marker);

        var diagnostics = new List<CompilerDiagnostic>();
        var otherErrors = new List<UnityLogRecord>();
        foreach (var record in fresh) {
            if (CompilerDiagnostic.TryParse(record.Message, out var diagnostic)) {
                diagnostics.Add(diagnostic);
            } else {
                otherErrors.Add(record);
            }
        }

        if (diagnostics.Count == 0 && otherErrors.Count == 0) {
            return Success(prefix + (settled
                ? "Compilation completed successfully with no errors."
                : "Compilation reported no new errors, but did not confirm idle within the timeout - verify in the Unity Editor if in doubt."));
        }

        var sb = new StringBuilder();
        sb.Append(prefix);
        var total = diagnostics.Count + otherErrors.Count;
        sb.AppendLine($"Compilation FAILED with {total} new error(s):");
        sb.AppendLine();

        // One missing type or analyzer can produce hundreds of errors. The first ones show what is wrong and
        // the counts by code show how far it spreads; listing the rest only costs the caller tokens.
        foreach (var diagnostic in diagnostics.Take(MaxListedDiagnostics)) {
            sb.AppendLine(diagnostic.ToDisplayLine());
        }

        if (diagnostics.Count > MaxListedDiagnostics) {
            var byCode = diagnostics
                .GroupBy(diagnostic => diagnostic.Code ?? "no code")
                .OrderByDescending(group => group.Count())
                .Select(group => $"{group.Key} x{group.Count()}");
            sb.AppendLine($"... and {diagnostics.Count - MaxListedDiagnostics} more compiler error(s), not listed. All {diagnostics.Count} by code: {string.Join(", ", byCode)}.");
        }

        foreach (var record in otherErrors.Take(MaxListedOtherErrors)) {
            sb.AppendLine($"[{record.Level.ToUpperInvariant()}] {record.Message}");
        }

        if (otherErrors.Count > MaxListedOtherErrors) {
            sb.AppendLine($"... and {otherErrors.Count - MaxListedOtherErrors} more error(s) that are not compiler diagnostics, not listed. Read them with 'get_logs'.");
        }

        return Error(sb.ToString());
    }

    private const int MaxListedDiagnostics = 30;
    private const int MaxListedOtherErrors = 10;

    /// <summary>
    /// Refresh the Unity Asset Database to detect external file changes, and report whether the refresh
    /// triggered a compile/import.
    /// </summary>
    [McpServerTool(Name = "refresh_assets"), Description("Refresh the Asset Database. Reports whether it started a compile, but doesn't wait for it or return diagnostics: to apply code edits, use sync_and_compile.")]
    public async Task<CallToolResult> RefreshAssets(
        [Description(PortParamDescription)] int? port = null,
        CancellationToken ct = default
    ) {
        var (unity, _, connectionError) = await ResolveConnectionAsync(port, ct);
        if (connectionError is not null) return connectionError;
        var response = await unity!.SendAsync("unity.bridge.refreshAssets", null, ct);
        if (ToErrorResult(response) is { } errorResult) return errorResult;

        // Refresh() returns after queuing an import; a triggered compile flips isCompiling/isUpdating shortly
        // after. Give it a moment, then observe so the caller knows a reload is now in flight.
        await Task.Delay(250, ct);
        var triggered = await IsCompilingOrUpdatingAsync(unity!, ct);

        return triggered switch {
            true => Success("Asset database refreshed. This triggered a recompilation/import (domain reload in progress); " +
                            "other calls to this editor may fail until it settles. Use 'sync_and_compile' to refresh, wait, and get diagnostics in one step."),
            false => Success("Asset database refreshed. No compilation or import was triggered."),
            null => Success("Asset database refreshed. (Could not determine whether a compilation was triggered.)"),
        };
    }

    /// <summary>
    /// Query the editor's compilation status. Returns true when compiling/updating, false when idle,
    /// and null when the status could not be read.
    /// </summary>
    private static async Task<bool?> IsCompilingOrUpdatingAsync(IUnityConnection unity, CancellationToken ct) {
        try {
            var statusResponse = await unity.SendAsync("unity.bridge.getCompilationStatus", null, ct);
            if (statusResponse is { Success: true, Result: not null }) {
                var isCompiling = statusResponse.Result.Value.TryGetProperty("isCompiling", out var c) && c.GetBoolean();
                var isUpdating = statusResponse.Result.Value.TryGetProperty("isUpdating", out var u) && u.GetBoolean();
                return isCompiling || isUpdating;
            }
        } catch {
            // Connection may have dropped because the refresh kicked off a domain reload - that itself means
            // a compile was triggered.
            return true;
        }

        return null;
    }

    /// <summary>
    /// Invoke any managed method in the Unity process via reflection.
    /// </summary>
    [McpServerTool(Name = "invoke_managed_method"), Description("Invoke a managed method in the editor by reflection. Runs on the main thread, so a long synchronous call stalls other requests to the editor. An async method (Task, UniTask) is awaited without blocking the editor.")]
    public async Task<CallToolResult> InvokeManagedMethod(
        [Description("Fully-qualified type name (e.g., 'UnityEditor.EditorApplication')")] string typeName,
        [Description("Method name to invoke")] string methodName,
        [Description("Optional assembly short name if type resolution needs it")] string? assemblyName = null,
        [Description("Optional list of parameter type names to disambiguate overloads")] string[]? parameterTypeNames = null,
        [Description("Optional generic type argument names for generic methods")] string[]? genericTypeNames = null,
        [Description("JSON-serializable argument list")] object[]? arguments = null,
        [Description("Invoke as instance method instead of static")] bool invokeOnInstance = false,
        [Description("Constructor arguments when invokeOnInstance=true")] object[]? constructorArguments = null,
        [Description("Allow non-public members")] bool includeNonPublic = false,
        [Description("For an async method: " + BackgroundParamDescription)] bool background = false,
        [Description(PortParamDescription)] int? port = null,
        CancellationToken ct = default
    ) {
        var (unity, targetPort, connectionError) = await ResolveConnectionAsync(port, ct);
        if (connectionError is not null) return connectionError;

        var parameters = new Dictionary<string, object?> {
            ["typeName"] = typeName,
            ["methodName"] = methodName,
            ["invokeOnInstance"] = invokeOnInstance,
            ["includeNonPublic"] = includeNonPublic,
            ["arguments"] = arguments ?? [],
            ["constructorArguments"] = constructorArguments ?? [],
        };

        if (!string.IsNullOrWhiteSpace(assemblyName)) parameters["assemblyName"] = assemblyName;
        if (parameterTypeNames is { Length: > 0 }) parameters["parameterTypeNames"] = parameterTypeNames;
        if (genericTypeNames is { Length: > 0 }) parameters["genericTypeNames"] = genericTypeNames;

        // The editor waits for an async method on its main thread, which the method's continuations may need, so it
        // only waits briefly and then hands back an invocation to poll. A background call skips even that wait.
        if (background) parameters["waitMs"] = 0;

        var response = await unity!.SendAsync("unity.bridge.invokeManagedMethod", parameters, ct);
        if (ToErrorResult(response) is { } errorResult) return errorResult;

        if (response.Result is not { } result) {
            return Success("Method invocation succeeded with no result payload.");
        }

        if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("pending", out var pending) && pending.ValueKind == JsonValueKind.True
            && result.TryGetProperty("invocationId", out var id) && id.GetString() is { Length: > 0 } invocationId) {
            var handle = new BackgroundHandle(targetPort, BackgroundHandle.Invocation, invocationId);
            return background
                ? handle.Started($"{methodName} is running in the background.")
                : await work.WaitAsync(handle, ct);
        }

        return Success(Serialize(result));
    }

    /// <summary>
    /// The fallback for clients without MCP tasks: read background work by the taskId its call returned.
    /// </summary>
    [McpServerTool(Name = "get_background_result"), Description("Outcome of a call made with background: true, by the taskId it returned. Says so if the work is still running. Not needed when the call became a background task.")]
    public async Task<CallToolResult> GetBackgroundResult(
        [Description("The taskId the background call returned")] string taskId,
        CancellationToken ct = default
    ) {
        if (!BackgroundHandle.TryParse(taskId, out var handle)) {
            return Error($"'{taskId}' is not a taskId from this server. A background call returns one that looks like '9100-test-...'.");
        }

        return BackgroundWork.ToToolResult(await work.GetAsync(handle, ct));
    }

    /// <summary>
    /// Run Unity tests and optionally wait for completion.
    /// </summary>
    [McpServerTool(Name = "run_tests"), Description("Run Unity tests and return a summary. With no filter, runs every test of the mode.")]
    public async Task<CallToolResult> RunTests(
        [Description("Test mode: EditMode or PlayMode")] string testMode = "EditMode",
        [Description("Filter by test assembly names (without .dll)")] string[]? assemblyNames = null,
        [Description("Filter by test names, matched as prefixes: a namespace, a class, or one test's full name. A typo matches nothing, so check the echoed matched count.")] string[]? testNames = null,
        [Description("Filter by NUnit category names")] string[]? categoryNames = null,
        [Description("Filter by Unity test groups")] string[]? groupNames = null,
        [Description("Optional Unity build target name")] string? targetPlatform = null,
        [Description(BackgroundParamDescription)] bool background = false,
        [Description(PortParamDescription)] int? port = null,
        CancellationToken ct = default
    ) {
        var (unity, targetPort, connectionError) = await ResolveConnectionAsync(port, ct);
        if (connectionError is not null) return connectionError;

        var parameters = new Dictionary<string, object?> {
            ["testMode"] = testMode,
        };

        if (assemblyNames is { Length: > 0 }) parameters["assemblyNames"] = assemblyNames;
        if (testNames is { Length: > 0 }) parameters["testNames"] = testNames;
        if (categoryNames is { Length: > 0 }) parameters["categoryNames"] = categoryNames;
        if (groupNames is { Length: > 0 }) parameters["groupNames"] = groupNames;
        if (!string.IsNullOrWhiteSpace(targetPlatform)) parameters["targetPlatform"] = targetPlatform;

        // The Test Runner stays busy for a moment after a run finishes (its cleanup), so a run_tests right after another
        // is refused as busy; wait that out rather than fail.
        var busyDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        var startResponse = await unity!.SendAsync("unity.bridge.runTests", parameters, ct);
        while (startResponse is { Success: false, Error.Code: "BUSY" } && DateTime.UtcNow < busyDeadline) {
            await Task.Delay(250, ct);
            startResponse = await unity.SendAsync("unity.bridge.runTests", parameters, ct);
        }

        if (ToErrorResult(startResponse) is { } startError) return startError;

        if (startResponse.Result is not { } startResult) {
            return Error("Unity started test execution but did not return run metadata.");
        }

        var runId = startResult.TryGetProperty("runId", out var runIdElement) ? runIdElement.GetString() : null;
        if (string.IsNullOrWhiteSpace(runId)) {
            return Error("Unity started test execution but did not return a runId.");
        }

        // The run is the editor's from here on: it survives domain reloads there, and its runId is all that is needed
        // to read it, from this call or a later one.
        var handle = new BackgroundHandle(targetPort, BackgroundHandle.Test, runId);
        return background ? handle.Started("Started Unity test run.") : await work.WaitAsync(handle, ct);
    }

    /// <summary>
    /// List all available Unity Editor instances.
    /// </summary>
    [McpServerTool(Name = "list_editors"), Description("List the running Unity Editors with their ports, marking the ones the bridge is connected to.")]
    public CallToolResult ListEditors() {
        var editors = EditorDiscovery.GetAvailableEditors();

        if (editors.Count == 0) {
            return Error("No Unity Editor instances found. Make sure Unity is running with the MCP plugin installed.");
        }

        var sb = new StringBuilder();
        sb.AppendLine($"Found {editors.Count} Unity Editor instance(s):");
        sb.AppendLine();

        foreach (var editor in editors) {
            var marker = pool.IsConnected(editor.Port) ? " [CONNECTED]" : "";

            sb.AppendLine($"  Port {editor.Port}:{marker}");
            sb.AppendLine($"    Project: {editor.ProjectName}");
            sb.AppendLine($"    Path: {editor.ProjectPath}");
            sb.AppendLine($"    PID: {editor.ProcessId}");
            if (editor.IsReloading || editor.IsCompiling) {
                var since = editor.StateChangedAt is { } at ? $" for {(DateTimeOffset.UtcNow - at).TotalSeconds:F0}s" : "";
                sb.AppendLine($"    State: {editor.State}{since}");
            }
            sb.AppendLine();
        }

        return Success(sb.ToString());
    }

    // Helper methods

    /// <summary>
    /// Resolve which editor a call targets (explicit port, else the only running editor) and return an open pooled
    /// connection to it. Each editor has its own pooled connection, so resolving one never disturbs the connections
    /// other consumers are using.
    /// </summary>
    private async Task<(IUnityConnection? Connection, int Port, CallToolResult? Error)> ResolveConnectionAsync(int? port, CancellationToken ct) {
        var resolution = PortResolver.Resolve(port, EditorDiscovery.GetAvailableEditors());
        if (resolution.Error is { } resolveError) {
            return (null, 0, Error(resolveError));
        }

        var targetPort = resolution.Port!.Value;
        var (connection, connectionError) = await EditorAvailability.AcquireAsync(pool, targetPort, ct);
        return connectionError is not null ? (null, targetPort, Error(connectionError)) : (connection, targetPort, null);
    }

    internal static string Serialize(JsonElement value) => JsonSerializer.Serialize(value, s_OutputJson);

    internal static CallToolResult? ToErrorResult(UnityResponse response) {
        if (response.Success) return null;

        var errorText = response.Error is not null
            ? $"Unity error [{response.Error.Code}]: {response.Error.Message}"
            : "Unity command failed with unknown error";

        return Error(errorText);
    }

    internal static CallToolResult Success(string message) => new() {
        Content = [new TextContentBlock { Text = message }],
        IsError = false,
    };

    internal static CallToolResult Error(string message) => new() {
        Content = [new TextContentBlock { Text = message }],
        IsError = true,
    };
}
