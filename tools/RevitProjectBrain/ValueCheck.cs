using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
namespace RevitProjectBrain;

/// <summary>What a rule of kind Value asks of a parameter or a size (docs/RULES.md).</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ValueTest { AtLeast, AtMost, Equal, Between, Filled, Unique }

/// <summary>
/// One question about one element that code can answer by reading it: its parameter or its size, and what it must be. The
/// unit is always said, never taken from the project's settings, so the same rule means the same in every model. Used for
/// what a rule asks (must) and for which elements it is about (where). Plain code, no Revit.
/// </summary>
public sealed record ValueCheck(ValueTest Test)
{
    /// <summary>The parameter's name as Revit shows it: the element's own, otherwise its type's.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Parameter { get; init; }
    /// <summary>A size Octopus measures itself: width, height, length, thickness, area or volume.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Size { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? Value { get; init; }
    /// <summary>The upper end of Between.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? To { get; init; }
    /// <summary>The words of Equal, when the parameter holds words.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Text { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Unit { get; init; }

    public static readonly IReadOnlyDictionary<string, string[]> Sizes = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["width"] = Lengths, ["height"] = Lengths, ["length"] = Lengths, ["thickness"] = Lengths,
        ["area"] = Areas, ["volume"] = Volumes,
    };

    private static string[] Lengths => ["mm", "cm", "m", "in", "ft"];
    private static string[] Areas => ["mm2", "cm2", "m2", "in2", "ft2"];
    private static string[] Volumes => ["m3", "l", "ft3"];
    private static readonly string[] Fields = ["parameter", "size", "test", "value", "to", "text", "unit"];

    [JsonIgnore] public string Of => Size ?? Parameter ?? "";
    [JsonIgnore] public bool NeedsNumber => Test is ValueTest.AtLeast or ValueTest.AtMost or ValueTest.Between || Test == ValueTest.Equal && Value is not null;

    /// <summary>The check as the end of a sentence: "width is at least 900 mm".</summary>
    [JsonIgnore]
    public string Sentence => Test switch
    {
        ValueTest.AtLeast => $"{Of} is at least {Number(Value ?? 0)}",
        ValueTest.AtMost => $"{Of} is at most {Number(Value ?? 0)}",
        ValueTest.Between => $"{Of} is between {Number(Value ?? 0)} and {Number(To ?? 0)}",
        ValueTest.Equal => Value is { } value ? $"{Of} is {Number(value)}" : $"{Of} is \"{Text}\"",
        ValueTest.Filled => $"{Of} is filled in",
        _ => $"{Of} is different on each",
    };

    /// <summary>A number with the check's unit, with enough digits to see why it passes or fails.</summary>
    public string Number(double value) =>
        value.ToString("0.######", CultureInfo.InvariantCulture) + (string.IsNullOrEmpty(Unit) ? "" : " " + Unit);

    /// <summary>What is wrong with the check, in plain words; empty when code can answer it.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(Parameter) == string.IsNullOrWhiteSpace(Size)) problems.Add("Give either parameter (its name in Revit) or size, not both.");
        if (Size is { Length: > 0 } size)
        {
            if (!Sizes.TryGetValue(size, out var units)) problems.Add($"size must be {string.Join(", ", Sizes.Keys)}; for anything else give the parameter's name.");
            else if (Test == ValueTest.Filled) problems.Add("A size is always there: filled is for a parameter.");
            else if (!units.Contains(Unit)) problems.Add($"Say the unit of {size}: {string.Join(", ", units)}.");
        }
        if (new[] { Value, To }.Any(n => n is { } x && (double.IsNaN(x) || double.IsInfinity(x)))) problems.Add("The number is not a number.");
        if (Test is ValueTest.AtLeast or ValueTest.AtMost && Value is null) problems.Add("Give value, the number it is compared with.");
        if (Test == ValueTest.Between && (Value is null || To is null || Value > To)) problems.Add("Between needs value (the lower number) and to (the higher one).");
        if (Test == ValueTest.Equal && Value is null == string.IsNullOrWhiteSpace(Text)) problems.Add("Equal needs either value (a number) or text (words).");
        if (Test != ValueTest.Equal && Text is not null) problems.Add("text goes with the test equal only.");
        if (Test != ValueTest.Between && To is not null) problems.Add("to goes with the test between only.");
        if (Test is ValueTest.Filled or ValueTest.Unique && Value is not null) problems.Add("filled and unique compare with no number: leave value out.");
        return problems;
    }

    /// <summary>Reads one check strictly: a field Octopus does not know is said, never ignored.</summary>
    public static ValueCheck? Read(JsonElement item, string name, List<string> problems)
    {
        if (item.ValueKind != JsonValueKind.Object) { problems.Add($"{name} must be an object: {{size or parameter, test, value, to, text, unit}}."); return null; }
        var strange = item.EnumerateObject().Select(p => p.Name).Where(n => !Fields.Contains(n)).ToArray();
        if (strange.Length > 0) { problems.Add($"{name} does not know {string.Join(", ", strange)}; it takes {string.Join(", ", Fields)}."); return null; }
        string? Words(string key) => item.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && v.GetString()!.Trim() is { Length: > 0 } text ? text : null;
        double? Amount(string key)
        {
            if (!item.TryGetProperty(key, out var v) || v.ValueKind == JsonValueKind.Null) return null;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var number)) return number;
            problems.Add($"{name}: {key} must be a number, with its unit in unit.");
            return null;
        }
        var test = Words("test") ?? "";
        if (!test.All(char.IsLetter) || !Enum.TryParse<ValueTest>(test, true, out var asked))
        {
            problems.Add($"{name}: test must be atLeast, atMost, equal, between, filled or unique.");
            return null;
        }
        var before = problems.Count;
        var check = new ValueCheck(asked)
        {
            Parameter = Words("parameter"), Size = Words("size")?.ToLowerInvariant(), Value = Amount("value"), To = Amount("to"),
            Text = Words("text"), Unit = Tidy(Words("unit")),
        };
        if (problems.Count > before) return null;
        var wrong = check.Problems();
        problems.AddRange(wrong.Select(w => $"{name}: {w}"));
        return wrong.Count == 0 ? check : null;
    }

    /// <summary>"m²" and "M2" are "m2"; a unit name Octopus has no short form for stays as written.</summary>
    private static string? Tidy(string? unit)
    {
        if (unit is null) return null;
        var plain = unit.Replace("²", "2").Replace("³", "3");
        return Lengths.Concat(Areas).Concat(Volumes).Append("deg").FirstOrDefault(u => u.Equals(plain, StringComparison.OrdinalIgnoreCase)) ?? unit;
    }

    /// <summary>The same words for the same question, to tell whether two rules ask the same.</summary>
    public static string Key(ValueCheck? must, IReadOnlyList<ValueCheck>? where, string? level, string? type) =>
        must is null ? "" : string.Join("|", new[] { One(must), level ?? "", type ?? "" }.Concat((where ?? []).Select(One).Order(StringComparer.Ordinal))).ToLowerInvariant();

    private static string One(ValueCheck c) => $"{c.Size is not null}:{c.Sentence}";

    /// <summary>The elements a rule is about beyond their category, in words: level, type and the where checks.</summary>
    public static string Scope(IReadOnlyList<ValueCheck>? where, string? level, string? type) =>
        (level is { Length: > 0 } ? $" on level \"{level}\"" : "") + (type is { Length: > 0 } ? $" of type \"{type}\"" : "") +
        (where is { Count: > 0 } ? " whose " + string.Join(" and ", where.Select(w => w.Sentence)) : "");

    /// <summary>What is wrong with the value part of a rule (kind Value), in plain words.</summary>
    public static IEnumerable<string> Problems(ValueCheck? must, IReadOnlyList<ValueCheck>? where)
    {
        if (must is null) yield return "Say what must be true in must: a size or a parameter, the test and the number with its unit.";
        foreach (var problem in must?.Problems() ?? []) yield return problem;
        if (where?.Count > 5) yield return "Give at most 5 where checks.";
        foreach (var check in where ?? [])
        {
            foreach (var problem in check.Problems()) yield return problem;
            if (check.Test == ValueTest.Unique) yield return "unique is what a rule can ask in must, not a filter in where.";
        }
    }
}

public enum ReadingState { Read, Empty, Missing, Unreadable }

/// <summary>
/// What an element's parameter or size said, read by code: a number in the unit the rule asked for, or words. From names
/// the parameter it came from, so the evidence can be found again in Revit.
/// </summary>
public sealed record ValueReading(ReadingState State, double? Number = null, string Text = "", string From = "", string Why = "")
{
    public static ValueReading Empty(string from) => new(ReadingState.Empty, From: from);
    public static readonly ValueReading Missing = new(ReadingState.Missing);
    public static ValueReading Unreadable(string why) => new(ReadingState.Unreadable, Why: why);
    public static ValueReading Of(double number, string from) => new(ReadingState.Read, number, "", from);
    public static ValueReading Of(string text, string from) => new(ReadingState.Read, null, text, from);

    /// <summary>
    /// Whether the check holds for this reading: yes, no, or null when it cannot be judged, with what was read. A
    /// difference under a millionth of the number is the rounding of Revit's feet, not a difference.
    /// </summary>
    public (bool? Holds, string Said) Meets(ValueCheck check)
    {
        switch (State)
        {
            case ReadingState.Missing: return (null, check.Size is null ? $"has no parameter named {check.Parameter}" : $"has no {check.Size} Octopus can read");
            case ReadingState.Unreadable: return (null, Why);
            case ReadingState.Empty: return (check.Test == ValueTest.Filled ? false : null, $"{check.Of} is empty");
        }
        var from = From.Length > 0 && !From.Equals(check.Of, StringComparison.OrdinalIgnoreCase) ? $" ({From})" : "";
        if (check.Test == ValueTest.Filled) return (true, $"{check.Of} is filled in");
        if (check.Test == ValueTest.Unique) return (null, $"{check.Of} is {Words(check)}");
        if (!check.NeedsNumber)
            return Number is null
                ? (string.Equals(Text.Trim(), check.Text!.Trim(), StringComparison.OrdinalIgnoreCase), $"{check.Of} is \"{Text}\"{from}")
                : (null, $"{check.Of} is a number: the rule must give value, not text");
        var number = Number ?? (string.IsNullOrEmpty(check.Unit) && double.TryParse(Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var typed) ? typed : null as double?);
        if (number is not { } found) return (null, $"{check.Of} holds words (\"{Text}\"), not a number");
        bool Below(double limit) => found < limit - Slack(limit);
        bool Above(double limit) => found > limit + Slack(limit);
        var holds = check.Test switch
        {
            ValueTest.AtLeast => !Below(check.Value!.Value),
            ValueTest.AtMost => !Above(check.Value!.Value),
            ValueTest.Between => !Below(check.Value!.Value) && !Above(check.To!.Value),
            _ => !Below(check.Value!.Value) && !Above(check.Value!.Value),
        };
        return (holds, $"{check.Of} is {check.Number(found)}{from}");
    }

    /// <summary>The value as words, and the key two elements share when they have the same one.</summary>
    public string Words(ValueCheck check) => Number is { } number ? check.Number(number) : $"\"{Text.Trim()}\"";
    public string Key => Number is { } number ? "n:" + number.ToString("G9", CultureInfo.InvariantCulture) : "t:" + Text.Trim().ToUpperInvariant();

    private static double Slack(double limit) => Math.Max(1e-9, Math.Abs(limit) * 1e-6);
}
