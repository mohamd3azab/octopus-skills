using System.Globalization;
using System.Text.Json.Nodes;

namespace RevitProjectBrain;

/// <summary>What starts a flow. Only Manual runs by itself today; the others notify the person, who runs it (owner, 2026-12-13).</summary>
public enum FlowTriggerKind { Manual, RevitChange, Sync, Schedule, RhinoLayer }

/// <summary>
/// A flow's trigger as read from its trigger step (docs/OCTOPUS_FLOW.md, phase 3). config.action names the kind
/// ("Manual", "Revit change", "On sync", "Schedule", "Rhino layer changed"); a Revit change can be narrowed with
/// config.categories (names, as Revit shows them) and config.ids (element ids); a schedule has config.schedule (cron:
/// minute hour day month weekday); a Rhino trigger may name config.layer (any layer when it does not);
/// config.debounceSeconds (default 10) waits until the changes are quiet.
/// </summary>
public sealed record FlowTrigger(string Flow, string Name, string Node, FlowTriggerKind Kind, IReadOnlyList<string> Categories,
    IReadOnlyList<string> Ids, string Schedule, string Layer, TimeSpan Debounce)
{
    public const int DefaultDebounceSeconds = 10;

    /// <summary>The triggers of a flow that watch for something (Manual ones are left out).</summary>
    public static IReadOnlyList<FlowTrigger> Of(Flow flow) =>
        flow.Nodes.Where(n => n.Kind == "trigger").Select(n => From(flow, n)).Where(t => t.Kind != FlowTriggerKind.Manual).ToArray();

    public static FlowTrigger From(Flow flow, FlowNode node)
    {
        var action = node.Text("action").Trim().ToLowerInvariant();
        var kind = action switch
        {
            _ when action.Contains("rhino") => FlowTriggerKind.RhinoLayer,
            _ when action.Contains("sync") => FlowTriggerKind.Sync,
            _ when action.Contains("schedule") || action.Contains("cron") || node.Text("schedule").Trim().Length > 0 => FlowTriggerKind.Schedule,
            _ when action.Contains("revit") || action.Contains("change") => FlowTriggerKind.RevitChange,
            _ => FlowTriggerKind.Manual,
        };
        var seconds = node.Config["debounceSeconds"] is JsonValue value && value.TryGetValue<double>(out var s) ? s : DefaultDebounceSeconds;
        return new FlowTrigger(flow.Id, flow.Name, node.Id, kind, Strings(node.Config["categories"]), Strings(node.Config["ids"]),
            node.Text("schedule").Trim(), node.Text("layer").Trim(), TimeSpan.FromSeconds(Math.Max(1, Math.Min(600, seconds))));
    }

    /// <summary>What is wrong with the trigger, in plain words, or "" (checked when the flow is saved).</summary>
    public string Problem() => Kind switch
    {
        FlowTriggerKind.Schedule when FlowSchedule.Problem(Schedule) is { Length: > 0 } bad => bad,
        _ => "",
    };

    /// <summary>Whether a change in Revit starts this trigger: any change, or one in the categories or ids it names.</summary>
    public bool Matches(FlowChange change)
    {
        if (Kind != FlowTriggerKind.RevitChange)
            return false;
        if (Categories.Count == 0 && Ids.Count == 0)
            return change.Any;
        var byCategory = Categories.Count > 0 && change.Categories.Any(c => Categories.Contains(c, StringComparer.OrdinalIgnoreCase));
        var byId = Ids.Count > 0 && change.Ids.Any(id => Ids.Contains(id, StringComparer.Ordinal));
        return byCategory || byId;
    }

    /// <summary>
    /// Whether a change on these Rhino layers (full paths, like "Building::Facade") starts this trigger: any layer when
    /// it names none; otherwise its layer by full path or by its own name, and the layers inside it.
    /// </summary>
    public bool MatchesLayers(IEnumerable<string> layers)
    {
        if (Kind != FlowTriggerKind.RhinoLayer)
            return false;
        var changed = layers.Where(l => l.Length > 0).ToArray();
        if (changed.Length == 0)
            return false;
        if (Layer.Length == 0)
            return true;
        return changed.Any(OnLayer);
    }

    /// <summary>"Building::Facade::Panels" is on the layer "Building::Facade", "Facade" and "Facade::Panels".</summary>
    private bool OnLayer(string path)
    {
        var parts = path.Split(["::"], StringSplitOptions.None);
        for (var start = 0; start < parts.Length; start++)
        {
            var tail = string.Join("::", parts.Skip(start));
            if (tail.Equals(Layer, StringComparison.OrdinalIgnoreCase) || tail.StartsWith(Layer + "::", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>In plain words, for the notice and the agent.</summary>
    public string Words() => Kind switch
    {
        FlowTriggerKind.RevitChange when Categories.Count > 0 => "a change in Revit to " + string.Join(", ", Categories),
        FlowTriggerKind.RevitChange when Ids.Count > 0 => $"a change in Revit to {Ids.Count} watched elements",
        FlowTriggerKind.RevitChange => "a change in the Revit model",
        FlowTriggerKind.Sync => "a Sync with Central",
        FlowTriggerKind.Schedule => "its schedule (" + Schedule + ")",
        FlowTriggerKind.RhinoLayer => Layer.Length > 0 ? "a change on Rhino layer " + Layer : "a change in Rhino",
        _ => "a run by hand",
    };

    private static IReadOnlyList<string> Strings(JsonNode? node) => node switch
    {
        JsonArray array => array.Select(FlowValues.Plain).Where(s => s.Trim().Length > 0).Select(s => s.Trim()).ToArray(),
        JsonValue value when FlowValues.Plain(value).Trim() is { Length: > 0 } one =>
            one.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray(),
        _ => [],
    };
}

/// <summary>
/// One change in Revit as the watcher saw it: categories of the elements added or changed, their ids, and Revit's names
/// for the actions.
/// </summary>
public sealed record FlowChange(string Model, IReadOnlyCollection<string> Categories, IReadOnlyCollection<string> Ids, int Deleted,
    IReadOnlyCollection<string> Actions)
{
    public bool Any => Ids.Count > 0 || Deleted > 0;
}

/// <summary>
/// The waiting room of triggers: a trigger that fired is told once its changes have been quiet for its debounce time,
/// and not again for the same burst; a flow's own changes and changes while it runs never fire it. Plain code.
/// </summary>
public sealed class FlowTriggerDesk
{
    private sealed class Waiting
    {
        public FlowTrigger Trigger = null!;
        public string Model = "";
        public DateTimeOffset First;
        public DateTimeOffset Last;
        public int Changes;
    }

    private readonly Dictionary<string, Waiting> waiting = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> told = new(StringComparer.Ordinal);

    /// <summary>A trigger fired now. Ignored when the change is the flow's own (its run's transactions, or while it runs).</summary>
    public bool Fire(FlowTrigger trigger, string model, DateTimeOffset now, IReadOnlyCollection<string> actions, bool running)
    {
        if (running || IsOwn(trigger, actions))
            return false;
        if (!waiting.TryGetValue(trigger.Flow, out var item))
        {
            waiting[trigger.Flow] = item = new Waiting { Trigger = trigger, Model = model, First = now };
        }
        item.Last = now;
        item.Changes++;
        return true;
    }

    /// <summary>The triggers whose changes have been quiet long enough, each once; they leave the waiting room.</summary>
    public IReadOnlyList<(FlowTrigger Trigger, string Model, int Changes)> Ready(DateTimeOffset now)
    {
        var ready = waiting.Values.Where(w => now - w.Last >= w.Trigger.Debounce).ToArray();
        foreach (var item in ready)
        {
            waiting.Remove(item.Trigger.Flow);
            told[item.Trigger.Flow] = now;
        }
        return ready.Select(w => (w.Trigger, w.Model, w.Changes)).ToArray();
    }

    public bool Waits => waiting.Count > 0;

    /// <summary>
    /// A change the flow made itself: every action is one of Octopus's named after the flow (run_plan names its steps
    /// "Octopus: &lt;flow&gt; · step …").
    /// </summary>
    public static bool IsOwn(FlowTrigger trigger, IReadOnlyCollection<string> actions)
    {
        if (actions.Count == 0)
            return false;
        var name = trigger.Name.Length > 60 ? trigger.Name.Substring(0, 60).Trim() : trigger.Name;
        return actions.All(a => a.StartsWith("Octopus: " + name, StringComparison.Ordinal));
    }
}

/// <summary>Cron schedules (minute hour day month weekday; *, lists, ranges and */n; weekday 0 or 7 is Sunday). Plain code.</summary>
public static class FlowSchedule
{
    private static readonly (int Min, int Max)[] Ranges = [(0, 59), (0, 23), (1, 31), (1, 12), (0, 7)];

    public static string Problem(string cron)
    {
        try
        {
            Parse(cron);
            return "";
        }
        catch (FormatException ex)
        {
            return $"The schedule \"{cron}\" is not cron (minute hour day month weekday, like \"0 8 * * 1-5\" for 8:00 on weekdays): {ex.Message}";
        }
    }

    /// <summary>
    /// Whether a minute after <paramref name="after"/> and up to <paramref name="now"/> is on the schedule (at most one
    /// day back is looked at).
    /// </summary>
    public static bool Due(string cron, DateTimeOffset after, DateTimeOffset now)
    {
        var fields = Parse(cron);
        var start = Floor(after).AddMinutes(1);
        if (now - start > TimeSpan.FromDays(1))
            start = Floor(now).AddDays(-1);
        for (var minute = start; minute <= now; minute = minute.AddMinutes(1))
        {
            if (On(fields, minute))
                return true;
        }
        return false;
    }

    private static DateTimeOffset Floor(DateTimeOffset t) => new(t.Year, t.Month, t.Day, t.Hour, t.Minute, 0, t.Offset);

    private static bool On(HashSet<int>[] fields, DateTimeOffset t)
    {
        var weekday = (int)t.DayOfWeek;
        return fields[0].Contains(t.Minute) && fields[1].Contains(t.Hour) && fields[2].Contains(t.Day) && fields[3].Contains(t.Month)
            && (fields[4].Contains(weekday) || weekday == 0 && fields[4].Contains(7));
    }

    private static HashSet<int>[] Parse(string cron)
    {
        var parts = (cron ?? "").Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 5)
            throw new FormatException("it needs five fields");
        return parts.Select((part, i) => Field(part, Ranges[i].Min, Ranges[i].Max)).ToArray();
    }

    private static HashSet<int> Field(string text, int min, int max)
    {
        var values = new HashSet<int>();
        foreach (var piece in text.Split(','))
        {
            var step = 1;
            var range = piece;
            var slash = piece.IndexOf('/');
            if (slash >= 0)
            {
                step = Number(piece.Substring(slash + 1), 1, max);
                range = piece.Substring(0, slash);
            }
            int from;
            int to;
            if (range == "*")
            {
                from = min;
                to = max;
            }
            else if (range.IndexOf('-') is var dash and > 0)
            {
                from = Number(range.Substring(0, dash), min, max);
                to = Number(range.Substring(dash + 1), min, max);
            }
            else
            {
                from = Number(range, min, max);
                to = slash >= 0 ? max : from;
            }
            if (from > to)
                throw new FormatException($"{piece} runs backwards");
            for (var v = from; v <= to; v += step)
                values.Add(v);
        }
        return values;
    }

    private static int Number(string text, int min, int max) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max
            ? n
            : throw new FormatException($"{text} is not a number from {min} to {max}");
}
