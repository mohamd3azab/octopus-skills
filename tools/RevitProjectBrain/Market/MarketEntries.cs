using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RevitProjectBrain;

/// <summary>
/// One version of a skill, tool, flow, agent or server as the marketplace takes it: checked, packed and described.
/// Folder is its place in the catalog's repository (skills, flows, agents or servers); Entry is its row of index.json,
/// without a signature.
/// </summary>
public sealed record MarketItem(string Folder, string Kind, string Id, string Version, string Name, string Author, string Description,
    string ContentHash, string PackageFile, byte[] Package, JsonObject Entry)
{
    /// <summary>What it is among all kinds and people: one id of one folder.</summary>
    public string Key => Folder + "/" + Id;

    /// <summary>Its folder in the catalog's repository.</summary>
    public string Path => Key + "/" + Version;
}

/// <summary>
/// Reads the unpacked files of one version (docs/MARKETPLACE.md, "Contributing") and writes its row of index.json. Plain
/// code with one meaning in three places: the octoskill CLI (the reviewed catalog), the Octopus service (what people share
/// before a review) and Octopus itself. The C# inside is not compiled here: the CLI checks it on the pull request, and
/// Octopus compiles and checks every script again before it runs.
/// </summary>
public static class MarketEntries
{
    public const string FlowFile = "flow.json";
    public const string AgentFile = "agent.json";
    public const string ServerFile = "server.json";
    public const string SkillFile = "skill.json";
    public const string Readme = "README.md";
    public static readonly IReadOnlyList<string> Folders = ["skills", "flows", "agents", "servers"];
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Regex GoodVersion = new(@"^[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}\z", RegexOptions.CultureInvariant);

    public static bool IsVersion(string? version) => version is not null && GoodVersion.IsMatch(version);

    /// <summary>The catalog's folder of a kind: a tool lies with the skills.</summary>
    public static string FolderOf(string kind) => kind switch
    {
        "skill" or "tool" => "skills",
        "flow" => "flows",
        "agent" => "agents",
        "server" => "servers",
        _ => throw new InvalidOperationException("The marketplace takes a skill, a tool, a flow, an agent or a server."),
    };

    /// <summary>
    /// The folder, id and version when every path lies in one version's folder (skills/&lt;id&gt;/&lt;version&gt;/…); null
    /// for anything else, such as a change to the catalog's own pages.
    /// </summary>
    public static (string Folder, string Id, string Version)? PlaceOf(IEnumerable<string> paths)
    {
        (string Folder, string Id, string Version)? place = null;
        foreach (var path in paths)
        {
            var parts = path.Split('/');
            if (parts.Length < 4 || !Folders.Contains(parts[0]) || !IsVersion(parts[2]) || parts.Any(p => p.Length == 0 || p is "." or ".."))
                return null;
            var here = (parts[0], parts[1], parts[2]);
            if (place is not null && place != here)
                return null;
            place = here;
        }
        return place;
    }

    /// <summary>Checks and packs one version from its files, by their names inside the version's folder. Throws what is wrong.</summary>
    public static MarketItem Read(string folder, string id, string version, IReadOnlyDictionary<string, byte[]> files)
    {
        if (!Folders.Contains(folder) || !IsVersion(version))
            throw new InvalidOperationException("The folder must be skills, flows, agents or servers, and the version MAJOR.MINOR.PATCH.");
        if (files.Count is 0 or > SkillPackageReader.MaxEntries || files.Values.Any(f => f.Length > SkillPackageReader.MaxEntryBytes))
            throw new InvalidOperationException("A version holds 1 to 50 files of 256 KB at most.");
        if (folder == "skills")
            return ReadSkill(id, version, files);
        var name = folder == "flows" ? FlowFile : folder == "agents" ? AgentFile : ServerFile;
        if (files.Keys.FirstOrDefault(f => f != name && f != Readme) is { } other)
            throw new InvalidOperationException($"Only {name} and {Readme} may be in the version's folder, not {other}.");
        if (!files.TryGetValue(name, out var bytes))
            throw new InvalidOperationException($"{name} is missing.");
        string text;
        try
        {
            text = Utf8.GetString(bytes).TrimStart('\uFEFF');
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidOperationException(name + " is not UTF-8.", ex);
        }
        try
        {
            if (folder == "flows")
                return ReadFlow(id, version, text);
            var contribution = JsonNode.Parse(text) as JsonObject ?? throw new InvalidOperationException(name + " must be a JSON object.");
            return folder == "agents"
                ? Of(AgentPackage.FromContribution(id, version, contribution))
                : Of(ServerPackage.FromContribution(id, version, contribution));
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(name + " is not JSON: " + ex.Message, ex);
        }
    }

    private static MarketItem ReadSkill(string id, string version, IReadOnlyDictionary<string, byte[]> files)
    {
        // Through the archive, so its paths, size and content meet the rules of a downloaded package.
        var bytes = SkillPackageReader.ToArchive(files.ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal));
        var read = SkillPackageReader.Read(bytes);
        if (!read.Success)
            throw new InvalidOperationException(string.Join(" ", read.Problems));
        var package = read.Package!;
        if (package.Manifest.Id != id || package.Manifest.Version != version)
            throw new InvalidOperationException("The folder's id and version must be those of skill.json.");
        var manifest = package.Manifest;
        return new("skills", ToolPackage.KindOf(manifest), id, version, manifest.Name, manifest.Author, manifest.Description,
            package.ContentHash, SkillFileName(manifest), bytes, Entry(package, null));
    }

    private static MarketItem ReadFlow(string id, string version, string text)
    {
        var flow = FlowRules.Parse(text);
        var problems = FlowRules.Problems(flow).Concat(FlowProblems(flow, id)).ToArray();
        if (problems.Length > 0)
            throw new InvalidOperationException(string.Join(" ", problems));
        var package = FlowPackage.Create(flow, version, flow.Author);
        var manifest = package.Manifest;
        return new("flows", "flow", id, version, manifest.Name, manifest.Author, flow.Description ?? "", manifest.ContentHash,
            package.FileName, package.ToBytes(), Entry(package, null));
    }

    private static MarketItem Of(AgentPackage package) => new("agents", "agent", package.Manifest.Id, package.Manifest.Version,
        package.Manifest.Name, package.Manifest.Author, package.Manifest.Description, package.Manifest.ContentHash, package.FileName,
        package.ToBytes(), Entry(package, null));

    private static MarketItem Of(ServerPackage package) => new("servers", "server", package.Manifest.Id, package.Manifest.Version,
        package.Manifest.Name, package.Manifest.Author, package.Manifest.Description, package.Manifest.ContentHash, package.FileName,
        package.ToBytes(), Entry(package, null));

    /// <summary>What a published flow needs beside the flow file's own rules: its identity, and nothing of the person's project.</summary>
    public static IEnumerable<string> FlowProblems(Flow flow, string id)
    {
        if (flow.Id != id)
            yield return "the flow's id must be its folder's name.";
        if (string.IsNullOrWhiteSpace(flow.Author) || flow.Author!.Length > 80)
            yield return "author: 1 to 80 characters.";
        if (string.IsNullOrWhiteSpace(flow.Description) || flow.Description!.Length > 600)
            yield return "description: 1 to 600 characters, what the flow does.";
        if (flow.Project is not null || !string.IsNullOrWhiteSpace(flow.Request) || flow.History.Count > 0)
            yield return "a published flow carries no project, request or history. Octopus Flow's Share prepares it without them.";
    }

    private static string SkillFileName(SkillManifest manifest) => $"{manifest.Id}-{manifest.Version}.octoskill";

    public static JsonObject Entry(SkillPackage package, string? signature)
    {
        var manifest = package.Manifest;
        return new JsonObject
        {
            ["id"] = manifest.Id,
            ["name"] = manifest.Name,
            ["version"] = manifest.Version,
            ["author"] = manifest.Author,
            ["description"] = manifest.Description,
            ["family"] = manifest.Family,
            ["changesModel"] = manifest.ChangesModel,
            ["revit"] = Lines(manifest.Revit),
            ["contentHash"] = package.ContentHash,
            // The marketplace's sections and its page before installing (docs/MARKETPLACE.md).
            ["kind"] = ToolPackage.KindOf(manifest),
            ["inputs"] = Lines(ToolPackage.Fields(manifest).Select(f => f.Label.Length > 0 ? f.Label : f.Name).Take(50)),
            ["signature"] = signature,
            ["package"] = "packages/" + SkillFileName(manifest),
        };
    }

    public static JsonObject Entry(FlowPackage package, string? signature)
    {
        var flow = package.ReadFlow();
        var trigger = flow.Nodes.Where(n => n.Kind == "trigger").Select(n => FlowTrigger.From(flow, n)).FirstOrDefault();
        return new JsonObject
        {
            ["id"] = package.Manifest.Id,
            ["name"] = package.Manifest.Name,
            ["version"] = package.Manifest.Version,
            ["author"] = package.Manifest.Author,
            ["description"] = flow.Description ?? "",
            ["kinds"] = Lines(flow.Nodes.Select(n => n.Kind).Distinct(StringComparer.Ordinal)),
            ["tools"] = Lines(flow.Nodes.Select(n => n.Text("tool").Trim()).Where(t => t.Length > 0).Distinct(StringComparer.Ordinal)),
            ["changesModel"] = flow.Nodes.Any(n => n.Changes != "none"),
            ["steps"] = Lines(flow.Nodes.Select(n => Line(n.Title.Trim().Length > 0 ? n.Title : n.Kind)).Take(50)),
            ["trigger"] = trigger?.Kind.ToString() ?? "Manual",
            ["schedule"] = trigger?.Schedule ?? "",
            ["contentHash"] = package.Manifest.ContentHash,
            ["signature"] = signature,
            ["package"] = "packages/" + package.FileName,
        };
    }

    public static JsonObject Entry(AgentPackage package, string? signature)
    {
        var definition = package.ReadDefinition();
        return new JsonObject
        {
            ["id"] = package.Manifest.Id,
            ["name"] = package.Manifest.Name,
            ["version"] = package.Manifest.Version,
            ["author"] = package.Manifest.Author,
            ["description"] = package.Manifest.Description,
            ["schedule"] = definition["schedule"] is JsonValue s && s.TryGetValue<string>(out var cron) ? cron : "",
            ["afterSync"] = definition["afterSync"] is JsonValue a && a.TryGetValue<bool>(out var sync) && sync,
            ["tools"] = Lines(package.Tools()),
            ["steps"] = Lines(definition["calls"]!.AsArray().Select(c => Line(c?["input"]?["title"] is JsonValue title &&
                title.TryGetValue<string>(out var said) && said.Trim().Length > 0 ? said : c?["tool"]?.ToString() ?? ""))),
            ["contentHash"] = package.Manifest.ContentHash,
            ["signature"] = signature,
            ["package"] = "packages/" + package.FileName,
        };
    }

    public static JsonObject Entry(ServerPackage package, string? signature)
    {
        var server = package.Server();
        var tools = package.Tools() ?? [];
        return new JsonObject
        {
            ["id"] = package.Manifest.Id,
            ["name"] = package.Manifest.Name,
            ["version"] = package.Manifest.Version,
            ["author"] = package.Manifest.Author,
            ["description"] = package.Manifest.Description,
            ["where"] = OutsideServerRules.Where(server),
            ["local"] = !server.IsWeb,
            ["keys"] = Lines(server.Keys.Select(k => k.Name)),
            ["tools"] = Lines(tools.Select(t => Line(t.Name + " · " + (t.ReadOnly ? "only reads, by its own word" : "can change things")))),
            ["changes"] = tools.Count == 0 || tools.Any(t => !t.ReadOnly),
            ["contentHash"] = package.Manifest.ContentHash,
            ["signature"] = signature,
            ["package"] = "packages/" + package.FileName,
        };
    }

    private static JsonArray Lines(IEnumerable<string> lines) => new(lines.Select(l => (JsonNode)l).ToArray());

    /// <summary>One line for the index: trimmed, at most 200 characters.</summary>
    private static string Line(string text)
    {
        var line = text.Trim();
        return line.Length <= 200 ? line : line.Substring(0, 199) + "…";
    }
}
