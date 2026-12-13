using System.Security.Cryptography;
using System.Text.Json;

namespace ModificationsKnown.Core.Updates;

/// <summary>Detached ES256 signatures over the original, unmodified manifest bytes.</summary>
public static class ManifestSignatures
{
    public const int MaxSignatureBytes = 2048;
    private const string P256 = "1.2.840.10045.3.1.7";
    private const DSASignatureFormat Format = DSASignatureFormat.IeeeP1363FixedFieldConcatenation;

    public static string KeyId(ECDsa key)
    {
        if (key.KeySize != 256 || key.ExportParameters(false).Curve.Oid.Value != P256)
            throw new CryptographicException("Expected a named NIST P-256 key.");
        return Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo())).ToLowerInvariant();
    }

    public static ECDsa ImportPublic(string pem)
    {
        var text = pem.AsSpan().Trim();
        if (!PemEncoding.TryFind(text, out var part) || !text[part.Label].SequenceEqual("PUBLIC KEY") ||
            text[part.Location].Length != text.Length)
            throw new CryptographicException("Expected one SPKI public key.");
        var key = ECDsa.Create();
        try
        {
            key.ImportFromPem(text);
            _ = KeyId(key);
            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    public static byte[] Sign(ECDsa key, ReadOnlySpan<byte> manifest)
    {
        var keyId = KeyId(key);
        var signature = key.SignData(manifest, HashAlgorithmName.SHA256, Format);
        return JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, algorithm = "ES256", keyId, signature });
    }

    public static string Verify(ReadOnlyMemory<byte> manifest, ReadOnlyMemory<byte> envelope, IEnumerable<string> trustedPublicPems)
    {
        if (manifest.IsEmpty || envelope.IsEmpty || envelope.Length > MaxSignatureBytes)
            throw new CryptographicException("Missing or oversized signature data.");
        try
        {
            using var document = JsonDocument.Parse(envelope, new JsonDocumentOptions { MaxDepth = 2 });
            var root = document.RootElement;
            // Require four distinct, case-sensitive fields. No remote public key or algorithm negotiation.
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 4 ||
                !root.TryGetProperty("schemaVersion", out var version) || version.GetInt32() != 1 ||
                !root.TryGetProperty("algorithm", out var algorithm) || algorithm.GetString() != "ES256" ||
                !root.TryGetProperty("keyId", out var id) || id.GetString() is not { Length: 64 } keyId ||
                !root.TryGetProperty("signature", out var field) || !field.TryGetBytesFromBase64(out var signature) ||
                signature.Length != 64)
                throw new CryptographicException("Invalid ES256 signature envelope.");

            foreach (var pem in trustedPublicPems)
            {
                using var key = ImportPublic(pem);
                if (KeyId(key) != keyId) continue;
                if (key.VerifyData(manifest.Span, signature, HashAlgorithmName.SHA256, Format)) return keyId;
                throw new CryptographicException("Manifest signature mismatch.");
            }
            throw new CryptographicException("Untrusted update key.");
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException or FormatException)
        {
            throw new CryptographicException("Invalid signature or public key.", error);
        }
    }
}
