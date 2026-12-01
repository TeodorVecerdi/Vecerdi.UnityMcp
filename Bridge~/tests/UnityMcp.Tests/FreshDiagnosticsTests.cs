using ModelContextProtocol.Protocol;
using UnityMcp;
using Xunit;

namespace UnityMcp.Tests;

public sealed class FreshDiagnosticsTests {
    private static string TextOf(CallToolResult result) =>
        string.Join("\n", result.Content.OfType<TextContentBlock>().Select(b => b.Text));

    [Fact]
    public async Task BuildFreshDiagnostics_NoErrorsAfterMarker_ReportsSuccess() {
        var marker = DateTimeOffset.UtcNow;
        var connection = new ScriptedUnityConnection((command, _) =>
            command == "unity.bridge.getLogs"
                ? ScriptedUnityConnection.LogsResponse(("error", "old runtime error", marker.AddSeconds(-5)))
                : new UnityResponse { Success = true });

        var result = await UnityTools.BuildFreshDiagnosticsResultAsync(connection, marker, settled: true, CancellationToken.None);

        Assert.False(result.IsError ?? false);
        Assert.Contains("no errors", TextOf(result));
    }

    [Fact]
    public async Task BuildFreshDiagnostics_ExcludesStaleErrors_ButReportsFreshOnes() {
        var marker = DateTimeOffset.UtcNow;
        var connection = new ScriptedUnityConnection((command, _) =>
            command == "unity.bridge.getLogs"
                ? ScriptedUnityConnection.LogsResponse(
                    ("error", "NullReferenceException from a previous play session", marker.AddSeconds(-10)),
                    ("error", "Assets/Scripts/Foo.cs(12,20): error CS0103: The name 'x' does not exist", marker.AddSeconds(2)))
                : new UnityResponse { Success = true });

        var result = await UnityTools.BuildFreshDiagnosticsResultAsync(connection, marker, settled: true, CancellationToken.None);

        var text = TextOf(result);
        Assert.True(result.IsError);
        Assert.Contains("Compilation FAILED with 1 new error", text);
        Assert.Contains("Assets/Scripts/Foo.cs(12,20): error CS0103", text);
        Assert.DoesNotContain("NullReferenceException", text);
    }

    [Fact]
    public async Task BuildFreshDiagnostics_UnparseableFreshError_StillSurfacedRaw() {
        var marker = DateTimeOffset.UtcNow;
        var connection = new ScriptedUnityConnection((command, _) =>
            command == "unity.bridge.getLogs"
                ? ScriptedUnityConnection.LogsResponse(
                    ("error", "Internal compiler error: something exploded", marker.AddSeconds(1)))
                : new UnityResponse { Success = true });

        var result = await UnityTools.BuildFreshDiagnosticsResultAsync(connection, marker, settled: true, CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("Internal compiler error", TextOf(result));
    }

    [Fact]
    public async Task BuildFreshDiagnostics_MSBuildModeError_IsReportedAsADiagnostic() {
        var marker = DateTimeOffset.UtcNow;
        var connection = new ScriptedUnityConnection((command, _) =>
            command == "unity.bridge.getLogs"
                ? ScriptedUnityConnection.LogsResponse(
                    ("error", "Error CS0029(4,35): D:\\dev\\project\\Assets\\Scripts\\Probe.cs\nCannot implicitly convert type 'string' to 'int'", marker.AddSeconds(1)))
                : new UnityResponse { Success = true });

        var result = await UnityTools.BuildFreshDiagnosticsResultAsync(connection, marker, settled: true, CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("Assets/Scripts/Probe.cs(4,35): error CS0029: Cannot implicitly convert type 'string' to 'int'", TextOf(result));
    }

    [Fact]
    public async Task BuildFreshDiagnostics_ManyErrors_ListsTheFirstAndCountsTheRestByCode() {
        var marker = DateTimeOffset.UtcNow;
        var logs = Enumerable.Range(1, 120)
            .Select(i => (Level: "error", Message: $"Assets/Scripts/Foo.cs({i},1): error {(i <= 100 ? "CS0518" : "CS0122")}: message {i}", Timestamp: (DateTimeOffset?)marker.AddSeconds(1)))
            .ToArray();
        var connection = new ScriptedUnityConnection((command, _) =>
            command == "unity.bridge.getLogs" ? ScriptedUnityConnection.LogsResponse(logs) : new UnityResponse { Success = true });

        var result = await UnityTools.BuildFreshDiagnosticsResultAsync(connection, marker, settled: true, CancellationToken.None);

        var text = TextOf(result);
        Assert.Contains("Compilation FAILED with 120 new error(s)", text);
        Assert.Contains("Foo.cs(30,1)", text);
        Assert.DoesNotContain("Foo.cs(31,1)", text);
        Assert.Contains("and 90 more compiler error(s), not listed. All 120 by code: CS0518 x100, CS0122 x20.", text);
    }
}
