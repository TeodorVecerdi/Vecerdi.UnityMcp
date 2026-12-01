using System;
using System.Reflection;
using UnityEditor.Compilation;

namespace Vecerdi.UnityMcp.Commands;

/// <summary>
/// Requests a script compilation from whichever pipeline the editor compiles with.
/// </summary>
/// <remarks>
/// In MSBuild compilation mode (<c>-enable-msbuild</c>) on Unity 6000.7 the public
/// <see cref="CompilationPipeline.RequestScriptCompilation()"/> still runs Bee, which compiles nothing in that mode
/// and empties <c>Library/ScriptAssemblies</c>. MSBuild mode has an internal entry point of its own, bound here by
/// reflection; when it cannot be found the public call is used.
/// </remarks>
internal static class ScriptCompilationRequest {
    private const BindingFlags StaticMembers = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    /// <summary>Whether the editor compiles scripts with MSBuild instead of Bee.</summary>
    public static bool IsUsingMSBuild =>
        typeof(CompilationPipeline).GetMethod("IsUsingMSBuild", StaticMembers, null, Type.EmptyTypes, null)?.Invoke(null, null) is true;

    /// <param name="reason">Shown in the editor log next to the request (MSBuild mode only).</param>
    public static void Request(string reason) {
        if (IsUsingMSBuild) {
            var requestMSBuildCompilation = typeof(CompilationPipeline).Assembly
                .GetType("UnityEditor.Scripting.ScriptCompilation.MsBuild.MsBuildCompilationInterface")
                ?.GetMethod("RequestMsBuildScriptCompilation", StaticMembers, null, new[] { typeof(bool), typeof(string) }, null);
            if (requestMSBuildCompilation is not null) {
                // First argument: run a NuGet restore before building. Unity restores by itself when project files change.
                requestMSBuildCompilation.Invoke(null, new object[] { false, reason });
                return;
            }
        }

        CompilationPipeline.RequestScriptCompilation();
    }
}
