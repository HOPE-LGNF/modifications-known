using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModificationsKnown.Core.Updates;

namespace ModificationsKnown.App.Tests;

public sealed class ManifestSignaturesTests
{
    private static readonly byte[] Manifest = "{\"size\":1234}\r\n"u8.ToArray();

    [Fact]
    public void Sign_uses_only_the_four_v1_fields_and_a_P1363_signature_over_the_original_bytes()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publicPem = key.ExportSubjectPublicKeyInfoPem();
        using var imported = ManifestSignatures.ImportPublic(publicPem);
        var expectedId = Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo())).ToLowerInvariant();
        Assert.Equal(expectedId, ManifestSignatures.KeyId(imported));
        var envelope = ManifestSignatures.Sign(key, Manifest);
        Assert.Equal(2048, ManifestSignatures.MaxSignatureBytes);
        Assert.InRange(envelope.Length, 1, ManifestSignatures.MaxSignatureBytes);
        using var document = JsonDocument.Parse(envelope);
        var root = document.RootElement;
        Assert.Equal(4, root.EnumerateObject().Count());
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("ES256", root.GetProperty("algorithm").GetString());
        Assert.Equal(expectedId, root.GetProperty("keyId").GetString());
        var signature = root.GetProperty("signature").GetBytesFromBase64();
        Assert.Equal(64, signature.Length);
        Assert.True(imported.VerifyData(Manifest, signature, HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        Assert.Equal(expectedId, ManifestSignatures.Verify(Manifest, envelope, [publicPem]));
    }

    [Fact]
    public void Rotation_accepts_both_trusted_keys_but_not_a_retired_key_or_a_substituted_signature()
    {
        using var oldKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var newKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var oldPem = oldKey.ExportSubjectPublicKeyInfoPem();
        var newPem = newKey.ExportSubjectPublicKeyInfoPem();
        var oldEnvelope = ManifestSignatures.Sign(oldKey, Manifest);
        var newEnvelope = ManifestSignatures.Sign(newKey, Manifest);
        Assert.Equal(ManifestSignatures.KeyId(oldKey), ManifestSignatures.Verify(Manifest, oldEnvelope, [oldPem, newPem]));
        Assert.Equal(ManifestSignatures.KeyId(newKey), ManifestSignatures.Verify(Manifest, newEnvelope, [oldPem, newPem]));
        Assert.Throws<CryptographicException>(() => ManifestSignatures.Verify(Manifest, oldEnvelope, [newPem]));
        Assert.Throws<CryptographicException>(() => ManifestSignatures.Verify(Manifest, newEnvelope, []));

        var substituted = JsonNode.Parse(oldEnvelope)!;
        substituted["signature"] = JsonNode.Parse(newEnvelope)!["signature"]!.GetValue<string>();
        Assert.Throws<CryptographicException>(() => ManifestSignatures.Verify(Manifest,
            JsonSerializer.SerializeToUtf8Bytes(substituted), [oldPem, newPem]));
    }

    [Theory]
    [InlineData("{\"size\":1235}\r\n")]
    [InlineData("{\"size\":1234}  ")]
    public void Same_length_edits_break_the_signature_even_when_the_json_value_is_unchanged(string edited)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var envelope = ManifestSignatures.Sign(key, Manifest);
        var changed = Encoding.UTF8.GetBytes(edited);
        Assert.Equal(Manifest.Length, changed.Length);
        Assert.Throws<CryptographicException>(() => ManifestSignatures.Verify(changed, envelope,
            [key.ExportSubjectPublicKeyInfoPem()]));
    }

    [Theory]
    [InlineData("version")]
    [InlineData("algorithm")]
    [InlineData("key-case")]
    [InlineData("unknown-field")]
    [InlineData("missing-field")]
    [InlineData("duplicate-field")]
    [InlineData("malformed-json")]
    [InlineData("base64")]
    [InlineData("length")]
    [InlineData("oversize")]
    public void Invalid_envelopes_are_rejected_as_cryptographic_failures(string change)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var valid = Encoding.UTF8.GetString(ManifestSignatures.Sign(key, Manifest));
        var node = JsonNode.Parse(valid)!.AsObject();
        switch (change)
        {
            case "version": node["schemaVersion"] = 2; break;
            case "algorithm": node["algorithm"] = "ES384"; break;
            case "key-case":
                node.Remove("keyId");
                node["KeyId"] = ManifestSignatures.KeyId(key);
                break;
            case "unknown-field": node["publicKey"] = key.ExportSubjectPublicKeyInfoPem(); break;
            case "missing-field": node.Remove("algorithm"); break;
            case "base64": node["signature"] = "!!!"; break;
            case "length": node["signature"] = Convert.ToBase64String(new byte[63]); break;
        }
        var invalid = change switch
        {
            "duplicate-field" => "{\"algorithm\":\"ES256\"," + valid[1..],
            "malformed-json" => valid[..^1],
            "oversize" => valid.PadRight(2049),
            _ => node.ToJsonString()
        };
        Assert.Throws<CryptographicException>(() => ManifestSignatures.Verify(Manifest, Encoding.UTF8.GetBytes(invalid),
            [key.ExportSubjectPublicKeyInfoPem()]));
    }

    [Fact]
    public void Public_key_import_rejects_private_keys_and_other_curves()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        Assert.Throws<CryptographicException>(() => ManifestSignatures.ImportPublic(key.ExportPkcs8PrivateKeyPem()));
        Assert.Throws<CryptographicException>(() => ManifestSignatures.ImportPublic(other.ExportSubjectPublicKeyInfoPem()));
    }
}
