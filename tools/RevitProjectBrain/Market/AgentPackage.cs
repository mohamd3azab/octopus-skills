using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RevitProjectBrain;

public sealed record AgentManifest(string Id, string Name, string Version, string Author, string Description, string ContentHash,
    string? Signature = null);

/// <summary>
/// A standing agent as the marketplace carries it (docs/MARKETPLACE.md): <c>manifest.json</c> and <c>agent.json</c>, the
/// definition an agent is made from (its name, goal, when it runs and its reads). Never its runs, reports, model, the AI
/// that explains it or whether it is on: whoever installs it chooses those. Plain code: Octopus, the octoskill CLI and the
/// checks share it.
/// </summary>
public sealed class AgentPackage
{
    public const string Extension = ".octoagent";
    public const int MostCalls = 20;
    public const int MostRunsPerDay = 48;
    private const string ManifestEntry = "manifest.json";
    private const string AgentEntry = "agent.json";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Regex GoodId = new("^[a-z][a-z0-9.-]{2,63}$", RegexOptions.CultureInvariant);
    private static readonly Regex GoodVersion = new(@"^[0-9]+\.[0-9]+\.[0-9]+$", RegexOptions.CultureInvariant);
    private static readonly Regex GoodTool = new("^[a-z][a-z0-9_]{1,63}$", RegexOptions.CultureInvariant);
    private static readonly Regex Cron = new(@"^[0-9*/,\-]+( [0-9*/,\-]+){4}$", RegexOptions.CultureInvariant);

    /// <summary>The keys agent.json may have; anything else (on, model, explain, runs) is refused.</summary>
    public static readonly IReadOnlyList<string> Keys = ["name", "request", "schedule", "afterSync", "runsPerDay", "calls"];

    private AgentPackage(AgentManifest manifest, byte[] definition)
    {
        Manifest = manifest;
        Definition = definition;
    }

    public AgentManifest Manifest { get; }
    private byte[] Definition { get; }
    public string DefinitionText => Utf8.GetString(Definition);
    public string FileName => Manifest.Id + "-" + Manifest.Version + Extension;

    /// <summary>The definition as the input of standing_agents save: name, request, schedule, afterSync, runsPerDay, calls.</summary>
    public JsonObject ReadDefinition() => JsonNode.Parse(DefinitionText)!.AsObject();

    /// <summary>The tools the agent calls, in order, each once.</summary>
    public IReadOnlyList<string> Tools() => ToolsOf(ReadDefinition());

    public static IReadOnlyList<string> ToolsOf(JsonObject definition) =>
        definition["calls"] is JsonArray calls
            ? calls.Select(c => c?["tool"] is JsonValue v && v.TryGetValue<string>(out var tool) ? tool : "")
                .Where(t => t.Length > 0).Distinct(StringComparer.Ordinal).ToArray()
            : [];

    /// <summary>A package from a definition; the hash is computed here, the manifest's own is ignored.</summary>
    public static AgentPackage Create(AgentManifest manifest, JsonObject definition)
    {
        var bytes = Utf8.GetBytes(definition.ToJsonString(SkillPackageReader.Json));
        var problems = ManifestProblems(manifest).Concat(Problems(bytes, manifest.Name)).ToArray();
        if (problems.Length > 0)
            throw new InvalidOperationException("The agent cannot be packed: " + string.Join(" ", problems));
        var unsigned = manifest with { ContentHash = "", Signature = null };
        return new(unsigned with { ContentHash = Hash(unsigned, bytes) }, bytes);
    }

    /// <summary>
    /// A package from the one file a contributor writes (agents/&lt;id&gt;/&lt;version&gt;/agent.json in the marketplace's
    /// repository): the definition with its author and description beside it.
    /// </summary>
    public static AgentPackage FromContribution(string id, string version, JsonObject contribution)
    {
        var copy = contribution.DeepClone().AsObject();
        var author = Take(copy, "author");
        var description = Take(copy, "description");
        var name = copy["name"] is JsonValue n && n.TryGetValue<string>(out var text) ? text.Trim() : "";
        return Create(new AgentManifest(id, name, version, author, description, ""), copy);

        static string Take(JsonObject from, string key)
        {
            var value = from[key] is JsonValue v && v.TryGetValue<string>(out var text) ? text.Trim() : "";
            from.Remove(key);
            return value;
        }
    }

    /// <summary>The file a contributor writes for this package: the definition with author and description beside it.</summary>
    public JsonObject Contribution()
    {
        var file = new JsonObject
        {
            ["name"] = Manifest.Name,
            ["description"] = Manifest.Description,
            ["author"] = Manifest.Author,
        };
        foreach (var (key, value) in ReadDefinition())
        {
            if (key != "name")
                file[key] = value?.DeepClone();
        }
        return file;
    }

    public static AgentPackage Read(byte[] bytes, string publicKeyPem)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        return Read(stream, publicKeyPem);
    }

    public static AgentPackage Read(Stream stream, string publicKeyPem)
    {
        var (entries, problems) = SkillPackageReader.ReadArchive(stream);
        if (problems.Count != 0)
            throw new InvalidOperationException(string.Join(" ", problems));
        if (entries.Count != 2 || !entries.TryGetValue(ManifestEntry, out var manifestBytes) ||
            !entries.TryGetValue(AgentEntry, out var definition))
            throw new InvalidOperationException("An agent package contains only manifest.json and agent.json.");
        AgentManifest manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<AgentManifest>(Utf8.GetString(manifestBytes), SkillPackageReader.Json)
                ?? throw new InvalidOperationException("The agent manifest is empty.");
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException)
        {
            throw new InvalidOperationException("The agent manifest is invalid: " + ex.Message, ex);
        }
        return FromDefinition(manifest, definition, publicKeyPem);
    }

    /// <summary>Checks the manifest, the definition and the hash, and the signature when there is one.</summary>
    public static AgentPackage FromDefinition(AgentManifest manifest, byte[] definition, string publicKeyPem)
    {
        var problems = ManifestProblems(manifest).Concat(Problems(definition, manifest.Name)).ToArray();
        if (problems.Length > 0)
            throw new InvalidOperationException("Invalid agent package: " + string.Join(" ", problems));
        if (manifest.ContentHash != Hash(manifest with { ContentHash = "", Signature = null }, definition))
            throw new InvalidOperationException("The agent package content hash does not match.");
        if (manifest.Signature is not null && !SkillSignature.VerifyMessage(SignatureMessage(manifest), manifest.Signature, publicKeyPem))
            throw new InvalidOperationException("The agent package signature does not verify.");
        return new(manifest, definition.ToArray());
    }

    /// <summary>The same package with the review signature in its manifest; the hash leaves the signature out.</summary>
    public AgentPackage WithSignature(string signature) => new(Manifest with { Signature = signature }, Definition);

    public static string SignatureMessage(AgentManifest manifest) =>
        $"octoagent-v1:{manifest.Id}@{manifest.Version}:{manifest.ContentHash}";

    public byte[] ToBytes() => SkillPackageReader.ToArchive(Entries(Manifest, Definition));

    public static IReadOnlyList<string> ManifestProblems(AgentManifest manifest)
    {
        var problems = new List<string>();
        if (manifest.Id is null || !GoodId.IsMatch(manifest.Id) || manifest.Id.Contains(".."))
            problems.Add("id: 3 to 64 lowercase letters, digits, - and ., starting with a letter.");
        if (manifest.Version is null || !GoodVersion.IsMatch(manifest.Version) || manifest.Version.Length > 32)
            problems.Add("version: MAJOR.MINOR.PATCH.");
        if (string.IsNullOrWhiteSpace(manifest.Name) || manifest.Name.Length > 80)
            problems.Add("name: 1 to 80 characters.");
        if (string.IsNullOrWhiteSpace(manifest.Author) || manifest.Author.Length > 80)
            problems.Add("author: 1 to 80 characters.");
        if (string.IsNullOrWhiteSpace(manifest.Description) || manifest.Description.Length > 600)
            problems.Add("description: 1 to 600 characters, what the agent watches and when.");
        return problems;
    }

    /// <summary>
    /// The shape of agent.json. Whether each tool exists and only reads is checked by Octopus when the agent is installed
    /// (the same check as standing_agents save), since only Octopus knows its tools.
    /// </summary>
    public static IReadOnlyList<string> Problems(byte[] definition, string name)
    {
        JsonObject agent;
        try
        {
            agent = JsonNode.Parse(Utf8.GetString(definition)) as JsonObject
                ?? throw new InvalidOperationException("agent.json must be a JSON object.");
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException or InvalidOperationException)
        {
            return ["agent.json is not a JSON object: " + ex.Message];
        }
        if (definition.Length > SkillPackageReader.MaxEntryBytes)
            return ["agent.json is over 256 KB."];
        var problems = new List<string>();
        foreach (var (key, _) in agent)
        {
            if (!Keys.Contains(key))
                problems.Add($"agent.json may not have {key}: only {string.Join(", ", Keys)}. Whoever installs it chooses the model, the AI and when it is on.");
        }
        if (Text(agent, "name") != name)
            problems.Add("agent.json's name must be the package's name.");
        if (Text(agent, "request") is not { Length: > 0 and <= 2000 })
            problems.Add("request: the goal in words, 1 to 2000 characters.");
        if (agent["schedule"] is not null and not JsonValue)
            problems.Add("schedule: a cron text such as \"0 7 * * 1-5\".");
        else if (Text(agent, "schedule") is { Length: > 0 } cron && !Cron.IsMatch(cron))
            problems.Add("schedule: five cron fields (minute hour day month weekday).");
        if (agent["afterSync"] is { } sync && sync.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
            problems.Add("afterSync: true or false.");
        if (agent["runsPerDay"] is { } runs &&
            (runs.GetValueKind() != JsonValueKind.Number || !runs.AsValue().TryGetValue<int>(out var perDay) || perDay is < 1 or > MostRunsPerDay))
            problems.Add($"runsPerDay: 1 to {MostRunsPerDay}.");
        if (agent["calls"] is not JsonArray calls || calls.Count is 0 or > MostCalls)
        {
            problems.Add($"calls: 1 to {MostCalls} reads, as [{{tool, input}}].");
            return problems;
        }
        var index = 0;
        foreach (var call in calls)
        {
            index++;
            if (call is not JsonObject one || !GoodTool.IsMatch(Text(one, "tool")))
                problems.Add($"calls[{index}]: a tool name in lowercase letters, digits and _.");
            else if (one["input"] is not null and not JsonObject)
                problems.Add($"calls[{index}].input: a JSON object.");
            else if (one.Any(p => p.Key is not ("tool" or "input")))
                problems.Add($"calls[{index}]: only tool and input.");
        }
        return problems;

        static string Text(JsonObject from, string key) =>
            from[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text.Trim() : "";
    }

    private static string Hash(AgentManifest manifest, byte[] definition) =>
        SkillPackageReader.ContentHash(Entries(manifest, definition));

    private static Dictionary<string, byte[]> Entries(AgentManifest manifest, byte[] definition) => new(StringComparer.Ordinal)
    {
        [ManifestEntry] = JsonSerializer.SerializeToUtf8Bytes(manifest, SkillPackageReader.Json),
        [AgentEntry] = definition,
    };
}
