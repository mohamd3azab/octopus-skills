using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
namespace RevitProjectBrain;

/// <summary>The kind of one field of a tool's form (docs/SKILLS_AND_TOOLS.md). Saved in skill.json as "text", "yesNo"…</summary>
[JsonConverter(typeof(ToolWordConverter<ToolFieldKind>))]
public enum ToolFieldKind { Text, Number, YesNo, Choice, Selection, Category, FromProject }

/// <summary>The unit a Number field is typed in. Only what the schema states; never guessed from a name.</summary>
[JsonConverter(typeof(ToolWordConverter<ToolUnit>))]
public enum ToolUnit { None, Mm, M, M2, Degrees }

/// <summary>Enum values as camelCase words in a manifest; numbers are refused, so a package cannot name a kind that does not exist.</summary>
public sealed class ToolWordConverter<T>() : JsonStringEnumConverter<T>(JsonNamingPolicy.CamelCase, allowIntegerValues: false) where T : struct, Enum;

/// <summary>
/// One field of a tool's form: the input <paramref name="Name"/> the script reads from ctx.Input, a plain-words
/// <paramref name="Label"/>, its kind, the unit of a number, the choices of a Choice, whether it must be filled, the value
/// the form starts with (as the person would type it) and a short help line. <paramref name="WholeNumber"/> is true for a
/// Number the schema declares as an integer. <paramref name="From"/> is what a FromProject field lists from the open
/// project (<see cref="ProjectListKinds"/>); it is left out of skill.json when empty, so older tools keep their bytes.
/// </summary>
public sealed record ToolField(string Name, string Label, ToolFieldKind Kind, ToolUnit Unit, IReadOnlyList<string> Choices,
    bool Required, string? Default, string Help, bool WholeNumber = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? From = null);

/// <summary>The names a form lists from the open project, read when the form opens, and the one to start with (null: none).</summary>
public sealed record ProjectList(IReadOnlyList<string> Names, string? Default);

/// <summary>
/// What a field can list from the open project (docs/SKILLS_AND_TOOLS.md): a FromProject field names one of these in
/// From, and a Category field lists the project's categories. A fixed list, so a tool cannot ask the form to read
/// anything else. The script gets the chosen name as text and finds the element by that name.
/// </summary>
public static class ProjectListKinds
{
    public const string Category = "category";

    /// <summary>The words of each list, as the form says them ("This project has no Filled Region types.").</summary>
    public static readonly IReadOnlyDictionary<string, string> Words = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["filledRegionType"] = "Filled Region types", ["dimensionType"] = "linear dimension types", ["textType"] = "text types",
        ["lineStyle"] = "line styles", ["wallType"] = "wall types", ["floorType"] = "floor types", ["ceilingType"] = "ceiling types",
        ["level"] = "levels", ["view"] = "views", ["material"] = "materials", [Category] = "categories",
    };

    /// <summary>The words a FromProject field may name in From (every list but category, which has its own kind).</summary>
    public static IEnumerable<string> FromWords => Words.Keys.Where(k => k != Category);

    /// <summary>The list a field shows from the open project, or null for a field that lists nothing.</summary>
    public static string? Of(ToolField field) => field.Kind switch
    {
        ToolFieldKind.Category => Category,
        ToolFieldKind.FromProject when field.From is { } from && Words.ContainsKey(from) && from != Category => from,
        _ => null,
    };
}

/// <summary>What the form gives the script: the ctx.Input object, and problems in plain words (empty when it can run).</summary>
public sealed record ToolFormInput(JsonElement Input, IReadOnlyList<string> Problems)
{
    public bool Ready => Problems.Count == 0;
}

/// <summary>
/// The plain logic of a tool's form, tested without Revit (tests/ToolFormChecks.cs): fields from a saved skill's input
/// schema ("Make it a tool"), the typed values turned into ctx.Input, and the last values of a tool as JSON.
/// </summary>
public static class ToolForm
{
    public const string Selected = "selected";

    /// <summary>
    /// The fields of a skill's input schema, in the schema's order: string → Text (Selection when its description says it
    /// takes the selection, the rule of SkillInputForm), integer/number → Number, boolean → YesNo, an enum
    /// of strings → Choice, anything else → Text. Required and default are kept, the description becomes the help line,
    /// "title" the label. A unit is set only from the schema's own "unit" keyword (mm, m, m2, degrees).
    /// </summary>
    public static IReadOnlyList<ToolField> FromSkillSchema(JsonElement inputSchema)
    {
        if (inputSchema.ValueKind != JsonValueKind.Object) return [];
        var required = inputSchema.TryGetProperty("required", out var r) && r.ValueKind == JsonValueKind.Array
            ? r.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToHashSet(StringComparer.Ordinal) : [];
        var fields = new List<ToolField>();
        if (inputSchema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object)
            foreach (var property in properties.EnumerateObject())
                fields.Add(Field(property.Name, property.Value, required.Contains(property.Name)));
        foreach (var name in required.Where(n => fields.All(f => f.Name != n)).Order(StringComparer.Ordinal))
            fields.Add(new(name, LabelOf(name), ToolFieldKind.Text, ToolUnit.None, [], true, null, ""));
        return fields;
    }

    private static ToolField Field(string name, JsonElement p, bool required)
    {
        var o = p.ValueKind == JsonValueKind.Object;
        string Text(string key) => o && p.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
        var type = TypeOf(p);
        var description = Text("description");
        var label = Text("title") is { Length: > 0 } title ? title : LabelOf(name);
        var help = description.Split('\n', 2)[0].Trim();
        var fallback = o && p.TryGetProperty("default", out var d) ? d : default;
        var choices = o && p.TryGetProperty("enum", out var e) && e.ValueKind == JsonValueKind.Array && e.GetArrayLength() > 0
            && e.EnumerateArray().All(v => v.ValueKind == JsonValueKind.String) ? e.EnumerateArray().Select(v => v.GetString()!).ToArray() : null;
        if (choices is not null)
            return new(name, label, ToolFieldKind.Choice, ToolUnit.None, choices, required, fallback.ValueKind == JsonValueKind.String ? fallback.GetString() : null, help);
        // "fromProject": "wallType" → a list of the open project's wall types; an unknown word stays a text field.
        if ((type is "" or "string") && Text("fromProject") is { Length: > 0 } list && ProjectListKinds.FromWords.Contains(list))
            return new(name, label, ToolFieldKind.FromProject, ToolUnit.None, [], required, fallback.ValueKind == JsonValueKind.String ? fallback.GetString() : null, help, From: list);
        return type switch
        {
            "integer" or "number" => new(name, label, ToolFieldKind.Number, UnitOf(Text("unit")), [], required,
                fallback.ValueKind == JsonValueKind.Number ? fallback.GetRawText() : null, help, type == "integer"),
            "boolean" => new(name, label, ToolFieldKind.YesNo, ToolUnit.None, [], required,
                fallback.ValueKind switch { JsonValueKind.True => "yes", JsonValueKind.False => "no", _ => null }, help),
            _ when (type is "" or "string") && description.Contains(Selected, StringComparison.OrdinalIgnoreCase) =>
                new(name, label, ToolFieldKind.Selection, ToolUnit.None, [], required, Selected, help),
            _ => new(name, label, ToolFieldKind.Text, ToolUnit.None, [], required,
                fallback.ValueKind == JsonValueKind.String ? fallback.GetString() : null, help),
        };
    }

    /// <summary>The schema's type; for a list such as ["number","null"] the first one that is not null.</summary>
    private static string TypeOf(JsonElement p)
    {
        if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty("type", out var t)) return "";
        if (t.ValueKind == JsonValueKind.String) return t.GetString()!;
        return t.ValueKind == JsonValueKind.Array
            ? t.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).FirstOrDefault(v => v != "null") ?? "" : "";
    }

    private static ToolUnit UnitOf(string unit) => unit.ToLowerInvariant() switch
    {
        "mm" => ToolUnit.Mm, "m" => ToolUnit.M, "m2" or "m²" => ToolUnit.M2, "degrees" or "deg" or "°" => ToolUnit.Degrees, _ => ToolUnit.None,
    };

    /// <summary>"gapMm" or "gap_mm" → "Gap mm".</summary>
    public static string LabelOf(string name)
    {
        var words = new List<string>(); var word = new System.Text.StringBuilder();
        void Flush() { if (word.Length > 0) words.Add(word.ToString().ToLowerInvariant()); word.Clear(); }
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (c is '_' or '-' or ' ' or '.') { Flush(); continue; }
            if (char.IsUpper(c) && word.Length > 0 && (char.IsLower(name[i - 1]) || i + 1 < name.Length && char.IsLower(name[i + 1]))) Flush();
            word.Append(c);
        }
        Flush();
        if (words.Count == 0) return name;
        var text = string.Join(" ", words);
        return char.ToUpperInvariant(text[0]) + text[1..];
    }

    /// <summary>
    /// The values the person typed (by field name) → the ctx.Input object. Numbers are read with the invariant culture
    /// (a point for decimals), yes/no become booleans, a Selection field is always "selected". An empty optional field is
    /// left out, so the script's own default applies. Problems are listed in plain words; nothing throws.
    /// </summary>
    public static ToolFormInput ToInput(IReadOnlyList<ToolField> fields, IReadOnlyDictionary<string, string?> values)
    {
        var input = new JsonObject(); var problems = new List<string>();
        foreach (var field in fields)
        {
            if (field.Kind == ToolFieldKind.Selection) { input[field.Name] = Selected; continue; }
            var text = values.TryGetValue(field.Name, out var v) ? v?.Trim() ?? "" : "";
            if (text.Length == 0)
            {
                if (field.Required) problems.Add($"{field.Label} is required.");
                continue;
            }
            switch (field.Kind)
            {
                case ToolFieldKind.Number:
                    if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number))
                        problems.Add($"{field.Label}: \"{text}\" is not a number. Use digits and a point for decimals, for example 12.5.");
                    else if (field.WholeNumber && (number != Math.Floor(number) || Math.Abs(number) > 9_007_199_254_740_992))
                        problems.Add($"{field.Label}: \"{text}\" is not a whole number.");
                    else input[field.Name] = field.WholeNumber ? JsonValue.Create((long)number) : JsonValue.Create(number);
                    break;
                case ToolFieldKind.YesNo:
                    if (text.ToLowerInvariant() is "yes" or "true" or "1") input[field.Name] = true;
                    else if (text.ToLowerInvariant() is "no" or "false" or "0") input[field.Name] = false;
                    else problems.Add($"{field.Label}: answer yes or no, not \"{text}\".");
                    break;
                case ToolFieldKind.Choice:
                    var choice = field.Choices.FirstOrDefault(c => string.Equals(c, text, StringComparison.OrdinalIgnoreCase));
                    if (choice is null) problems.Add($"{field.Label}: \"{text}\" is not one of {string.Join(", ", field.Choices)}.");
                    else input[field.Name] = choice;
                    break;
                default:
                    input[field.Name] = text;
                    break;
            }
        }
        using var document = JsonDocument.Parse(input.ToJsonString());
        return new(document.RootElement.Clone(), problems);
    }

    /// <summary>The last values a person typed into one tool's form, as JSON (the store that keeps it per tool comes later).</summary>
    public static class Remembered
    {
        public static string Write(IReadOnlyDictionary<string, string?> values)
        {
            var o = new JsonObject();
            foreach (var (name, value) in values.OrderBy(p => p.Key, StringComparer.Ordinal))
                if (value is not null) o[name] = value;
            return o.ToJsonString();
        }

        /// <summary>The remembered values; damaged or empty text reads as no values, and entries that are not text are skipped.</summary>
        public static IReadOnlyDictionary<string, string?> Read(string? json)
        {
            var values = new Dictionary<string, string?>(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(json)) return values;
            try
            {
                using var document = JsonDocument.Parse(json);
                if (document.RootElement.ValueKind != JsonValueKind.Object) return values;
                foreach (var property in document.RootElement.EnumerateObject())
                    if (property.Value.ValueKind == JsonValueKind.String) values[property.Name] = property.Value.GetString();
            }
            catch (JsonException) { values.Clear(); }
            return values;
        }
    }
}
