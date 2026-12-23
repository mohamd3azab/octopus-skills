using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RevitProjectBrain;

/// <summary>
/// One Octopus Flow (docs/OCTOPUS_FLOW.md): a graph of steps across Revit, Rhino, Grasshopper and AutoCAD. Edges are not
/// stored: each node lists its parents. The file format is docs/octopus-flow/octoflow.schema.json. Plain data.
/// </summary>
public sealed class Flow
{
    public string Format { get; set; } = "octoflow";
    public int Version { get; set; } = 1;
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public FlowProject? Project { get; set; }
    public string? Author { get; set; }
    /// <summary>"agent" or "person": who built the flow first.</summary>
    public string? BuiltBy { get; set; }
    /// <summary>The person's exact words when the agent built the flow.</summary>
    public string? Request { get; set; }
    public string? Source { get; set; }
    /// <summary>True once the person changed a flow the agent built.</summary>
    public bool? Edited { get; set; }
    public List<FlowEdit> History { get; set; } = [];
    public string? CreatedAt { get; set; }
    public string? UpdatedAt { get; set; }
    public List<FlowNode> Nodes { get; set; } = [];
}

public sealed class FlowProject
{
    /// <summary>The project's own id (docs/PROJECTS.md), which no rename changes; missing in a flow that knows only a name.</summary>
    public string? Id { get; set; }
    /// <summary>The project's name when the flow was put in it, for showing.</summary>
    public string? Name { get; set; }
    public List<string>? Files { get; set; }
}

/// <summary>One entry of the append-only edit history: who changed what, so the agent sees the person's edits.</summary>
public sealed class FlowEdit
{
    public string At { get; set; } = "";
    public string By { get; set; } = "";
    public string Op { get; set; } = "";
    public string? NodeId { get; set; }
}

public sealed class FlowNode
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Title { get; set; } = "";
    public List<string> Parents { get; set; } = [];
    /// <summary>What the author says the step can do to a model: none, edit, big or delete. The run judges by what really changed.</summary>
    public string Changes { get; set; } = "none";
    public JsonObject Config { get; set; } = [];
    public FlowPosition? Position { get; set; }

    /// <summary>A text setting of the node's config, or "".</summary>
    public string Text(string key) =>
        Config[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
}

public sealed class FlowPosition
{
    public double X { get; set; }
    public double Y { get; set; }
}

/// <summary>Reading, checking and writing flows. Plain code, tested in tests/FlowChecks without any program.</summary>
public static class FlowRules
{
    public static readonly IReadOnlyList<string> Kinds =
        ["trigger", "tool", "code", "agent", "logic", "approval", "output", "revit", "rhino", "grasshopper", "autocad"];

    public static readonly IReadOnlyList<string> ChangeLevels = ["none", "edit", "big", "delete"];

    public const int MaxNodes = 60;

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly Regex IdPattern = new("^[A-Za-z0-9_-]{1,64}$", RegexOptions.Compiled);

    public static bool GoodId(string id) => IdPattern.IsMatch(id ?? "");

    /// <summary>A flow from its file's text. Throws with what is wrong; does not check the graph (see <see cref="Problems"/>).</summary>
    public static Flow Parse(string json)
    {
        Flow? flow;
        try
        {
            flow = JsonSerializer.Deserialize<Flow>(json, Json);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("The flow file is not valid JSON: " + ex.Message);
        }
        if (flow is null)
            throw new InvalidOperationException("The flow file is empty.");
        flow.History ??= [];
        flow.Nodes ??= [];
        foreach (var node in flow.Nodes)
        {
            node.Parents ??= [];
            node.Config ??= [];
            node.Changes ??= "none";
        }
        return flow;
    }

    public static string Write(Flow flow) => JsonSerializer.Serialize(flow, Json);

    /// <summary>A deep copy, to edit without touching the original.</summary>
    public static Flow Copy(Flow flow) => Parse(Write(flow));

    /// <summary>Everything that keeps the flow from being saved, in plain words; empty when it is good.</summary>
    public static IReadOnlyList<string> Problems(Flow flow)
    {
        var problems = new List<string>();
        if (flow.Format != "octoflow" || flow.Version != 1)
            problems.Add("This is not an Octopus Flow file of version 1.");
        if (!GoodId(flow.Id))
            problems.Add("The flow's id must be 1 to 64 letters, digits, - or _.");
        if (string.IsNullOrWhiteSpace(flow.Name) || flow.Name.Length > 120)
            problems.Add("The flow needs a name of up to 120 characters.");
        if (flow.Nodes.Count > MaxNodes)
            problems.Add($"A flow has at most {MaxNodes} steps. Split it into two flows.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in flow.Nodes)
        {
            var name = Label(node);
            if (!GoodId(node.Id))
                problems.Add($"Step {name}: its id must be 1 to 64 letters, digits, - or _.");
            else if (!ids.Add(node.Id))
                problems.Add($"Two steps have the id {node.Id}.");
            if (!Kinds.Contains(node.Kind))
                problems.Add($"Step {name}: kind \"{node.Kind}\" is not one of {string.Join(", ", Kinds)}.");
            if (string.IsNullOrWhiteSpace(node.Title) || node.Title.Length > 80)
                problems.Add($"Step {name} needs a title of up to 80 characters.");
            if (!ChangeLevels.Contains(node.Changes))
                problems.Add($"Step {name}: changes must be none, edit, big or delete.");
        }
        foreach (var node in flow.Nodes)
        {
            var name = Label(node);
            foreach (var parent in node.Parents)
            {
                if (parent == node.Id)
                    problems.Add($"Step {name} cannot come after itself.");
                else if (!ids.Contains(parent))
                    problems.Add($"Step {name} comes after {parent}, which is not in the flow.");
            }
            if (node.Parents.Distinct(StringComparer.Ordinal).Count() != node.Parents.Count)
                problems.Add($"Step {name} names the same step twice in its parents.");
            if (node.Kind == "trigger" && node.Parents.Count > 0)
                problems.Add($"Step {name} is a trigger: a flow starts there, so it has no steps before it.");
            if (node.Kind != "trigger" && node.Parents.Count == 0)
                problems.Add($"Step {name} has no step before it. Only a trigger starts a flow; link it after one.");
            foreach (var used in FlowValues.References(node.Config))
            {
                if (!ids.Contains(used))
                    problems.Add($"Step {name} reads {{{{{used}.output…}}}}, but there is no step {used}.");
                else if (!Ancestors(flow, node.Id).Contains(used))
                    problems.Add($"Step {name} reads the output of {used}, which does not run before it. Link {used} before {node.Id}.");
            }
        }
        foreach (var trigger in flow.Nodes.Where(n => n.Kind == "trigger"))
        {
            if (FlowTrigger.From(flow, trigger).Problem() is { Length: > 0 } bad)
                problems.Add($"Step {Label(trigger)}: {bad}");
        }
        if (!flow.Nodes.Any(n => n.Kind == "trigger"))
            problems.Add("A flow needs a trigger: the step it starts from (\"Run by hand\" is one).");
        if (Cycle(flow) is { } loop)
            problems.Add("The steps make a loop: " + loop + ". A flow only goes forward.");
        return problems;
    }

    /// <summary>A loop in the graph as "a → b → a", or null.</summary>
    public static string? Cycle(Flow flow)
    {
        var byId = ById(flow);
        var state = new Dictionary<string, int>(StringComparer.Ordinal);
        var path = new List<string>();
        foreach (var node in flow.Nodes)
        {
            // The walk goes from a step to the steps before it; the loop is reported in the order the steps run.
            if (Visit(node.Id) is { } found)
                return string.Join(" → ", Enumerable.Reverse(found.Split([" → "], StringSplitOptions.None)));
        }
        return null;

        string? Visit(string id)
        {
            if (!byId.TryGetValue(id, out var node))
                return null;
            if (state.TryGetValue(id, out var seen))
            {
                if (seen == 2)
                    return null;
                var start = path.IndexOf(id);
                return string.Join(" → ", path.Skip(start).Append(id));
            }
            state[id] = 1;
            path.Add(id);
            foreach (var parent in node.Parents)
            {
                if (Visit(parent) is { } found)
                    return found;
            }
            path.RemoveAt(path.Count - 1);
            state[id] = 2;
            return null;
        }
    }

    /// <summary>The steps in an order they can run in: each after all its parents, otherwise in the file's order.</summary>
    public static IReadOnlyList<FlowNode> Order(Flow flow)
    {
        var done = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<FlowNode>();
        var left = flow.Nodes.ToList();
        while (left.Count > 0)
        {
            var next = left.FirstOrDefault(n => n.Parents.All(done.Contains));
            if (next is null)
                throw new InvalidOperationException("The steps make a loop: " + (Cycle(flow) ?? "unknown") + ".");
            ordered.Add(next);
            done.Add(next.Id);
            left.Remove(next);
        }
        return ordered;
    }

    /// <summary>Each step's depth: the longest path to it from a trigger (a trigger is 0). Used to lay the flow out.</summary>
    public static IReadOnlyDictionary<string, int> Depths(Flow flow)
    {
        var depth = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var node in Order(flow))
        {
            var deepest = node.Parents.Count == 0 ? -1 : node.Parents.Max(p => depth[p]);
            depth[node.Id] = deepest + 1;
        }
        return depth;
    }

    /// <summary>Every step that runs before this one, directly or through others.</summary>
    public static IReadOnlyCollection<string> Ancestors(Flow flow, string id)
    {
        var byId = ById(flow);
        var found = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        queue.Enqueue(id);
        while (queue.Count > 0)
        {
            if (!byId.TryGetValue(queue.Dequeue(), out var node))
                continue;
            foreach (var parent in node.Parents)
            {
                if (found.Add(parent))
                    queue.Enqueue(parent);
            }
        }
        return found;
    }

    /// <summary>This step and every step after it, directly or through others.</summary>
    public static IReadOnlyCollection<string> Descendants(Flow flow, string id)
    {
        var found = new HashSet<string>(StringComparer.Ordinal) { id };
        var grew = true;
        while (grew)
        {
            grew = false;
            foreach (var node in flow.Nodes)
            {
                if (!found.Contains(node.Id) && node.Parents.Any(found.Contains))
                {
                    found.Add(node.Id);
                    grew = true;
                }
            }
        }
        return found;
    }

    public static Dictionary<string, FlowNode> ById(Flow flow)
    {
        var map = new Dictionary<string, FlowNode>(StringComparer.Ordinal);
        foreach (var node in flow.Nodes)
            map[node.Id] = node;
        return map;
    }

    /// <summary>The flow as a Mermaid diagram, for an AI app to show the person.</summary>
    public static string Mermaid(Flow flow)
    {
        var lines = new List<string> { "flowchart LR" };
        foreach (var node in flow.Nodes)
        {
            var title = node.Title.Replace("\"", "'");
            var changes = node.Changes is "none" or "" ? "" : " · " + node.Changes;
            lines.Add($"  {node.Id}[\"{title}<br/>{node.Kind}{changes}\"]");
        }
        foreach (var node in flow.Nodes)
        {
            foreach (var parent in node.Parents)
                lines.Add($"  {parent} --> {node.Id}");
        }
        return string.Join("\n", lines);
    }

    private static string Label(FlowNode node) =>
        string.IsNullOrWhiteSpace(node.Title) ? node.Id : $"{node.Id} ({node.Title})";
}
