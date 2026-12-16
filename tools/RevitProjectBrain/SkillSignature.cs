using System.Security.Cryptography;
using System.Text;

namespace RevitProjectBrain;

/// <summary>
/// Checks a skill package's review signature: ECDSA P-256 over "octoskill-v1:id@version:contentHash", IEEE P1363
/// layout. Plain code shared by the add-in (SkillTrust) and octoskill, on .NET 8 and on .NET Framework 4.8.
/// </summary>
public static class SkillSignature
{
    public static bool Verify(string id, string version, string contentHash, string? signature, string publicKeyPem)
        => VerifyMessage($"octoskill-v1:{id}@{version}:{contentHash}", signature, publicKeyPem);

    internal static bool VerifyMessage(string message, string? signature, string publicKeyPem)
    {
        if (string.IsNullOrWhiteSpace(publicKeyPem) || string.IsNullOrWhiteSpace(signature)) return false;
        try
        {
#if NETFRAMEWORK
            // .NET Framework reads neither PEM nor SubjectPublicKeyInfo: accept exactly a P-256 key in that layout.
            var lines = publicKeyPem.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
            if (lines.Length < 3 || lines[0] != "-----BEGIN PUBLIC KEY-----" || lines[lines.Length - 1] != "-----END PUBLIC KEY-----") return false;
            var info = Convert.FromBase64String(string.Concat(lines.Skip(1).Take(lines.Length - 2)));
            byte[] prefix = [0x30, 0x59, 0x30, 0x13, 0x06, 0x07, 0x2A, 0x86, 0x48, 0xCE, 0x3D, 0x02, 0x01, 0x06, 0x08, 0x2A, 0x86, 0x48, 0xCE, 0x3D, 0x03, 0x01, 0x07, 0x03, 0x42, 0x00, 0x04];
            if (info.Length != prefix.Length + 64 || !info.Take(prefix.Length).SequenceEqual(prefix)) return false;
            using var key = ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = info.Skip(prefix.Length).Take(32).ToArray(), Y = info.Skip(prefix.Length + 32).ToArray() },
            });
            var decoded = Convert.FromBase64String(signature);
            // .NET Framework signs and verifies in the IEEE P1363 layout (r then s, 32 bytes each), as below.
            return decoded.Length == 64 && key.VerifyData(Encoding.UTF8.GetBytes(message),
                decoded, HashAlgorithmName.SHA256);
#else
            var fields = PemEncoding.Find(publicKeyPem);
            if (!publicKeyPem.AsSpan()[fields.Label].SequenceEqual("PUBLIC KEY")) return false;
            using var key = ECDsa.Create();
            var bytes = Convert.FromBase64String(publicKeyPem[fields.Base64Data]);
            key.ImportSubjectPublicKeyInfo(bytes, out var read);
            if (read != bytes.Length || key.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7") return false;
            var decoded = Convert.FromBase64String(signature);
            return decoded.Length == 64 && key.VerifyData(Encoding.UTF8.GetBytes(message),
                decoded, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
#endif
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException or FormatException) { return false; }
    }
}
