namespace UnityMcp;

/// <summary>
/// Outcome of resolving which editor port a tool call should target.
/// </summary>
public readonly record struct PortResolution {
    private PortResolution(int? port, string? error) {
        Port = port;
        Error = error;
    }

    /// <summary>The resolved port, or <c>null</c> when resolution failed.</summary>
    public int? Port { get; }

    /// <summary>A human-readable error, or <c>null</c> when resolution succeeded.</summary>
    public string? Error { get; }

    public bool IsResolved => Error is null;

    public static PortResolution Resolved(int port) => new(port, null);
    public static PortResolution Failed(string error) => new(null, error);
}

/// <summary>
/// Pure resolution of the editor a tool call should target: the explicit port, else the only running editor. There is
/// no default selection (#676): every agent of a session shares one bridge process, so a default one agent set would
/// redirect the others' calls.
/// </summary>
public static class PortResolver {
    public static PortResolution Resolve(int? explicitPort, IReadOnlyList<EditorInstance> availableEditors) {
        if (explicitPort is { } port) return PortResolution.Resolved(port);

        return availableEditors.Count switch {
            1 => PortResolution.Resolved(availableEditors[0].Port),
            0 => PortResolution.Failed("No Unity Editor instances found. Make sure Unity is running with the MCP plugin installed."),
            _ => PortResolution.Failed(
                $"{availableEditors.Count} Unity Editors are running; pass 'port' to pick one: " +
                string.Join(", ", availableEditors.Select(e => $"{e.Port} ({e.ProjectName})")) + "."),
        };
    }
}
