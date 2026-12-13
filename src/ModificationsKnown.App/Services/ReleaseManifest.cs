using System.Text.Json;

namespace ModificationsKnown.App.Services;

/// <summary>The stable win-x64 release attachment. Its EXE must live under the same immutable tag.</summary>
internal static class ReleaseManifest
{
    internal const string Feed = GitHubRelease.Pages + "latest/download/latest.json";
    internal const int MaxBytes = 64 * 1024;

    // GitHub resolves /latest/download to a tag, then redirects to a temporary CDN URL.
    // Never persist that URL or include its signed query string in an error message.
    internal static string? CheckRedirect(Uri uri, string? tag, bool signature)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new JsonException();
        if (uri.Host is "release-assets.githubusercontent.com" or "objects.githubusercontent.com" or "github-releases.githubusercontent.com")
            return tag;
        const string prefix = GitHubRelease.Pages + "download/";
        var suffix = signature ? "/latest.json.sig" : "/latest.json";
        var url = uri.AbsoluteUri;
        if (!url.StartsWith(prefix, StringComparison.Ordinal) || !url.EndsWith(suffix, StringComparison.Ordinal)
            || url.Length <= prefix.Length + suffix.Length) throw new JsonException();
        var nextTag = url[prefix.Length..^suffix.Length];
        if (!GitHubRelease.IsValidTag(nextTag) || tag != null && tag != nextTag) throw new JsonException();
        return nextTag;
    }

    internal static GitHubRelease Parse(ReadOnlyMemory<byte> bytes, string? redirectedTag)
    {
        if (bytes.Span.StartsWith("\uFEFF"u8)) bytes = bytes[3..];
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
        var root = document.RootElement;
        RequireObject(root);
        if (!root.TryGetProperty("schemaVersion", out var schema) || !schema.TryGetInt32(out var revision) || revision != 1 ||
            RequiredString(root, "channel") != "stable" || root.TryGetProperty("draft", out var draft) && draft.ValueKind != JsonValueKind.False ||
            root.TryGetProperty("prerelease", out var preview) && preview.ValueKind != JsonValueKind.False)
            throw new JsonException("Expected a stable v1 update manifest.");

        var version = RequiredString(root, "version");
        var tag = RequiredString(root, "tag");
        if (!IsStableVersion(version) || tag != "v" + version || redirectedTag != null && tag != redirectedTag)
            throw new JsonException("Version and release tag disagree.");

        if (!root.TryGetProperty("assets", out var assets)) throw new JsonException();
        RequireObject(assets);
        if (!assets.TryGetProperty("win-x64", out var file)) throw new JsonException();
        RequireObject(file);
        var url = RequiredString(file, "url");
        var digest = RequiredString(file, "sha256");
        if (!file.TryGetProperty("size", out var length) || !length.TryGetInt64(out var size) || size <= 0 ||
            !GitHubRelease.IsSha256(digest) || !IsAssetUrl(url, tag))
            throw new JsonException("Invalid win-x64 asset.");
        return new GitHubRelease(tag, GitHubRelease.Pages + "tag/" + tag, url, digest, size);
    }

    internal static bool IsValidCachedRelease(GitHubRelease release) =>
        release.Tag.StartsWith('v') && IsStableVersion(release.Tag[1..]) &&
        release.Size is > 0 && release.Sha256 is not null && release.AssetUrl is not null &&
        IsAssetUrl(release.AssetUrl, release.Tag);

    private static bool IsStableVersion(string version) =>
        Version.TryParse(version, out var parsed) && parsed.Build >= 0 && parsed.Revision < 0 &&
        parsed.ToString() == version && parsed.Major <= ushort.MaxValue &&
        parsed.Minor <= ushort.MaxValue && parsed.Build <= ushort.MaxValue;

    private static bool IsAssetUrl(string url, string tag)
    {
        var prefix = GitHubRelease.Pages + "download/" + tag + "/";
        if (!url.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var name = url[prefix.Length..];
        return name.Length is > 4 and <= 255 && char.IsAsciiLetterOrDigit(name[0]) &&
               name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
               name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');
    }

    private static void RequireObject(JsonElement node)
    {
        if (node.ValueKind != JsonValueKind.Object) throw new JsonException();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in node.EnumerateObject())
            if (!names.Add(property.Name)) throw new JsonException("Ambiguous manifest field.");
    }

    private static string RequiredString(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()! : throw new JsonException();
}
