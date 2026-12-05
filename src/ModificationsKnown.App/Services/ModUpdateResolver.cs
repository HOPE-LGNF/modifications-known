using ModificationsKnown.Core.Common;
using ModificationsKnown.Core.Games;
using ModificationsKnown.Core.Mods;
using ModificationsKnown.Core.Nexus;
using ModificationsKnown.Infrastructure.Installation;

namespace ModificationsKnown.App.Services;

public sealed record LatestFile(NexusModFile File, NexusFileVersion Version)
{
    public string EffectiveVersion => NexusVersionText.Resolve(Version, File);
    internal IReadOnlySet<string> FileGroupIds { get; init; } = new HashSet<string>();
    // Scoped to the same remote result/expiry as the batch candidate.
    internal Dictionary<long, string> LegacyUploadVersions { get; } = [];
}

public sealed record InstalledRelease(string? Version, string Evidence, bool Confirmed = true);

/// <summary>Shared update target/version resolution for Discover and Installed.
/// Keeps package identity and "highest file version" rules in one place.</summary>
public sealed class ModUpdateResolver
{
    private readonly INexusModsClient _nexus;
    private readonly ModOperationService _operations;

    public ModUpdateResolver(INexusModsClient nexus, ModOperationService operations)
    {
        _nexus = nexus;
        _operations = operations;
    }

    public async Task<LatestFile?> ResolveLatestAsync(
        NexusMatch match,
        CancellationToken cancellationToken = default,
        string? gameDomain = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var uid = match.ModUid;
        if (string.IsNullOrWhiteSpace(uid) && !string.IsNullOrWhiteSpace(gameDomain))
        {
            var details = await _nexus.GetModAsync(gameDomain, match.GameScopedId, cancellationToken).ConfigureAwait(false);
            uid = details.Summary.Id;
            if (string.IsNullOrWhiteSpace(uid)) throw new NexusApiException("Nexus 返回的模组缺少远端 ID。");
        }
        cancellationToken.ThrowIfCancellationRequested();
        var files = await _nexus.GetFilesAsync(uid, cancellationToken).ConfigureAwait(false);
        if (files.Count == 0) return null;

        var fallbackFile = files.OrderByDescending(file => file.IsActive)
            .ThenByDescending(file => file.LastUploadedAt).First();
        LatestFile? fallback = null;
        LatestFile? best = null;
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var versions = await _nexus.GetFileVersionsAsync(file.Id, cancellationToken).ConfigureAwait(false);
            if (file == fallbackFile && versions.Count > 0)
            {
                var primary = versions.FirstOrDefault(version => version.IsPrimary)
                              ?? versions.OrderByDescending(version => version.UploadedAt).First();
                fallback = new LatestFile(file, primary);
            }
            foreach (var version in versions)
            {
                var candidateVersion = NexusVersionText.Resolve(version, file);
                if (string.IsNullOrWhiteSpace(version.Version) && !candidateVersion.Any(char.IsAsciiDigit)) continue;
                if (best is null
                    || VersionText.IsNewer(candidateVersion, best.EffectiveVersion)
                    || (string.Equals(candidateVersion.Trim(), best.EffectiveVersion.Trim(), StringComparison.OrdinalIgnoreCase)
                        && version.UploadedAt > best.Version.UploadedAt))
                {
                    best = new LatestFile(file, version);
                }
            }
        }

        var latest = best ?? fallback;
        return latest is null ? null : latest with { FileGroupIds = files.Select(file => file.Id).ToHashSet() };
    }

    // Pre-fix NXM manifests used the page version and shared the FileId field with v3 groups.
    // Consult an exact v1 upload only when that ambiguity can suppress an update.
    public async Task<InstalledRelease> ResolveInstalledAsync(InstalledMod mod, string domain, NexusMatch match,
        string candidate, LatestFile? latest = null, CancellationToken token = default)
    {
        var source = mod.Source;
        var recorded = new InstalledRelease(mod.UpdateVersion, source?.Version is null ? "plugin" : "manifest");
        if (source is not { Provider: "nexus" } || source.GameScopedId != match.GameScopedId
            || !string.Equals(source.GameDomain, domain, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrEmpty(source.ModUid) && !string.IsNullOrEmpty(match.ModUid) && source.ModUid != match.ModUid)
            || !long.TryParse(source.FileId, out var legacyId) || legacyId <= 0)
            return recorded;

        if (source.FileIdKind == PackageSource.LegacyUpload)
        {
            if (source.Version is not null) return new(source.Version, "nxm-upload");
            var version = await LookupUploadAsync(domain, match.GameScopedId, legacyId, latest, token);
            return new(version, "legacy-upload", version is not null);
        }
        if (source.FileIdKind is not null || !SameVersion(candidate, source.Version)) return recorded;
        var dllVersions = mod.Plugins.Where(plugin => !string.IsNullOrWhiteSpace(plugin.Guid))
            .Select(plugin => plugin.Version).Where(version => !string.IsNullOrWhiteSpace(version)).ToArray();
        if (dllVersions.Length > 0 && dllVersions.All(version => SameVersion(version, source.Version))) return recorded;

        var groupIds = latest?.FileGroupIds;
        if (groupIds is null)
        {
            var uid = !string.IsNullOrWhiteSpace(match.ModUid) ? match.ModUid
                : (await _nexus.GetModAsync(domain, match.GameScopedId, token)).Summary.Id;
            groupIds = (await _nexus.GetFilesAsync(uid, token)).Select(file => file.Id).ToHashSet();
        }
        if (groupIds.Contains(source.FileId!)) return recorded;

        var upload = await LookupUploadAsync(domain, match.GameScopedId, legacyId, latest, token);
        if (SameVersion(upload, source.Version)) return new(source.Version, "legacy-upload");
        if (upload is not null && PluginConfirms(mod, upload))
            return new(upload, "legacy-upload+plugin");
        return new(null, "unconfirmed-legacy-upload", false);
    }

    public async Task<InstalledRelease> ResolveForReplacementAsync(InstalledMod mod, string? candidate, string domain, NexusMatch match)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return new(mod.UpdateVersion, "manifest");
        try { return await ResolveInstalledAsync(mod, domain, match, candidate); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return new(null, "unconfirmed-legacy-upload", false); }
    }

    private async Task<string?> LookupUploadAsync(string domain, string modId, long legacyId, LatestFile? latest, CancellationToken token)
    {
        if (latest is not null && latest.LegacyUploadVersions.TryGetValue(legacyId, out var cached)) return cached;
        var version = await _nexus.GetLegacyFileVersionAsync(domain, modId, legacyId, token);
        if (latest is not null && version is not null) latest.LegacyUploadVersions[legacyId] = version;
        return version;
    }

    internal static bool PluginConfirms(InstalledMod mod, string? version)
    {
        var plugins = mod.Plugins.Where(plugin => !string.IsNullOrWhiteSpace(plugin.Guid) && !string.IsNullOrWhiteSpace(plugin.Version)).ToArray();
        bool NamesPackage(string? name) => !string.IsNullOrWhiteSpace(name) &&
            (string.Equals(name, mod.PackageId, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(name, mod.Source?.NexusName, StringComparison.OrdinalIgnoreCase));
        var named = plugins.Where(plugin => NamesPackage(plugin.Name) || NamesPackage(plugin.Guid) ||
            NamesPackage(Path.GetFileNameWithoutExtension(plugin.FileName))).ToArray();
        var evidence = named.Length > 0 ? named : plugins;
        return evidence.Length > 0 && evidence.All(plugin => SameVersion(plugin.Version, version));
    }

    internal static bool SameVersion(string? left, string? right) => !string.IsNullOrWhiteSpace(left)
        && !string.IsNullOrWhiteSpace(right) && string.Equals(left.Trim().TrimStart('v', 'V'),
            right.Trim().TrimStart('v', 'V'), StringComparison.OrdinalIgnoreCase);

    public async Task<InstalledMod?> FindTargetAsync(
        GameInstallation installation,
        string nexusName,
        string gameScopedId,
        CancellationToken cancellationToken = default)
    {
        var safeName = PathSafety.GetSafeFileName(nexusName);
        var installed = await _operations.ScanAsync(installation, cancellationToken);
        return installed.FirstOrDefault(mod =>
            string.Equals(mod.Source?.GameScopedId, gameScopedId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(mod.PackageId, safeName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(mod.Name, nexusName, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsPluginsRoot(GameInstallation installation, InstalledMod mod) =>
        string.Equals(
            Path.GetFullPath(mod.DirectoryPath).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(installation.PluginsDirectory).TrimEnd(Path.DirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);
}
