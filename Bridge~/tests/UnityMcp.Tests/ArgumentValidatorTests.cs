using System.Text.Json;
using ModelContextProtocol.Protocol;
using Xunit;

namespace UnityMcp.Tests;

public sealed class ArgumentValidatorTests {
    // The shape the SDK generates for run_tests: nullable arrays, descriptions that start "Filter by ...".
    private static readonly Tool s_RunTests = new() {
        Name = "run_tests",
        InputSchema = Parse("""
            {
              "type": "object",
              "properties": {
                "testMode": { "type": "string", "description": "EditMode or PlayMode." },
                "assemblyNames": { "type": ["array", "null"], "items": { "type": "string" }, "description": "Filter by test assembly names." },
                "testNames": { "type": ["array", "null"], "items": { "type": "string" }, "description": "Filter by test names, matched as prefixes." },
                "categoryNames": { "type": ["array", "null"], "items": { "type": "string" }, "description": "Filter by NUnit category names." },
                "waitForCompletion": { "type": "boolean" },
                "port": { "type": ["integer", "null"] }
              }
            }
            """),
    };

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static Dictionary<string, JsonElement> Args(params string[] names) =>
        names.ToDictionary(name => name, _ => Parse("\"x\""));

    [Fact]
    public void Validate_DeclaredArguments_Passes() {
        Assert.Null(ArgumentValidator.Validate(s_RunTests, Args("testNames", "port")));
    }

    [Fact]
    public void Validate_NoArguments_Passes() {
        Assert.Null(ArgumentValidator.Validate(s_RunTests, null));
        Assert.Null(ArgumentValidator.Validate(s_RunTests, Args()));
    }

    [Fact]
    public void Validate_TestFilter_SuggestsTestNamesAndListsParameters() {
        var error = ArgumentValidator.Validate(s_RunTests, Args("testFilter"));

        Assert.NotNull(error);
        Assert.StartsWith("unknown argument 'testFilter'; did you mean 'testNames'?", error);
        Assert.Contains("run_tests takes: testMode (string), assemblyNames (string[]), testNames (string[]), categoryNames (string[]), waitForCompletion (bool), port (int)", error);
    }

    [Theory]
    [InlineData("TestNames", "testNames")] // case slip
    [InlineData("testNmaes", "testNames")] // swapped letters
    [InlineData("prot", "port")]
    [InlineData("categories", "categoryNames")] // plural of a name word
    [InlineData("assembly", "assemblyNames")]
    public void Suggest_FindsTheMeantParameter(string argument, string expected) {
        var error = ArgumentValidator.Validate(s_RunTests, Args(argument));

        Assert.Contains($"did you mean '{expected}'?", error);
    }

    [Theory]
    [InlineData("verbose")] // nothing like it
    [InlineData("filter")] // every filter parameter matches equally
    public void Suggest_WeakOrTiedMatch_SuggestsNothing(string argument) {
        var error = ArgumentValidator.Validate(s_RunTests, Args(argument));

        Assert.NotNull(error);
        Assert.DoesNotContain("did you mean", error);
        Assert.Contains("run_tests takes:", error);
    }

    [Fact]
    public void Validate_SeveralUnknown_NamesEach() {
        var error = ArgumentValidator.Validate(s_RunTests, Args("testNames", "testFilter", "verbose"));

        Assert.Contains("unknown argument 'testFilter'", error);
        Assert.Contains("unknown argument 'verbose'", error);
        Assert.DoesNotContain("unknown argument 'testNames'", error);
    }

    [Fact]
    public void Validate_RequiredParameter_IsMarked() {
        var tool = new Tool {
            Name = "get_invocation_result",
            InputSchema = Parse("""{ "type": "object", "properties": { "invocationId": { "type": "string" } }, "required": ["invocationId"] }"""),
        };

        Assert.Contains("get_invocation_result takes: invocationId (string, required)", ArgumentValidator.Validate(tool, Args("runId")));
    }

    [Fact]
    public void Validate_ToolWithoutParameters_SaysSo() {
        var tool = new Tool { Name = "list_editors", InputSchema = Parse("""{ "type": "object", "properties": {} }""") };

        Assert.Contains("list_editors takes no arguments.", ArgumentValidator.Validate(tool, Args("port")));
    }

    [Fact]
    public void Validate_SchemaAllowingAdditionalProperties_Passes() {
        var tool = new Tool {
            Name = "open",
            InputSchema = Parse("""{ "type": "object", "properties": {}, "additionalProperties": true }"""),
        };

        Assert.Null(ArgumentValidator.Validate(tool, Args("anything")));
    }

    [Theory]
    [InlineData("testFilter", new[] { "test", "filter" })]
    [InlineData("test_filter", new[] { "test", "filter" })]
    [InlineData("parseURLValue", new[] { "parse", "url", "value" })]
    [InlineData("Filter by test names.", new[] { "filter", "by", "test", "names" })]
    public void SplitWords_SplitsIdentifiersAndSentences(string text, string[] expected) {
        Assert.Equal(expected, ArgumentValidator.SplitWords(text));
    }
}
