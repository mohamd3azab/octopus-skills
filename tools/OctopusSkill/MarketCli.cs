using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using RevitProjectBrain;

namespace OctopusSkill;

/// <summary>
/// The marketplace's flows and agents in the catalog's repository (docs/MARKETPLACE.md): one folder per version,
/// flows/&lt;id&gt;/&lt;version&gt;/flow.json and agents/&lt;id&gt;/&lt;version&gt;/agent.json, each with an optional README.md.
/// Checks a folder, and packs, signs and lists every version for index.json.
/// </summary>
public static class MarketCli
{
    public const string FlowFile = "flow.json";
    public const string AgentFile = "agent.json";
    private const string Readme = "README.md";
    private static readonly Regex GoodVersion = new(@"^[0-9]+\.[0-9]+\.[0-9]+$", RegexOptions.CultureInvariant);

    public static bool IsFlow(string folder) => Directory.Exists(folder) && File.Exists(Path.Combine(folder, FlowFile));

    public static bool IsAgent(string folder) => Directory.Exists(folder) && File.Exists(Path.Combine(folder, AgentFile));

    /// <summary>A flow's version folder, checked: the flow's rules, its identity, no project data, and its C# steps.</summary>
    public static FlowPackage ReadFlow(string folder, string? revitApi, List<string> problems)
    {
        var (id, version) = Identity(folder, FlowFile, problems);
        var text = File.ReadAllText(Path.Combine(folder, FlowFile));
        Flow flow;
        try
        {
            flow = FlowRules.Parse(text);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new InvalidDataException(folder + ": flow.json is not a flow: " + ex.Message);
        }
        problems.AddRange(FlowRules.Problems(flow).Select(p => folder + ": " + p));
        if (flow.Id != id)
            problems.Add(folder + ": the flow's id must be its folder's name.");
        if (string.IsNullOrWhiteSpace(flow.Author) || flow.Author!.Length > 80)
            problems.Add(folder + ": author: 1 to 80 characters.");
        if (string.IsNullOrWhiteSpace(flow.Description) || flow.Description!.Length > 600)
            problems.Add(folder + ": description: 1 to 600 characters, what the flow does.");
        if (flow.Project is not null || !string.IsNullOrWhiteSpace(flow.Request) || flow.History.Count > 0)
            problems.Add(folder + ": a published flow carries no project, request or history. Octopus Flow's Share prepares it without them.");
        foreach (var node in flow.Nodes)
        {
            // C# steps run as an Octopus script with the step's input before the code (FlowEngine); Python is read by the reviewer.
            if (node.Kind is "code" or "revit" && node.Text("code") is { Length: > 0 } code)
                problems.AddRange(SkillCodeCheck.Check("string flowInput = \"{}\";\n" + code, revitApi).Select(p => $"{folder}: step {node.Id}: {p}"));
        }
        return FlowPackage.Create(flow, version, flow.Author);
    }

    /// <summary>An agent's version folder, checked: the shape of agent.json and the C# of its run_query reads.</summary>
    public static AgentPackage ReadAgent(string folder, string? revitApi, List<string> problems)
    {
        var (id, version) = Identity(folder, AgentFile, problems);
        JsonObject contribution;
        try
        {
            contribution = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, AgentFile))) as JsonObject
                ?? throw new InvalidDataException(folder + ": agent.json must be a JSON object.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(folder + ": agent.json is not JSON: " + ex.Message);
        }
        AgentPackage package;
        try
        {
            package = AgentPackage.FromContribution(id, version, contribution);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidDataException(folder + ": " + ex.Message);
        }
        foreach (var call in package.ReadDefinition()["calls"]!.AsArray())
        {
            if (call?["tool"]?.GetValue<string>() == "run_query" && call["input"]?["code"] is JsonValue code &&
                code.TryGetValue<string>(out var body))
                problems.AddRange(SkillCodeCheck.Check(body, revitApi).Select(p => folder + ": run_query: " + p));
        }
        return package;
    }

    /// <summary>Every version under flows/ (or agents/), packed and signed into packages/, and its index entries.</summary>
    public static List<object> Index(string? root, bool flows, string packages, string? keyVariable, List<string> problems)
    {
        var entries = new List<object>();
        if (root is null || !Directory.Exists(root))
            return entries;
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The " + (flows ? "flows" : "agents") + " root cannot be a symbolic link.");
        foreach (var id in Directory.EnumerateDirectories(root).OrderBy(d => d, StringComparer.Ordinal))
        {
            if ((File.GetAttributes(id) & FileAttributes.ReparsePoint) != 0)
            {
                problems.Add("Symbolic link: " + id);
                continue;
            }
            foreach (var version in Directory.EnumerateDirectories(id).OrderBy(d => d, StringComparer.Ordinal))
            {
                var before = problems.Count;
                try
                {
                    if (flows)
                        entries.Add(FlowEntry(ReadFlow(version, null, problems), packages, keyVariable, problems.Count == before));
                    else
                        entries.Add(AgentEntry(ReadAgent(version, null, problems), packages, keyVariable, problems.Count == before));
                }
                catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
                {
                    problems.Add(ex.Message);
                }
            }
        }
        return entries;
    }

    private static object FlowEntry(FlowPackage package, string packages, string? keyVariable, bool good)
    {
        var flow = package.ReadFlow();
        var trigger = flow.Nodes.Where(n => n.Kind == "trigger").Select(n => FlowTrigger.From(flow, n)).FirstOrDefault();
        var signature = keyVariable is null || !good ? null : SkillSigning.SignMessage(FlowPackage.SignatureMessage(package.Manifest), keyVariable);
        var published = signature is null ? package : package.WithSignature(signature);
        if (good)
            File.WriteAllBytes(Path.Combine(packages, package.FileName), published.ToBytes());
        return new
        {
            package.Manifest.Id,
            package.Manifest.Name,
            package.Manifest.Version,
            package.Manifest.Author,
            Description = flow.Description ?? "",
            Kinds = flow.Nodes.Select(n => n.Kind).Distinct(StringComparer.Ordinal).ToArray(),
            Tools = flow.Nodes.Select(n => n.Text("tool").Trim()).Where(t => t.Length > 0).Distinct(StringComparer.Ordinal).ToArray(),
            ChangesModel = flow.Nodes.Any(n => n.Changes != "none"),
            Steps = flow.Nodes.Select(n => Line(n.Title.Trim().Length > 0 ? n.Title : n.Kind)).Take(50).ToArray(),
            Trigger = trigger?.Kind.ToString() ?? "Manual",
            Schedule = trigger?.Schedule ?? "",
            package.Manifest.ContentHash,
            Signature = signature,
            Package = "packages/" + package.FileName,
        };
    }

    private static object AgentEntry(AgentPackage package, string packages, string? keyVariable, bool good)
    {
        var definition = package.ReadDefinition();
        var signature = keyVariable is null || !good ? null : SkillSigning.SignMessage(AgentPackage.SignatureMessage(package.Manifest), keyVariable);
        var published = signature is null ? package : package.WithSignature(signature);
        if (good)
            File.WriteAllBytes(Path.Combine(packages, package.FileName), published.ToBytes());
        return new
        {
            package.Manifest.Id,
            package.Manifest.Name,
            package.Manifest.Version,
            package.Manifest.Author,
            package.Manifest.Description,
            Schedule = definition["schedule"] is JsonValue s && s.TryGetValue<string>(out var cron) ? cron : "",
            AfterSync = definition["afterSync"] is JsonValue a && a.TryGetValue<bool>(out var sync) && sync,
            Tools = package.Tools(),
            Steps = definition["calls"]!.AsArray().Select(c => Line(c?["input"]?["title"] is JsonValue title &&
                title.TryGetValue<string>(out var said) && said.Trim().Length > 0 ? said : c?["tool"]?.ToString() ?? "")).ToArray(),
            package.Manifest.ContentHash,
            Signature = signature,
            Package = "packages/" + package.FileName,
        };
    }

    /// <summary>One line for the index: trimmed, at most 200 characters.</summary>
    private static string Line(string text)
    {
        var line = text.Trim();
        return line.Length <= 200 ? line : line.Substring(0, 199) + "…";
    }

    /// <summary>The id and version a folder's path gives (…/&lt;id&gt;/&lt;version&gt;), and only the files a version may hold.</summary>
    private static (string Id, string Version) Identity(string folder, string file, List<string> problems)
    {
        var full = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var version = Path.GetFileName(full);
        var id = Path.GetFileName(Path.GetDirectoryName(full) ?? "");
        if (!GoodVersion.IsMatch(version))
            problems.Add(folder + ": the folder must be named for the version, MAJOR.MINOR.PATCH.");
        foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
        {
            var name = Path.GetFileName(entry);
            if (Directory.Exists(entry) || (name != file && name != Readme))
                problems.Add(folder + ": only " + file + " and " + Readme + " may be in a version's folder, not " + name + ".");
        }
        if (new FileInfo(Path.Combine(folder, file)).Length > SkillPackageReader.MaxEntryBytes)
            throw new InvalidDataException(folder + ": " + file + " is over 256 KB.");
        return (id, version);
    }
}
