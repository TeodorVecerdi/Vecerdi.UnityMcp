using UnityMcp;
using Xunit;

namespace UnityMcp.Tests;

public sealed class CompilerDiagnosticTests {
    [Fact]
    public void TryParse_LocatedError_ExtractsAllFields() {
        var ok = CompilerDiagnostic.TryParse(
            "Assets/Scripts/Foo.cs(12,20): error CS0103: The name 'x' does not exist in the current context",
            out var diagnostic);

        Assert.True(ok);
        Assert.Equal("Assets/Scripts/Foo.cs", diagnostic.File);
        Assert.Equal(12, diagnostic.Line);
        Assert.Equal(20, diagnostic.Column);
        Assert.Equal("error", diagnostic.Severity);
        Assert.Equal("CS0103", diagnostic.Code);
        Assert.Equal("The name 'x' does not exist in the current context", diagnostic.Message);
        Assert.True(diagnostic.HasLocation);
    }

    [Fact]
    public void TryParse_WindowsBackslashPath_ParsesFile() {
        var ok = CompilerDiagnostic.TryParse(
            @"Assets\Scripts\Bar.cs(3,5): warning CS0168: variable declared but never used",
            out var diagnostic);

        Assert.True(ok);
        Assert.Equal(@"Assets\Scripts\Bar.cs", diagnostic.File);
        Assert.Equal("warning", diagnostic.Severity);
        Assert.Equal("CS0168", diagnostic.Code);
    }

    [Fact]
    public void TryParse_StripsTrailingAssemblyAnnotation() {
        var ok = CompilerDiagnostic.TryParse(
            @"Assets/Scripts/Foo.cs(1,1): error CS1002: ; expected [D:\proj\Assembly-CSharp.csproj]",
            out var diagnostic);

        Assert.True(ok);
        Assert.Equal("; expected", diagnostic.Message);
        Assert.Equal(@"D:\proj\Assembly-CSharp.csproj", diagnostic.Assembly);
    }

    [Fact]
    public void TryParse_BareError_WithoutLocation() {
        var ok = CompilerDiagnostic.TryParse(
            "error CS0006: Metadata file 'Foo.dll' could not be found",
            out var diagnostic);

        Assert.True(ok);
        Assert.False(diagnostic.HasLocation);
        Assert.Null(diagnostic.File);
        Assert.Equal("CS0006", diagnostic.Code);
        Assert.Equal("Metadata file 'Foo.dll' could not be found", diagnostic.Message);
    }

    [Fact]
    public void TryParse_MultilineMessage_UsesFirstLineButKeepsRaw() {
        var raw = "Assets/Scripts/Foo.cs(9,13): error CS1519: Invalid token\n  caret line\n  more context";
        var ok = CompilerDiagnostic.TryParse(raw, out var diagnostic);

        Assert.True(ok);
        Assert.Equal("Invalid token", diagnostic.Message);
        Assert.Equal(raw, diagnostic.Raw);
    }

    [Theory]
    [InlineData("Just a normal debug log line")]
    [InlineData("NullReferenceException: Object reference not set to an instance of an object")]
    [InlineData("")]
    [InlineData(null)]
    public void TryParse_NonDiagnostic_ReturnsFalse(string? message) {
        Assert.False(CompilerDiagnostic.TryParse(message, out _));
    }

    [Fact]
    public void ToDisplayLine_RendersLocationSeverityCodeMessage() {
        CompilerDiagnostic.TryParse(
            "Assets/Scripts/Foo.cs(12,20): error CS0103: The name 'x' does not exist",
            out var diagnostic);

        Assert.Equal(
            "Assets/Scripts/Foo.cs(12,20): error CS0103: The name 'x' does not exist",
            diagnostic.ToDisplayLine());
    }

    [Fact]
    public void ToDisplayLine_BareDiagnostic_OmitsLocation() {
        CompilerDiagnostic.TryParse("error CS0006: missing metadata", out var diagnostic);
        Assert.Equal("error CS0006: missing metadata", diagnostic.ToDisplayLine());
    }

    [Fact]
    public void TryParse_MSBuildModeError_ReadsTheMessageFromTheSecondLine() {
        var ok = CompilerDiagnostic.TryParse(
            "Error CS0029(4,35): D:\\dev\\project\\Assets\\Scripts\\App.Editor\\Probe.cs\nCannot implicitly convert type 'string' to 'int'",
            out var diagnostic);

        Assert.True(ok);
        Assert.Equal("Assets/Scripts/App.Editor/Probe.cs", diagnostic.File);
        Assert.Equal(4, diagnostic.Line);
        Assert.Equal(35, diagnostic.Column);
        Assert.Equal("error", diagnostic.Severity);
        Assert.Equal("CS0029", diagnostic.Code);
        Assert.Equal("Cannot implicitly convert type 'string' to 'int'", diagnostic.Message);
        Assert.Equal(
            "Assets/Scripts/App.Editor/Probe.cs(4,35): error CS0029: Cannot implicitly convert type 'string' to 'int'",
            diagnostic.ToDisplayLine());
    }

    [Theory]
    [InlineData(@"D:\dev\project\Library\PackageCache\com.unity.ugui@a8ea7ff18d12\Runtime\Foo.cs", "Library/PackageCache/com.unity.ugui@a8ea7ff18d12/Runtime/Foo.cs")]
    [InlineData(@"D:\dev\project\Packages\com.example\Runtime\Foo.cs", "Packages/com.example/Runtime/Foo.cs")]
    [InlineData(@"D:\somewhere\else\Foo.cs", @"D:\somewhere\else\Foo.cs")]
    public void TryParse_MSBuildModePath_StartsAtTheProjectFolder(string reported, string expected) {
        Assert.True(CompilerDiagnostic.TryParse($"Error CS0103({1},{2}): {reported}\r\nThe name 'x' does not exist", out var diagnostic));
        Assert.Equal(expected, diagnostic.File);
        Assert.Equal("The name 'x' does not exist", diagnostic.Message);
    }

    [Fact]
    public void TryParse_MSBuildModeHostError_IsNotACompilerDiagnostic() {
        // The build host reports its own failures in the same two-line shape, without a diagnostic code.
        Assert.False(CompilerDiagnostic.TryParse("Error (0,0): System.Private.CoreLib\nA task was canceled.", out _));
    }
}
