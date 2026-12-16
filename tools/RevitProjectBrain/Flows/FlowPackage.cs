using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RevitProjectBrain;

public sealed record FlowManifest(string Id, string Name, string Version, string Author, string ContentHash, string? Signature = null);

/// <summary>A flow definition and its signed identity. Run records and output files are never package entries.</summary>
public sealed class FlowPackage
{
    public const string Extension = ".octoflow";
    private const string ManifestEntry = "manifest.json";
    private const string FlowEntry = "flow.json";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private FlowPackage(FlowManifest manifest, byte[] definition)
    {
        Manifest = manifest;
        Definition = definition;
    }

    public FlowManifest Manifest { get; }
    private byte[] Definition { get; }
    public Flow ReadFlow() => FlowRules.Parse(Utf8.GetString(Definition));
    public string DefinitionText => Utf8.GetString(Definition);
    public string FileName => Manifest.Id + "-" + Manifest.Version + Extension;

    /// <summary>
    /// The same package with the review signature in its manifest, as the marketplace publishes it (octoskill index).
    /// The content hash leaves the signature out, so it does not change; whoever reads the package checks the signature.
    /// </summary>
    public FlowPackage WithSignature(string signature) => new(Manifest with { Signature = signature }, Definition);

    public static FlowPackage Create(Flow flow, string version = "1.0.0", string? author = null)
    {
        var manifest = new FlowManifest(flow.Id, flow.Name, version, author ?? flow.Author ?? "Unknown", "");
        var definition = Utf8.GetBytes(FlowRules.Write(flow));
        return FromDefinition(manifest with { ContentHash = Hash(manifest, definition) }, definition);
    }

    public static FlowPackage Read(Stream stream, string publicKeyPem = SkillTrust.PublicKeyPem)
    {
        var (entries, problems) = SkillPackageReader.ReadArchive(stream);
        if (problems.Count != 0)
            throw new InvalidOperationException(string.Join(" ", problems));
        if (entries.Count != 2 || !entries.TryGetValue(ManifestEntry, out var manifestBytes) ||
            !entries.TryGetValue(FlowEntry, out var definition))
            throw new InvalidOperationException("A flow package contains only manifest.json and flow.json.");
        FlowManifest manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<FlowManifest>(Utf8.GetString(manifestBytes), SkillPackageReader.Json)
                ?? throw new InvalidOperationException("The flow manifest is empty.");
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException)
        {
            throw new InvalidOperationException("The flow manifest is invalid: " + ex.Message, ex);
        }
        return FromDefinition(manifest, definition, publicKeyPem);
    }

    public static FlowPackage FromDefinition(FlowManifest manifest, byte[] definition, string publicKeyPem = SkillTrust.PublicKeyPem)
    {
        if (!FlowRules.GoodId(manifest.Id) || string.IsNullOrWhiteSpace(manifest.Name) || manifest.Name.Length > 120 ||
            string.IsNullOrWhiteSpace(manifest.Author) || manifest.Author.Length > 80 ||
            !Regex.IsMatch(manifest.Version ?? "", @"^[0-9]+\.[0-9]+\.[0-9]+$") || manifest.Version!.Length > 32)
            throw new InvalidOperationException("The flow manifest needs a valid id, name, version and author.");
        if (definition.Length > SkillPackageReader.MaxEntryBytes)
            throw new InvalidOperationException("The flow definition exceeds 256 KB.");
        Flow flow;
        try
        {
            flow = FlowRules.Parse(Utf8.GetString(definition));
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidOperationException("The flow definition is not UTF-8.", ex);
        }
        if (FlowRules.Problems(flow) is { Count: > 0 } problems)
            throw new InvalidOperationException("Invalid flow: " + string.Join(" ", problems));
        if (manifest.Id != flow.Id || manifest.Name != flow.Name)
            throw new InvalidOperationException("The flow identity does not match its manifest.");
        if (manifest.ContentHash != Hash(manifest, definition))
            throw new InvalidOperationException("The flow package content hash does not match.");
        if (manifest.Signature is not null && !SkillSignature.VerifyMessage(SignatureMessage(manifest), manifest.Signature, publicKeyPem))
            throw new InvalidOperationException("The flow package signature does not verify.");
        return new(manifest, definition.ToArray());
    }

    public static string SignatureMessage(FlowManifest manifest) =>
        $"octoflow-v1:{manifest.Id}@{manifest.Version}:{manifest.ContentHash}";

    private static string Hash(FlowManifest manifest, byte[] definition) =>
        SkillPackageReader.ContentHash(Entries(manifest with { ContentHash = "", Signature = null }, definition));

    private static Dictionary<string, byte[]> Entries(FlowManifest manifest, byte[] definition) => new(StringComparer.Ordinal)
    {
        [ManifestEntry] = JsonSerializer.SerializeToUtf8Bytes(manifest, SkillPackageReader.Json),
        [FlowEntry] = definition,
    };

    public byte[] ToBytes() => SkillPackageReader.ToArchive(Entries(Manifest, Definition));
}
