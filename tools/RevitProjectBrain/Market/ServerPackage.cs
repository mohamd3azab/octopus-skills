using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RevitProjectBrain;

public sealed record ServerManifest(string Id, string Name, string Version, string Author, string Description, string ContentHash,
    string? Signature = null);

/// <summary>
/// An outside MCP server as the marketplace carries it (docs/MARKETPLACE.md): <c>manifest.json</c> and <c>server.json</c>,
/// the description of the server: the published package with its exact version or the web address, the names of its keys,
/// and its tools as they were when it was proposed. Never the program itself, so the signature says "Octopus read this
/// description", not "this program is safe". Plain code: Octopus, the octoskill CLI and the checks share it.
/// </summary>
public sealed class ServerPackage
{
    public const string Extension = ".octoserver";
    public const int MostTools = 300;
    private const string ManifestEntry = "manifest.json";
    private const string ServerEntry = "server.json";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Regex GoodVersion = new(@"^[0-9]+\.[0-9]+\.[0-9]+\z", RegexOptions.CultureInvariant);
    private static readonly Regex GoodTool = new(@"^[A-Za-z0-9_][A-Za-z0-9_./-]{0,127}\z", RegexOptions.CultureInvariant);
    private static readonly Regex GoodPrint = new(@"^[0-9a-f]{64}\z", RegexOptions.CultureInvariant);

    private ServerPackage(ServerManifest manifest, byte[] definition)
    {
        Manifest = manifest;
        Definition = definition;
    }

    public ServerManifest Manifest { get; }
    private byte[] Definition { get; }
    public string DefinitionText => Utf8.GetString(Definition);
    public string FileName => Manifest.Id + "-" + Manifest.Version + Extension;

    /// <summary>The server as Octopus connects it.</summary>
    public OutsideServer Server() => ServerOf(Manifest, JsonNode.Parse(DefinitionText)!.AsObject());

    /// <summary>Its tools when it was proposed; null when the description names none.</summary>
    public IReadOnlyList<OutsideTool>? Tools() => ToolsOf(JsonNode.Parse(DefinitionText)!.AsObject());

    public static bool IsVersion(string? version) => version is { Length: <= 32 } && GoodVersion.IsMatch(version);

    private static OutsideServer ServerOf(ServerManifest manifest, JsonObject definition)
    {
        var server = definition.DeepClone().AsObject();
        server.Remove("tools");
        return OutsideServerRules.FromJson(manifest.Id, server) with { Description = manifest.Description };
    }

    private static IReadOnlyList<OutsideTool>? ToolsOf(JsonObject definition)
    {
        if (definition["tools"] is not JsonArray list || list.Count == 0)
            return null;
        return list.OfType<JsonObject>().Select(t => new OutsideTool
        {
            Name = Text(t, "name"),
            Description = OutsideServerRules.Clean(Text(t, "description"), OutsideTool.LongestDescription),
            ReadOnly = t["readOnly"] is JsonValue flag && flag.TryGetValue<bool>(out var reads) && reads,
            Print = Text(t, "print"),
        }).ToArray();
    }

    /// <summary>The one file a contributor writes: the server with its author and tools (servers/&lt;id&gt;/&lt;version&gt;/server.json).</summary>
    public static JsonObject Contribution(OutsideServer server, string author, IReadOnlyList<OutsideTool> tools)
    {
        var file = OutsideServerRules.ToJson(server);
        file["author"] = author;
        file["tools"] = new JsonArray(tools.Select(t => (JsonNode)new JsonObject
        {
            ["name"] = t.Name,
            ["description"] = t.Description,
            ["readOnly"] = t.ReadOnly,
            ["print"] = t.Print,
        }).ToArray());
        return file;
    }

    public static ServerPackage FromContribution(string id, string version, JsonObject contribution)
    {
        var definition = contribution.DeepClone().AsObject();
        var author = Text(definition, "author").Trim();
        var description = Text(definition, "description").Trim();
        definition.Remove("author");
        definition.Remove("description");
        var manifest = new ServerManifest(id, Text(definition, "name").Trim(), version, author, description, "");
        var bytes = Utf8.GetBytes(definition.ToJsonString(SkillPackageReader.Json));
        var problems = Problems(manifest, bytes);
        if (problems.Count > 0)
            throw new InvalidOperationException("The server cannot be packed: " + string.Join(" ", problems));
        return new(manifest with { ContentHash = Hash(manifest, bytes) }, bytes);
    }

    public static ServerPackage Read(byte[] bytes, string publicKeyPem)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        var (entries, problems) = SkillPackageReader.ReadArchive(stream);
        if (problems.Count != 0)
            throw new InvalidOperationException(string.Join(" ", problems));
        if (entries.Count != 2 || !entries.TryGetValue(ManifestEntry, out var manifestBytes) || !entries.TryGetValue(ServerEntry, out var definition))
            throw new InvalidOperationException("A server package contains only manifest.json and server.json.");
        ServerManifest manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<ServerManifest>(Utf8.GetString(manifestBytes), SkillPackageReader.Json)
                ?? throw new InvalidOperationException("The server manifest is empty.");
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException)
        {
            throw new InvalidOperationException("The server manifest is invalid: " + ex.Message, ex);
        }
        var wrong = Problems(manifest, definition);
        if (wrong.Count > 0)
            throw new InvalidOperationException("Invalid server package: " + string.Join(" ", wrong));
        if (manifest.ContentHash != Hash(manifest, definition))
            throw new InvalidOperationException("The server package content hash does not match.");
        if (manifest.Signature is not null && !SkillSignature.VerifyMessage(SignatureMessage(manifest), manifest.Signature, publicKeyPem))
            throw new InvalidOperationException("The server package signature does not verify.");
        return new(manifest, definition);
    }

    /// <summary>The same package with the review signature in its manifest; the hash leaves the signature out.</summary>
    public ServerPackage WithSignature(string signature) => new(Manifest with { Signature = signature }, Definition);

    public static string SignatureMessage(ServerManifest manifest) => $"octoserver-v1:{manifest.Id}@{manifest.Version}:{manifest.ContentHash}";

    public byte[] ToBytes() => SkillPackageReader.ToArchive(Entries(Manifest, Definition));

    /// <summary>What is wrong with a package: its identity, the server's own rules for the marketplace, and its tools' rows.</summary>
    private static IReadOnlyList<string> Problems(ServerManifest manifest, byte[] definition)
    {
        var problems = new List<string>();
        if (!IsVersion(manifest.Version))
            problems.Add("version: MAJOR.MINOR.PATCH.");
        if (string.IsNullOrWhiteSpace(manifest.Author) || manifest.Author.Length > 80)
            problems.Add("author: 1 to 80 characters.");
        if (string.IsNullOrWhiteSpace(manifest.Description))
            problems.Add("description: what the server does, 1 to 600 characters.");
        if (definition.Length > SkillPackageReader.MaxEntryBytes)
            return [.. problems, "server.json is over 256 KB."];
        try
        {
            var json = JsonNode.Parse(Utf8.GetString(definition)) as JsonObject ?? throw new InvalidOperationException("server.json must be a JSON object.");
            var server = ServerOf(manifest with { Description = manifest.Description ?? "" }, json);
            if (server.Name != manifest.Name)
                problems.Add("server.json's name must be the package's name.");
            problems.AddRange(OutsideServerRules.MarketProblems(server).Where(p => !problems.Contains(p) && manifest.Description?.Length > 0));
            problems.AddRange(ToolProblems(json["tools"]));
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException or InvalidOperationException)
        {
            problems.Add("server.json: " + ex.Message);
        }
        return problems;
    }

    private static IEnumerable<string> ToolProblems(JsonNode? node)
    {
        if (node is null)
            yield break;
        if (node is not JsonArray list || list.Count > MostTools)
        {
            yield return $"tools: a list of at most {MostTools}.";
            yield break;
        }
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in list)
        {
            var name = item is JsonObject row ? Text(row, "name") : "";
            if (item is not JsonObject tool || !GoodTool.IsMatch(name) || !names.Add(name))
                yield return $"tools: \"{OutsideServerRules.Clean(name, 40)}\" is not a tool's name, or is there twice.";
            else if (tool.Any(p => p.Key is not ("name" or "description" or "readOnly" or "print")) || Text(tool, "print") is { Length: > 0 } print && !GoodPrint.IsMatch(print))
                yield return $"tools: {name} has only name, description, readOnly and print, as Octopus prepared them.";
        }
    }

    private static string Text(JsonObject from, string key) =>
        from[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    private static string Hash(ServerManifest manifest, byte[] definition) =>
        SkillPackageReader.ContentHash(Entries(manifest with { ContentHash = "", Signature = null }, definition));

    private static Dictionary<string, byte[]> Entries(ServerManifest manifest, byte[] definition) => new(StringComparer.Ordinal)
    {
        [ManifestEntry] = JsonSerializer.SerializeToUtf8Bytes(manifest, SkillPackageReader.Json),
        [ServerEntry] = definition,
    };
}
