// ReSharper disable once CheckNamespace

namespace System;

internal static class DotnetPolyfills {
#if !NET5_0_OR_GREATER
    // The BCL has Environment.ProcessId since .NET 5, and a type's own static members win over extension members.
    private static readonly int s_ProcessId = GetProcessId();

    private static int GetProcessId() {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return process.Id;
    }

    extension(Environment) {
        public static int ProcessId => s_ProcessId;
    }
#endif
}
