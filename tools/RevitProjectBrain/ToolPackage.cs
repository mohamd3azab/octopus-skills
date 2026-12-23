using System.IO;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
namespace RevitProjectBrain;

/// <summary>
/// A tool is a skill package whose manifest says kind "tool" and carries an icon word and its form fields
/// (docs/SKILLS_AND_TOOLS.md, docs/SKILL_PACKAGES.md). Plain code, tested without Revit (tests/ToolFormChecks.cs).
/// A manifest without kind is a skill, so every package made before tools keeps its bytes, hash and signature.
/// </summary>
public static class ToolPackage
{
    public const string Skill = "skill", Tool = "tool";
    public const string SkillExtension = ".octoskill", ToolExtension = ".octotool";
    public const int MaxFields = 30, MaxChoices = 50, MaxCode = 20000;

    /// <summary>The form of a tool: its saved fields, else (a skill, or a tool without stored fields) the fields of its input schema.</summary>
    public static IReadOnlyList<ToolField> Fields(SkillManifest manifest) =>
        manifest.Fields is { Count: > 0 } saved
            ? saved.Where(f => f is not null).Select(f => f with { Label = string.IsNullOrWhiteSpace(f.Label) ? ToolForm.LabelOf(f.Name ?? "") : f.Label, Choices = f.Choices ?? [], Help = f.Help ?? "" }).ToArray()
            : ToolForm.FromSkillSchema(manifest.InputSchema);

    public static string KindOf(SkillManifest manifest) => manifest.IsTool ? Tool : Skill;
    public static string Extension(SkillManifest manifest) => manifest.IsTool ? ToolExtension : SkillExtension;
    public static string FileName(SkillManifest manifest) => $"{manifest.Id}-{manifest.Version}{Extension(manifest)}";

    /// <summary>The problems of the tool part of a manifest (called by SkillManifest.Validate).</summary>
    public static IReadOnlyList<string> Problems(SkillManifest manifest)
    {
        var problems = new List<string>();
        if (manifest.Kind is not (null or Skill or Tool)) problems.Add("kind must be skill or tool.");
        if (!manifest.IsTool)
        {
            // A skill may carry its own drawn icon too (owner, 2026-11-25), with the same rules as a tool's.
            if (manifest.Icon is not null || manifest.Fields is not null) problems.Add("icon and fields are only for kind tool.");
            if (manifest.IconPath is not null && IconPathProblem(manifest.IconPath) is { } skillIcon) problems.Add(skillIcon);
            return problems;
        }
        if (manifest.Icon is null || !Regex.IsMatch(manifest.Icon, @"\A[a-z][a-z0-9-]{0,23}\z"))
            problems.Add("icon must be one short word: 1–24 lowercase letters, digits or hyphens, starting with a letter.");
        if (manifest.Fields is not null) problems.AddRange(FieldProblems(manifest.Fields, manifest.InputSchema));
        if (manifest.IconPath is not null && IconPathProblem(manifest.IconPath) is { } iconProblem) problems.Add(iconProblem);
        return problems;
    }

    /// <summary>The problems of a tool's form, in plain words. Every input the schema requires must have a field.</summary>
    public static IReadOnlyList<string> FieldProblems(IReadOnlyList<ToolField?> fields, JsonElement inputSchema)
    {
        var problems = new List<string>();
        if (fields.Count > MaxFields) problems.Add($"fields: at most {MaxFields}.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            if (field is null) { problems.Add("fields: each field must be an object."); continue; }
            var name = field.Name ?? "";
            var where = $"field {(name.Length > 0 ? name : "(no name)")}";
            if (!Regex.IsMatch(name, @"\A[A-Za-z_][A-Za-z0-9_]{0,63}\z")) problems.Add($"{where}: name must be 1–64 letters, digits or _, starting with a letter or _.");
            else if (!names.Add(name)) problems.Add($"{where}: the name is used twice.");
            if (string.IsNullOrWhiteSpace(field.Label)) problems.Add($"{where}: label is required.");
            else if (field.Label.Length > 80) problems.Add($"{where}: label must be at most 80 characters.");
            if (field.Help is { Length: > 200 }) problems.Add($"{where}: help must be at most 200 characters.");
            if (!Enum.IsDefined(field.Kind)) problems.Add($"{where}: {KindWords}");
            if (field.Kind == ToolFieldKind.FromProject && ProjectListKinds.Of(field) is null)
                problems.Add($"{where}: from must be one of {string.Join(", ", ProjectListKinds.FromWords)}.");
            else if (field.Kind != ToolFieldKind.FromProject && field.From is not null) problems.Add($"{where}: only a fromProject field has from.");
            if (!Enum.IsDefined(field.Unit)) problems.Add($"{where}: unit must be none, mm, m, m2 or degrees.");
            if (field.Kind != ToolFieldKind.Number && field.Unit != ToolUnit.None) problems.Add($"{where}: only a number has a unit.");
            if (field.Kind != ToolFieldKind.Number && field.WholeNumber) problems.Add($"{where}: only a number can be a whole number.");
            var choices = field.Choices ?? [];
            if (field.Kind == ToolFieldKind.Choice)
            {
                if (choices.Count is 0 or > MaxChoices) problems.Add($"{where}: a choice needs 1–{MaxChoices} choices.");
                if (choices.Any(c => string.IsNullOrWhiteSpace(c) || c.Length > 80)) problems.Add($"{where}: each choice must be 1–80 characters.");
                else if (choices.Distinct(StringComparer.OrdinalIgnoreCase).Count() != choices.Count) problems.Add($"{where}: a choice is listed twice.");
            }
            else if (choices.Count > 0) problems.Add($"{where}: only a choice has choices.");
            if (field.Default is { } value)
            {
                if (value.Length > 200) problems.Add($"{where}: default must be at most 200 characters.");
                else if (DefaultProblem(field, choices, value) is { } problem) problems.Add($"{where}: {problem}");
            }
        }
        if (inputSchema.ValueKind == JsonValueKind.Object && inputSchema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
            foreach (var input in required.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!))
                if (!names.Contains(input)) problems.Add($"fields: inputSchema requires {input}, which has no field.");
        return problems;
    }

    private const string KindWords = "kind must be text, number, yesNo, choice, selection, category or fromProject.";

    private static string? DefaultProblem(ToolField field, IReadOnlyList<string> choices, string value) => field.Kind switch
    {
        ToolFieldKind.Number when !double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || !double.IsFinite(n) => "default must be a number such as 12.5.",
        ToolFieldKind.Number when field.WholeNumber && double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture) % 1 != 0 => "default must be a whole number.",
        ToolFieldKind.YesNo when value is not ("yes" or "no") => "default must be yes or no.",
        ToolFieldKind.Choice when !choices.Contains(value, StringComparer.Ordinal) => "default must be one of the choices.",
        ToolFieldKind.Selection when value != ToolForm.Selected => "default of a selection is selected.",
        _ => null,
    };

    /// <summary>The input schema the script of a tool built from fields reads: names, types, units, choices, defaults and required.</summary>
    public static JsonElement Schema(IReadOnlyList<ToolField> fields)
    {
        var properties = new JsonObject(); var required = new JsonArray();
        foreach (var field in fields.Where(f => f is not null && !string.IsNullOrEmpty(f.Name)))
        {
            var help = field.Help ?? "";
            var p = new JsonObject
            {
                ["type"] = field.Kind switch { ToolFieldKind.Number => field.WholeNumber ? "integer" : "number", ToolFieldKind.YesNo => "boolean", _ => "string" },
            };
            if (!string.IsNullOrWhiteSpace(field.Label)) p["title"] = field.Label;
            if (field.Kind == ToolFieldKind.Selection && !help.Contains(ToolForm.Selected, StringComparison.OrdinalIgnoreCase))
                help = (help + " selected for the Revit selection").Trim();
            if (help.Length > 0) p["description"] = help;
            if (field.Kind == ToolFieldKind.Number && field.Unit != ToolUnit.None) p["unit"] = UnitWord(field.Unit);
            if (field.Kind == ToolFieldKind.Choice) p["enum"] = new JsonArray((field.Choices ?? []).Select(c => (JsonNode?)JsonValue.Create(c)).ToArray());
            if (field.Kind == ToolFieldKind.FromProject && field.From is { Length: > 0 } from) p["fromProject"] = from;
            if (field.Default is { } value && DefaultProblem(field, field.Choices ?? [], value) is null)
                p["default"] = field.Kind switch
                {
                    ToolFieldKind.Number => field.WholeNumber ? JsonValue.Create((long)double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture))
                        : JsonValue.Create(double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture)),
                    ToolFieldKind.YesNo => JsonValue.Create(value == "yes"),
                    _ => JsonValue.Create(value),
                };
            properties[field.Name] = p;
            if (field.Required) required.Add(field.Name);
        }
        var schema = new JsonObject { ["type"] = "object", ["properties"] = properties };
        if (required.Count > 0) schema["required"] = required;
        using var document = JsonDocument.Parse(schema.ToJsonString());
        return document.RootElement.Clone();
    }

    public static string UnitWord(ToolUnit unit) => unit switch { ToolUnit.Mm => "mm", ToolUnit.M => "m", ToolUnit.M2 => "m2", ToolUnit.Degrees => "degrees", _ => "none" };

    /// <summary>
    /// The fields an agent sends to create_tool, read leniently: kind and unit as words in any case, a default given as
    /// text, a number or true/false. Problems are listed, not thrown.
    /// </summary>
    public static (IReadOnlyList<ToolField> Fields, IReadOnlyList<string> Problems) ParseFields(JsonElement value)
    {
        var fields = new List<ToolField>(); var problems = new List<string>();
        if (value.ValueKind != JsonValueKind.Array) return (fields, ["fields must be a list of fields."]);
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) { problems.Add("fields: each field must be an object."); continue; }
            string Text(string key) => item.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
            bool Flag(string key) => item.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;
            var name = Text("name");
            var kindWord = Text("kind").Replace("_", "").Replace("-", "").Replace(" ", "");
            if (!Enum.TryParse<ToolFieldKind>(kindWord, true, out var kind) || kindWord.Any(char.IsDigit))
            { problems.Add($"field {(name.Length > 0 ? name : "(no name)")}: {KindWords}"); continue; }
            var unitWord = Text("unit").ToLowerInvariant();
            ToolUnit unit = unitWord switch { "" or "none" => ToolUnit.None, "mm" => ToolUnit.Mm, "m" => ToolUnit.M, "m2" or "m²" => ToolUnit.M2, "degrees" or "deg" or "°" => ToolUnit.Degrees, _ => (ToolUnit)(-1) };
            var choices = item.TryGetProperty("choices", out var c) && c.ValueKind == JsonValueKind.Array
                ? c.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : v.GetRawText()).ToArray() : [];
            string? fallback = item.TryGetProperty("default", out var d) ? d.ValueKind switch
            {
                JsonValueKind.String => d.GetString()!.Trim(), JsonValueKind.Number => d.GetRawText(),
                JsonValueKind.True => "yes", JsonValueKind.False => "no", _ => null,
            } : null;
            var label = Text("label");
            var from = Text("from");
            fields.Add(new(name, label.Length > 0 ? label : ToolForm.LabelOf(name), kind, unit, choices, Flag("required"), fallback, Text("help"), Flag("wholeNumber"),
                from.Length > 0 ? from : null));
        }
        return (fields, problems);
    }

    /// <summary>
    /// What is wrong with a drawn icon, or null: SVG path data only (move, line, curve and arc commands and numbers),
    /// starting with M, at most 1,500 characters, every number inside the 32 by 32 box (a little margin allowed).
    /// </summary>
    public static string? IconPathProblem(string path)
    {
        var text = path.Trim();
        if (text.Length == 0 || text.Length > 1500) return "iconPath must be 1 to 1,500 characters of SVG path data.";
        if (!Regex.IsMatch(text, @"\A[Mm][MmLlHhVvCcSsQqTtAaZz0-9\s.,\-]*\z")) return "iconPath must be SVG path data starting with M: move, line, curve and arc commands with numbers only.";
        foreach (Match number in Regex.Matches(text, @"-?\d*\.?\d+"))
            if (!double.TryParse(number.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value) || value < -4 || value > 36)
                return "iconPath numbers must stay inside the 32 by 32 icon box.";
        return null;
    }

    /// <summary>The manifest of a tool an agent builds (create_tool). Throws with every problem in plain words.</summary>
    public static SkillManifest Create(string id, string name, string version, string author, string description, string family,
        bool changesModel, string icon, IReadOnlyList<ToolField> fields)
    {
        var manifest = new SkillManifest(1, id, name, version, author, description, family, changesModel, Schema(fields), "script.cs", [SkillManifest.CurrentRevit])
        { Kind = Tool, Icon = icon, Fields = fields };
        var problems = SkillManifest.Validate(manifest);
        return problems.Count == 0 ? manifest : throw new InvalidOperationException("The tool was not saved: " + string.Join(" ", problems));
    }

    /// <summary>create_tool's input → the manifest, code and readme to save. Throws with what to fix.</summary>
    public static (SkillManifest Manifest, string Code, string? Readme) CreateRequest(JsonElement input, string author)
    {
        if (input.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("Tool input must be a JSON object.");
        string Required(string key) => input.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && v.GetString()!.Trim().Length > 0
            ? v.GetString()!.Trim() : throw new InvalidOperationException($"Supply '{key}'.");
        string? Optional(string key) => input.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && v.GetString()!.Trim().Length > 0 ? v.GetString() : null;
        if (!input.TryGetProperty("changesModel", out var changes) || changes.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidOperationException("Supply 'changesModel' as a boolean: true when the tool changes the model.");
        var code = Required("code");
        if (code.Length > MaxCode) throw new InvalidOperationException($"The script is longer than {MaxCode:N0} characters.");
        var (fields, problems) = ParseFields(input.TryGetProperty("fields", out var f) ? f : default);
        if (problems.Count > 0) throw new InvalidOperationException("The tool was not saved: " + string.Join(" ", problems));
        var family = Optional("family") ?? (changes.GetBoolean() ? "Modeling" : "Read");
        var manifest = Create(Required("id"), Required("name"), Required("version"), author, Required("description"), family, changes.GetBoolean(), Required("icon"), fields);
        if (Optional("iconPath") is { } drawn)
        {
            manifest = manifest with { IconPath = drawn.Trim() };
            if (IconPathProblem(manifest.IconPath) is { } problem) throw new InvalidOperationException("The tool was not saved: " + problem);
        }
        return (manifest, code, Optional("readme"));
    }

    /// <summary>A field read from a skill's schema, cut to the form's limits: long label or help shortened, a default the field cannot take dropped.</summary>
    private static ToolField Tidy(ToolField field) => field with
    {
        Label = field.Label.Length > 80 ? field.Label[..80].TrimEnd() : field.Label,
        Help = field.Help.Length > 200 ? field.Help[..199].TrimEnd() + "…" : field.Help,
        Default = field.Default is { } value && (value.Length > 200 || DefaultProblem(field, field.Choices, value) is not null) ? null : field.Default,
    };

    /// <summary>The id of a tool made from a skill when none is given: the skill's id with "-tool".</summary>
    public static string DefaultToolId(string skillId) => skillId.Length + 5 <= 64 ? skillId + "-tool" : skillId[..59] + "-tool";

    /// <summary>
    /// "Make it a tool": a tool manifest from a saved skill, keeping its inputs (the code reads the same names), family,
    /// changesModel and Revit years, with the fields from <see cref="Fields"/>. Throws with what to fix.
    /// </summary>
    public static SkillManifest FromSkill(SkillManifest skill, string author, string? id = null, string? version = null, string? icon = null, string? name = null, string? iconPath = null)
    {
        if (skill.IsTool) throw new InvalidOperationException($"{skill.Name} is already a tool.");
        var unsupported = skill.InputSchema.ValueKind == JsonValueKind.Object && skill.InputSchema.TryGetProperty("properties", out var inputs) && inputs.ValueKind == JsonValueKind.Object
            ? inputs.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.Object && p.Value.TryGetProperty("type", out var t) && (t.ToString().Contains("array") || t.ToString().Contains("object"))).Select(p => p.Name).ToArray() : [];
        if (unsupported.Length > 0)
            throw new InvalidOperationException($"{skill.Name} takes a list or a group of values ({string.Join(", ", unsupported)}), which a tool's form cannot ask for yet. Ask an agent to build the tool with create_tool instead.");
        var manifest = skill with
        {
            Id = string.IsNullOrWhiteSpace(id) ? DefaultToolId(skill.Id) : id.Trim(),
            Version = string.IsNullOrWhiteSpace(version) ? "1.0.0" : version.Trim(),
            Name = string.IsNullOrWhiteSpace(name) ? skill.Name : name.Trim(),
            Author = author, Kind = Tool, Icon = string.IsNullOrWhiteSpace(icon) ? "tool" : icon.Trim(), IconPath = string.IsNullOrWhiteSpace(iconPath) ? skill.IconPath : iconPath.Trim(), Fields = Fields(skill).Select(Tidy).ToArray(),
        };
        var problems = SkillManifest.Validate(manifest);
        return problems.Count == 0 ? manifest : throw new InvalidOperationException("The tool was not made: " + string.Join(" ", problems));
    }
}
/// <summary>The portable fields of LearnedRule. No project notes, evidence, room objects or author-log payloads.</summary>
public sealed record PackagedRule(string Id, string Kind, string Category, string NameHas, IReadOnlyList<string> RoomWords, int Count = 1)
{
    // Kind Value only (ValueCheck): what must be true of each element, and which elements it is about. Null otherwise.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ValueCheck? Must { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<ValueCheck>? Where { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Level { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Type { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string Sentence => Kind switch
    {
        "Value" => $"Every {What}{ValueCheck.Scope(Where, Level, Type)}: {Must?.Sentence}.",
        "MustBeIn" => $"Every {What} is in a room named {Rooms}.",
        "MustContain" => $"Every room named {Rooms} has at least {Count} {What}.",
        "MustNotContain" => $"No room named {Rooms} has {What}.",
        _ => $"No room named {Rooms} has more than {Count} {What}."
    };
    [System.Text.Json.Serialization.JsonIgnore] private string What => NameHas.Length > 0 ? $"{Category} with \"{NameHas}\"" : Category;
    [System.Text.Json.Serialization.JsonIgnore] private string Rooms => string.Join(" or ", RoomWords.Select(w => $"\"{w}\""));

    public static IReadOnlyList<PackagedRule> Read(byte[] bytes)
    {
        using var json = System.Text.Json.JsonDocument.Parse(new System.Text.UTF8Encoding(false, true).GetString(bytes));
        if (json.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array) throw new InvalidDataException("rules.json must be a list of rules.");
        var rules = new List<PackagedRule>(); var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in json.RootElement.EnumerateArray())
        {
            if (item.ValueKind != System.Text.Json.JsonValueKind.Object) throw new InvalidDataException("Every rules.json entry must be a rule object.");
            var fields = item.EnumerateObject().ToArray();
            if (fields.GroupBy(p => p.Name).Any(g => g.Count() > 1) || fields.Any(p => p.Name is not ("id" or "kind" or "category" or "nameHas" or "roomWords" or "count" or "origin" or "must" or "where" or "level" or "type")))
                throw new InvalidDataException("rules.json contains duplicate or unsupported fields; project data is not a rule.");
            string Text(string key, bool required = true)
            {
                if (!item.TryGetProperty(key, out var v) && !required) return "";
                return v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString()! : throw new InvalidDataException($"rules.json rule needs '{key}' as text.");
            }
            var id = Text("id"); var kind = Text("kind"); var category = Text("category"); var name = Text("nameHas", false);
            if (kind == "Value")
            {
                if (string.IsNullOrWhiteSpace(id) || !ids.Add(id) || string.IsNullOrWhiteSpace(category)) throw new InvalidDataException("rules.json contains an invalid rule: check its identity, kind and category.");
                rules.Add(ReadValue(item, new(id, kind, category, name, [])));
                continue;
            }
            if (fields.Any(p => p.Name is "must" or "where" or "level" or "type")) throw new InvalidDataException("rules.json: must, where, level and type belong to kind Value.");
            if (!item.TryGetProperty("roomWords", out var words) || words.ValueKind != System.Text.Json.JsonValueKind.Array || words.EnumerateArray().Any(w => w.ValueKind != System.Text.Json.JsonValueKind.String))
                throw new InvalidDataException("rules.json needs roomWords as a list of words.");
            var roomWords = words.EnumerateArray().Select(w => w.GetString()!).ToArray();
            var count = 1;
            if (item.TryGetProperty("count", out var number) && (number.ValueKind != System.Text.Json.JsonValueKind.Number || !number.TryGetInt32(out count))) throw new InvalidDataException("rules.json count must be a whole number.");
            if (string.IsNullOrWhiteSpace(id) || !ids.Add(id) || string.IsNullOrWhiteSpace(category) || roomWords.Length == 0 || roomWords.All(string.IsNullOrWhiteSpace) ||
                kind is not ("MustBeIn" or "MustContain" or "MustNotContain" or "AtMost") || count > 999 || kind == "MustContain" && count < 1 || kind == "AtMost" && count < 0)
                throw new InvalidDataException("rules.json contains an invalid rule: check its identity, kind, category, room words and count.");
            rules.Add(new(id, kind, category, name, roomWords, count));
        }
        return rules;
    }

    /// <summary>The value part of a rule of kind Value, read as strictly as the rest of the package.</summary>
    private static PackagedRule ReadValue(System.Text.Json.JsonElement item, PackagedRule rule)
    {
        var problems = new List<string>();
        var must = item.TryGetProperty("must", out var asked) ? ValueCheck.Read(asked, "must", problems) : null;
        var where = new List<ValueCheck>();
        if (item.TryGetProperty("where", out var list))
        {
            if (list.ValueKind != System.Text.Json.JsonValueKind.Array) throw new InvalidDataException("rules.json where must be a list of checks.");
            foreach (var one in list.EnumerateArray())
                if (ValueCheck.Read(one, "where", problems) is { } check) where.Add(check);
        }
        string? Words(string key) => item.TryGetProperty(key, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String && v.GetString() is { Length: > 0 } text ? text : null;
        if (problems.Count == 0) problems.AddRange(ValueCheck.Problems(must, where));
        if (problems.Count > 0) throw new InvalidDataException("rules.json contains an invalid rule: " + string.Join(" ", problems));
        return rule with { Must = must, Where = where.Count > 0 ? where : null, Level = Words("level"), Type = Words("type") };
    }
}
