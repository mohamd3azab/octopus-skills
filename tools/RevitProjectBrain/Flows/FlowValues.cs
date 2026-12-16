using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RevitProjectBrain;

/// <summary>
/// Data between the steps of a flow (docs/OCTOPUS_FLOW.md): "{{n3.output.count}}" in a step's inputs reads what step
/// n3 returned, and the conditions of If and Filter steps ("{{n3.output.failed}} > 0", "item.zone == 'A'"). Plain
/// code, tested in tests/FlowChecks.
/// </summary>
public static class FlowValues
{
    private static readonly Regex Template = new(@"\{\{\s*([A-Za-z0-9_-]+)\.output((?:\.[A-Za-z0-9_ -]+)*)\s*\}\}", RegexOptions.Compiled);

    /// <summary>The steps a config reads through {{id.output…}}.</summary>
    public static IReadOnlyCollection<string> References(JsonNode? config)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        Walk(config);
        return found;

        void Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject obj:
                    foreach (var pair in obj)
                        Walk(pair.Value);
                    break;
                case JsonArray array:
                    foreach (var item in array)
                        Walk(item);
                    break;
                case JsonValue value when value.TryGetValue<string>(out var text):
                    foreach (Match match in Template.Matches(text))
                        found.Add(match.Groups[1].Value);
                    break;
            }
        }
    }

    /// <summary>
    /// A copy of <paramref name="template"/> with every {{id.output…}} read from <paramref name="output"/>: a text that is
    /// only one template becomes that value (a number, a list…); a template inside other text is written into it.
    /// </summary>
    public static JsonNode? Resolve(JsonNode? template, Func<string, JsonNode?> output)
    {
        switch (template)
        {
            case null:
                return null;
            case JsonObject obj:
            {
                var copy = new JsonObject();
                foreach (var pair in obj)
                    copy[pair.Key] = Resolve(pair.Value, output);
                return copy;
            }
            case JsonArray array:
                return new JsonArray(array.Select(item => Resolve(item, output)).ToArray());
            case JsonValue value when value.TryGetValue<string>(out var text):
            {
                var whole = Template.Match(text);
                if (whole.Success && whole.Index == 0 && whole.Length == text.Length)
                    return Clone(Read(whole, output));
                if (!whole.Success)
                    return JsonValue.Create(text);
                return JsonValue.Create(Template.Replace(text, match => Plain(Read(match, output))));
            }
            default:
                return Clone(template);
        }
    }

    /// <summary>A copy of a value. Rhino 8's .NET 7 has no JsonNode.DeepClone, so there it is written and read again.</summary>
    private static JsonNode? Clone(JsonNode? node) =>
#if NET7_0
        node is null ? null : JsonNode.Parse(node.ToJsonString());
#else
        node?.DeepClone();
#endif

    /// <summary>The value a path names: "n3.output.failed.0.name" (the output itself when nothing follows "output").</summary>
    public static JsonNode? Path(JsonNode? root, IEnumerable<string> keys)
    {
        var node = root;
        foreach (var key in keys)
        {
            node = node switch
            {
                JsonObject obj => obj.TryGetPropertyValue(key, out var child) ? child : null,
                JsonArray array when int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < array.Count => array[index],
                _ => null,
            };
            if (node is null)
                return null;
        }
        return node;
    }

    private static JsonNode? Read(Match match, Func<string, JsonNode?> output)
    {
        var keys = match.Groups[2].Value.Split(['.'], StringSplitOptions.RemoveEmptyEntries).Select(k => k.Trim());
        return Path(output(match.Groups[1].Value), keys);
    }

    /// <summary>A value as plain text inside other text: a string without its quotes, anything else as JSON.</summary>
    public static string Plain(JsonNode? value) =>
        value is null ? "" : value is JsonValue v && v.TryGetValue<string>(out var text) ? text : value.ToJsonString();

    /// <summary>
    /// Whether a condition holds. A condition is comparisons joined by "and" / "or" ("and" first), each "a op b" or one
    /// value alone (true when it is not empty, zero, false or null). Values are paths ({{n3.output.x}}, n3.output.x,
    /// item.zone), numbers, 'text' or "text", true, false and null; op is ==, !=, &gt;, &gt;=, &lt;, &lt;= or contains.
    /// </summary>
    public static bool Test(string condition, Func<string, JsonNode?> output, JsonNode? item = null)
    {
        var tokens = Tokens(condition ?? "");
        if (tokens.Count == 0)
            throw new InvalidOperationException("The condition is empty. Write it like {{n3.output.failed}} > 0.");
        var position = 0;
        var result = Or();
        if (position < tokens.Count)
            throw new InvalidOperationException($"The condition \"{condition}\" has \"{tokens[position]}\" where it should end.");
        return result;

        bool Or()
        {
            var value = And();
            while (position < tokens.Count && tokens[position].Equals("or", StringComparison.OrdinalIgnoreCase))
            {
                position++;
                var right = And();
                value = value || right;
            }
            return value;
        }

        bool And()
        {
            var value = Compare();
            while (position < tokens.Count && tokens[position].Equals("and", StringComparison.OrdinalIgnoreCase))
            {
                position++;
                var right = Compare();
                value = value && right;
            }
            return value;
        }

        bool Compare()
        {
            var left = Term();
            if (position >= tokens.Count || !IsOperator(tokens[position]))
                return Truthy(left);
            var op = tokens[position++].ToLowerInvariant();
            var right = Term();
            return op switch
            {
                "==" => Same(left, right),
                "!=" => !Same(left, right),
                "contains" => Contains(left, right),
                _ => Number(left) is { } a && Number(right) is { } b && op switch
                {
                    ">" => a > b,
                    ">=" => a >= b,
                    "<" => a < b,
                    _ => a <= b,
                },
            };
        }

        JsonNode? Term()
        {
            if (position >= tokens.Count)
                throw new InvalidOperationException($"The condition \"{condition}\" ends too soon.");
            var token = tokens[position++];
            if (token.Length >= 2 && (token[0] == '\'' || token[0] == '"'))
                return JsonValue.Create(token.Substring(1, token.Length - 2));
            if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                return JsonValue.Create(number);
            switch (token.ToLowerInvariant())
            {
                case "true":
                    return JsonValue.Create(true);
                case "false":
                    return JsonValue.Create(false);
                case "null":
                    return null;
            }
            var path = token.StartsWith("{{", StringComparison.Ordinal) && token.EndsWith("}}", StringComparison.Ordinal)
                ? token.Substring(2, token.Length - 4).Trim()
                : token;
            var keys = path.Split('.');
            if (keys[0] == "item")
                return Path(item, keys.Skip(1));
            if (keys.Length >= 2 && keys[1] == "output")
                return Path(output(keys[0]), keys.Skip(2));
            throw new InvalidOperationException($"\"{token}\" in the condition is not a value: write {{{{step.output.key}}}}, item.key, a number or 'text'.");
        }
    }

    private static bool IsOperator(string token) =>
        token is "==" or "!=" or ">" or ">=" or "<" or "<=" || token.Equals("contains", StringComparison.OrdinalIgnoreCase);

    private static List<string> Tokens(string text)
    {
        var tokens = new List<string>();
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }
            if (c == '\'' || c == '"')
            {
                var end = text.IndexOf(c, i + 1);
                if (end < 0)
                    throw new InvalidOperationException($"The condition \"{text}\" opens a quote it does not close.");
                tokens.Add(text.Substring(i, end - i + 1));
                i = end + 1;
                continue;
            }
            if (c == '{' && i + 1 < text.Length && text[i + 1] == '{')
            {
                var end = text.IndexOf("}}", i, StringComparison.Ordinal);
                if (end < 0)
                    throw new InvalidOperationException($"The condition \"{text}\" opens {{{{ without closing it.");
                tokens.Add(text.Substring(i, end - i + 2));
                i = end + 2;
                continue;
            }
            if ("=!<>".IndexOf(c) >= 0)
            {
                var two = i + 1 < text.Length && text[i + 1] == '=';
                tokens.Add(text.Substring(i, two ? 2 : 1));
                i += two ? 2 : 1;
                continue;
            }
            var word = new StringBuilder();
            while (i < text.Length && !char.IsWhiteSpace(text[i]) && "=!<>'\"".IndexOf(text[i]) < 0)
            {
                word.Append(text[i]);
                i++;
            }
            tokens.Add(word.ToString());
        }
        return tokens;
    }

    public static bool Truthy(JsonNode? value) => value switch
    {
        null => false,
        JsonArray array => array.Count > 0,
        JsonObject obj => obj.Count > 0,
        JsonValue v when v.TryGetValue<bool>(out var flag) => flag,
        JsonValue v when v.TryGetValue<string>(out var text) => text.Length > 0,
        _ => Number(value) is not { } number || number != 0,
    };

    private static double? Number(JsonNode? value)
    {
        if (value is not JsonValue v)
            return null;
        if (v.TryGetValue<double>(out var d))
            return d;
        if (v.TryGetValue<long>(out var l))
            return l;
        if (v.TryGetValue<int>(out var n))
            return n;
        if (v.TryGetValue<string>(out var text) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        if (v.TryGetValue<JsonElement>(out var element) && element.ValueKind == JsonValueKind.Number)
            return element.GetDouble();
        return null;
    }

    private static bool Same(JsonNode? a, JsonNode? b)
    {
        if (a is null || b is null)
            return a is null && b is null;
        if (Number(a) is { } x && Number(b) is { } y && !(IsText(a) && IsText(b)))
            return Math.Abs(x - y) < 1e-9;
        return Plain(a) == Plain(b);
    }

    private static bool IsText(JsonNode value) => value is JsonValue v && v.TryGetValue<string>(out _);

    private static bool Contains(JsonNode? whole, JsonNode? part) => whole switch
    {
        JsonArray array => array.Any(item => Same(item, part)),
        null => false,
        _ => Plain(whole).IndexOf(Plain(part), StringComparison.OrdinalIgnoreCase) >= 0,
    };
}
