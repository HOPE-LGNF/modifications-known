using ModificationsKnown.Core.Common;
using ModificationsKnown.Core.Games;
using ModificationsKnown.Core.Mods;
using ModificationsKnown.Core.Nexus;
using ModificationsKnown.Infrastructure.Installation;

namespace ModificationsKnown.App.Services;

public sealed record LatestFile(NexusModFile File, NexusFileVersion Version)
{
    public string EffectiveVersion => NexusVersionText.Resolve(Version, File);
}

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
                if (string.IsNullOrWhiteSpace(version.Version)) continue;

                var candidateVersion = NexusVersionText.Resolve(version, file);
                if (best is null
                    || VersionText.IsNewer(candidateVersion, best.EffectiveVersion)
                    || (string.Equals(candidateVersion.Trim(), best.EffectiveVersion.Trim(), StringComparison.OrdinalIgnoreCase)
                        && version.UploadedAt > best.Version.UploadedAt))
                {
                    best = new LatestFile(file, version);
                }
            }
        }

        return best ?? fallback;
    }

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
