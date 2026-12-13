using System.Text.Json;

namespace ModificationsKnown.App.Services;

internal sealed record GitHubRelease(string Tag, string Page, string? AssetUrl, string? Sha256, long? Size = null)
{
    internal const string LatestFeed = "https://api.github.com/repos/HOPE-LGNF/modifications-known/releases/latest";
    internal const string Pages = "https://github.com/HOPE-LGNF/modifications-known/releases/";
    internal const string LatestPage = Pages + "latest";

    internal static bool IsValidTag(string? tag) => !string.IsNullOrWhiteSpace(tag) && tag.Length < 256
        && tag.Any(char.IsAsciiDigit) && tag.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+' or '_');

    internal static bool IsSha256(string? digest) => digest is { Length: 64 } && digest.All(Uri.IsHexDigit);

    internal static bool IsAssetForTag(string? url, string tag)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return false;
        const string prefix = Pages + "download/";
        if (!uri.AbsoluteUri.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var relative = uri.AbsoluteUri[prefix.Length..];
        if (!relative.StartsWith(tag + "/", StringComparison.Ordinal)) return false;
        var name = Uri.UnescapeDataString(relative[(tag.Length + 1)..]);
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && name.IndexOfAny(['/', '\\']) < 0;
    }

    internal bool IsValid() => IsValidTag(Tag) && (Page == LatestPage || Page == Pages + "tag/" + Tag)
        && (AssetUrl is null || IsAssetForTag(AssetUrl, Tag)) && (Sha256 is null || IsSha256(Sha256));
}

internal sealed record GitHubReleaseCache(string Feed, GitHubRelease? Release, string? ETag, DateTimeOffset VerifiedAt,
    string? FailureReason, DateTimeOffset? RetryAt, int BackoffStep, bool AllowFallback = false)
{
    internal static GitHubReleaseCache? Read(string? path, string feed)
    {
        if (path is null || !File.Exists(path)) return null;
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > 64 * 1024) return null;
            var entry = JsonSerializer.Deserialize<GitHubReleaseCache>(stream);
            if (entry?.Feed != feed) return null;
            if (entry.Release is not { } release || !release.IsValid() ||
                (feed == ReleaseManifest.Feed && !ReleaseManifest.IsValidCachedRelease(release)))
                return entry with { Release = null, ETag = null };
            return entry;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal void Save(string? path)
    {
        if (path is null) return;
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            using (var stream = File.Create(temp)) JsonSerializer.Serialize(stream, this);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The in-memory result still applies when the cache is read-only or unavailable.
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
