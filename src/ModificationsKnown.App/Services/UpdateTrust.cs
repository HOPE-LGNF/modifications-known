using ModificationsKnown.Core.Updates;
using System.Security.Cryptography;

namespace ModificationsKnown.App.Services;

// Trust is fixed at build time. No update response or user-writable file can add another key.
internal static class UpdateTrust
{
    internal static IEnumerable<string> EmbeddedKeys()
    {
        const string prefix = "MK.UpdateKeys.";
        var assembly = typeof(UpdateTrust).Assembly;
        foreach (var resource in assembly.GetManifestResourceNames().Where(n => n.StartsWith(prefix, StringComparison.Ordinal)))
        {
            using var stream = assembly.GetManifestResourceStream(resource);
            if (stream == null || stream.Length > 1024) continue;
            using var reader = new StreamReader(stream);
            var pem = reader.ReadToEnd();
            try
            {
                using var key = ManifestSignatures.ImportPublic(pem);
                if (resource != prefix + ManifestSignatures.KeyId(key) + ".public.pem") continue;
            }
            catch (Exception ex) when (ex is CryptographicException or ArgumentException) { continue; }
            yield return pem;
        }
    }
}
