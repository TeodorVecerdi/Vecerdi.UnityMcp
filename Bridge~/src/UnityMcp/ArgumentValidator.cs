using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace UnityMcp;

/// <summary>
/// Rejects a tool call that passes an argument the tool's input schema does not declare (#675). Without it the SDK
/// drops the argument (native tools) or forwards it to an editor that ignores it (proxy tools), and a call such as
/// <c>run_tests(testFilter: ...)</c> runs the whole suite and reports success. The error names each unknown
/// argument, suggests the parameter it most likely meant, and lists the tool's parameters with their types.
/// </summary>
public static class ArgumentValidator {
    /// <summary>The error text for a call with unknown arguments, or null when every argument is declared.</summary>
    public static string? Validate(Tool tool, IDictionary<string, JsonElement>? arguments) {
        if (arguments is not { Count: > 0 }) return null;

        var schema = tool.InputSchema;
        if (schema.ValueKind != JsonValueKind.Object) return null;

        // A schema that explicitly accepts extra properties has opted out of the check.
        if (schema.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind != JsonValueKind.False) {
            return null;
        }

        var parameters = ReadParameters(schema);
        var unknown = arguments.Keys.Where(key => !parameters.Any(p => p.Name == key)).ToList();
        if (unknown.Count == 0) return null;

        var sb = new StringBuilder();
        foreach (var name in unknown) {
            sb.Append($"unknown argument '{name}'");
            if (Suggest(name, parameters) is { } suggestion) sb.Append($"; did you mean '{suggestion}'?");
            sb.AppendLine();
        }

        sb.Append(parameters.Count == 0
            ? $"{tool.Name} takes no arguments."
            : $"{tool.Name} takes: {string.Join(", ", parameters.Select(p => $"{p.Name} ({p.Type}{(p.Required ? ", required" : "")})"))}");
        return sb.ToString();
    }

    internal sealed record Parameter(string Name, string Type, bool Required, string Description);

    private static List<Parameter> ReadParameters(JsonElement schema) {
        var required = new HashSet<string>(StringComparer.Ordinal);
        if (schema.TryGetProperty("required", out var requiredElement) && requiredElement.ValueKind == JsonValueKind.Array) {
            foreach (var item in requiredElement.EnumerateArray()) {
                if (item.GetString() is { } name) required.Add(name);
            }
        }

        var parameters = new List<Parameter>();
        if (schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object) {
            foreach (var property in properties.EnumerateObject()) {
                var description = property.Value.ValueKind == JsonValueKind.Object && property.Value.TryGetProperty("description", out var d)
                    ? d.GetString() ?? ""
                    : "";
                parameters.Add(new Parameter(property.Name, TypeName(property.Value), required.Contains(property.Name), description));
            }
        }

        return parameters;
    }

    /// <summary>A short type for the parameter list: <c>string</c>, <c>int</c>, <c>string[]</c>; nullability dropped.</summary>
    private static string TypeName(JsonElement propertySchema) {
        if (propertySchema.ValueKind != JsonValueKind.Object || !propertySchema.TryGetProperty("type", out var type)) return "any";

        var name = type.ValueKind switch {
            JsonValueKind.String => type.GetString(),
            JsonValueKind.Array => type.EnumerateArray().Select(t => t.GetString()).FirstOrDefault(t => t is not null and not "null"),
            _ => null,
        } ?? "any";

        return name switch {
            "integer" => "int",
            "boolean" => "bool",
            "array" => (propertySchema.TryGetProperty("items", out var items) ? TypeName(items) : "any") + "[]",
            _ => name,
        };
    }

    /// <summary>
    /// The parameter an unknown argument most likely meant. A near-spelling wins (a case slip or a typo); otherwise
    /// the parameter whose name and description share the most words with the argument, a word in the name counting
    /// double, so <c>testFilter</c> finds <c>testNames</c> ("Filter by test names"). No suggestion when the best
    /// match is weak or tied: the parameter list follows anyway.
    /// </summary>
    internal static string? Suggest(string argument, IReadOnlyList<Parameter> parameters) {
        if (parameters.Count == 0) return null;

        var lowered = argument.ToLowerInvariant();
        var bySpelling = parameters
            .Select(p => (p.Name, Distance: EditDistance(lowered, p.Name.ToLowerInvariant())))
            .OrderBy(x => x.Distance)
            .First();
        if (bySpelling.Distance <= Math.Max(1, Math.Min(argument.Length, bySpelling.Name.Length) / 4)) {
            return bySpelling.Name;
        }

        var words = SplitWords(argument);
        var scored = parameters
            .Select(p => {
                var nameWords = SplitWords(p.Name);
                var descriptionWords = SplitWords(p.Description);
                var score = words.Sum(w => nameWords.Any(n => SameWord(w, n)) ? 2 : descriptionWords.Any(n => SameWord(w, n)) ? 1 : 0);
                return (p.Name, Score: score);
            })
            .OrderByDescending(x => x.Score)
            .ToList();

        var best = scored[0];
        if (best.Score < 2) return null;
        if (scored.Count > 1 && scored[1].Score == best.Score) return null;
        return best.Name;
    }

    /// <summary>Lower-case words of an identifier or a sentence: <c>testFilter</c> and <c>test_filter</c> are both <c>test</c>, <c>filter</c>.</summary>
    internal static List<string> SplitWords(string text) {
        var words = new List<string>();
        var current = new StringBuilder();
        for (var i = 0; i < text.Length; i++) {
            var c = text[i];
            if (!char.IsLetterOrDigit(c)) {
                Flush();
                continue;
            }

            if (char.IsUpper(c) && current.Length > 0 && (char.IsLower(text[i - 1]) || i + 1 < text.Length && char.IsLower(text[i + 1]))) {
                Flush();
            }

            current.Append(char.ToLowerInvariant(c));
        }

        Flush();
        return words;

        void Flush() {
            if (current.Length > 0) words.Add(current.ToString());
            current.Clear();
        }
    }

    /// <summary>Equal but for a plural: <c>name</c> matches <c>names</c>, <c>category</c> matches <c>categories</c>.</summary>
    private static bool SameWord(string a, string b) => Singular(a) == Singular(b);

    private static string Singular(string word) => word switch {
        { Length: > 4 } when word.EndsWith("ies", StringComparison.Ordinal) => word[..^3] + "y",
        { Length: > 3 } when word.EndsWith('s') && !word.EndsWith("ss", StringComparison.Ordinal) => word[..^1],
        _ => word,
    };

    /// <summary>Optimal string alignment distance: insertions, deletions, substitutions and adjacent swaps.</summary>
    internal static int EditDistance(string a, string b) {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) d[0, j] = j;

        for (var i = 1; i <= a.Length; i++) {
            for (var j = 1; j <= b.Length; j++) {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1]) {
                    d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
                }
            }
        }

        return d[a.Length, b.Length];
    }
}
