using UnityMcp;
using Xunit;

namespace UnityMcp.Tests;

public sealed class PortResolverTests {
    private static EditorInstance Editor(int port) => new() { Port = port, ProjectName = $"Project{port}" };

    [Fact]
    public void Resolve_ExplicitPort_UsesItRegardlessOfDiscovery() {
        var result = PortResolver.Resolve(explicitPort: 9101, [Editor(9300), Editor(9400)]);

        Assert.True(result.IsResolved);
        Assert.Equal(9101, result.Port);
    }

    [Fact]
    public void Resolve_NoExplicit_SingleEditor_AutoResolves() {
        var result = PortResolver.Resolve(explicitPort: null, [Editor(9100)]);

        Assert.True(result.IsResolved);
        Assert.Equal(9100, result.Port);
    }

    [Fact]
    public void Resolve_NoExplicit_NoEditors_Fails() {
        var result = PortResolver.Resolve(explicitPort: null, []);

        Assert.False(result.IsResolved);
        Assert.Null(result.Port);
        Assert.Contains("No Unity Editor", result.Error);
    }

    [Fact]
    public void Resolve_NoExplicit_MultipleEditors_FailsWithGuidance() {
        var result = PortResolver.Resolve(explicitPort: null, [Editor(9100), Editor(9200)]);

        Assert.False(result.IsResolved);
        Assert.Equal("2 Unity Editors are running; pass 'port' to pick one: 9100 (Project9100), 9200 (Project9200).", result.Error);
    }

}
