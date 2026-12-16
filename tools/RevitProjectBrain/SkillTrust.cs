using System.Security.Cryptography;
using System.Text;

namespace RevitProjectBrain;

public static class SkillTrust
{
    /// <summary>Public half of the catalog review key (ECDSA P-256). The private half exists only as the
    /// OCTOPUS_SIGNING_KEY secret of the octopus-skills repository and the owner's offline backup.</summary>
    public const string PublicKeyPem = """
        -----BEGIN PUBLIC KEY-----
        MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAElEGfsLRi5wzuorJfQs+5XctznxsP
        Q7awpDTX4goCrmmX1PRY8n5bZ26zbvXR9kVMAY8xYWr/j+JyQcllA6MdBA==
        -----END PUBLIC KEY-----
        """;

    public static bool Verify(string id, string version, string contentHash, string? signature) =>
        VerifyWithKey(id, version, contentHash, signature, PublicKeyPem);

    internal static bool VerifyWithKey(string id, string version, string contentHash, string? signature, string publicKeyPem) =>
        SkillSignature.Verify(id, version, contentHash, signature, publicKeyPem);

    public static bool HashMatches(SkillLibraryItem item) =>
        item.Origin.ContentHash == item.Package.ContentHash &&
        SkillPackageReader.ContentHash(item.Package.Entries) == item.Package.ContentHash;

    public static string Label(SkillLibraryItem item) => LabelWithKey(item, PublicKeyPem);

    internal static string LabelWithKey(SkillLibraryItem item, string publicKeyPem) =>
        !HashMatches(item) ? "Unverified" : VerifyWithKey(item.Manifest.Id, item.Manifest.Version, item.Package.ContentHash, item.Origin.Signature, publicKeyPem) ? "Verified" :
        item.Origin.Source == "local" || item.Origin.Source == "project" && item.Origin.SharedLabel == "Local skill"
            ? "Local skill" : "Unverified";

    public static string Where(SkillLibraryItem item) => item.Origin.Source == "project"
        ? $"Shared in project by {item.Origin.Author ?? "Unknown"} · {item.Origin.SavedAt:yyyy-MM-dd HH:mm}"
        : "This computer";

    public static bool IsReviewed(SkillLibraryItem item) =>
        HashMatches(item) && Verify(item.Manifest.Id, item.Manifest.Version, item.Package.ContentHash, item.Origin.Signature);
}
