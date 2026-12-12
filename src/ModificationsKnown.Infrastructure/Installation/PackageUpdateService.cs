using ModificationsKnown.Core.Common;
using ModificationsKnown.Core.Diagnostics;
using ModificationsKnown.Core.Games;
using ModificationsKnown.Core.Mods;
using ModificationsKnown.Infrastructure.BepInEx;
using ModificationsKnown.Infrastructure.Storage;

namespace ModificationsKnown.Infrastructure.Installation;

public sealed record PackageUpdateResult(
    bool Success,
    string Message,
    string? BackupPath = null,
    bool Warning = false);

/// <summary>Replaces an installed package with a downloaded archive in a
/// same-volume staging step, optionally copies a backup elsewhere, and restores
/// the old directory if installation fails.</summary>
public sealed class PackageUpdateService
{
    private readonly ModOperationService _operations;
    private readonly IAppLogger? _logger;

    public PackageUpdateService(ModOperationService operations, IAppLogger? logger = null)
    {
        _operations = operations;
        _logger = logger;
    }

    public async Task<PackageUpdateResult> InstallReplacingAsync(
        GameInstallation installation,
        InstalledMod target,
        string archivePath,
        PackageSource source,
        bool keepBackup,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default,
        string? previousReleaseVersion = null)
    {
        var pluginsRoot = Path.GetFullPath(installation.PluginsDirectory)
            .TrimEnd(Path.DirectorySeparatorChar);
        var targetPath = Path.GetFullPath(target.DirectoryPath).TrimEnd(Path.DirectorySeparatorChar);
        if (string.Equals(targetPath, pluginsRoot, StringComparison.OrdinalIgnoreCase))
            return new PackageUpdateResult(false, "散放在 plugins 根目录的 DLL 无法安全更新。");

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(Path.GetDirectoryName(targetPath), pluginsRoot, comparison)
            || !string.Equals(Path.GetFileName(targetPath), target.PackageId, comparison))
            return new PackageUpdateResult(false, "更新目标不是当前游戏的插件包目录。");

        if (!Directory.Exists(targetPath))
            return new PackageUpdateResult(false, "旧版本目录不存在。");

        if (target.IsManaged && (!PackageManifestReader.TryRead(targetPath, out var current, out _)
            || current is null || current.LocalId != target.Manifest!.LocalId))
            return new PackageUpdateResult(false, "更新目标已变化，请刷新后重试。");

        var wasEnabled = target.IsEnabled;
        var staged = targetPath + ".mk-old-" + Guid.NewGuid().ToString("N")[..8];
        var backupPath = keepBackup
            ? Path.Combine(
                AppPaths.RootDirectory,
                "backups",
                DateTime.Now.ToString("yyyyMMdd-HHmmss"),
                Path.GetFileName(targetPath))
            : null;

        string? installedVersion = null;
        var contentChanged = false;
        var versionUpdated = false;
        void PrepareReplacement(string directory, PackageManifest manifest)
        {
            if (!wasEnabled) DisablePackage(directory);
            // Only inspect the replacement. The rollback copy and same-name loose
            // DLLs cannot attest to the version or state of the new package.
            var package = BepInExModManager.ReadPackage(directory);
            if (package?.Manifest is null || package.Manifest.LocalId != manifest.LocalId)
                throw new InvalidDataException("无法确认新安装的模组清单。");
            if (!wasEnabled && package.IsEnabled)
                throw new IOException("无法恢复模组的禁用状态。");
            installedVersion = package.UpdateVersion;
            versionUpdated = VersionText.IsNewer(installedVersion, previousReleaseVersion ?? target.UpdateVersion);
            contentChanged = HasContentChanges(staged, directory);
        }

        try
        {
            // Same volume: this is the rollback copy. A backup elsewhere is a
            // separate copy, so cross-volume backup no longer breaks updates.
            Directory.Move(targetPath, staged);

            if (backupPath is not null)
            {
                try
                {
                    CopyDirectory(staged, backupPath);
                }
                catch (Exception exception)
                {
                    Directory.Move(staged, targetPath);
                    return new PackageUpdateResult(false, $"备份旧版本失败：{exception.Message}");
                }
            }

            var installed = await _operations.InstallArchiveAsync(
                installation,
                archivePath,
                source,
                progress,
                cancellationToken,
                new ArchiveInstallOptions(target.PackageId, AllowAuxiliaryFiles: true)
                {
                    PrepareStagedPackage = PrepareReplacement
                });

            if (!installed.AllSucceeded)
            {
                var restored = TryRestore(staged, targetPath);
                return new PackageUpdateResult(
                    false,
                    restored
                        ? $"{installed.Message} 已恢复旧版本。"
                        : $"{installed.Message} 更新未完成，且旧版本未能自动恢复；暂存目录：{staged}",
                    backupPath);
            }
        }
        catch (Exception exception)
        {
            var restored = TryRestore(staged, targetPath);
            _logger?.Warn($"Update failed: {exception.Message}; restored={restored}");
            return new PackageUpdateResult(
                false,
                restored
                    ? $"更新失败：{exception.Message}（已恢复旧版本）"
                    : $"更新失败：{exception.Message}；旧版本未能自动恢复，暂存目录：{staged}",
                backupPath);
        }

        // At this point the installer has committed both the package and its
        // auxiliary files. No later notification can request a directory-only rollback.
        TryDelete(staged);
        _logger?.Info($"Updated package {target.PackageId}; backup={backupPath ?? "none"}");
        if (!versionUpdated)
        {
            return new PackageUpdateResult(
                true,
                contentChanged
                    ? $"「{target.Name}」文件已替换，但版本记录仍为 {installedVersion ?? "未知"}（目标 {VersionText.Label(source.Version)}）；请确认下载的是最新文件。"
                    : $"「{target.Name}」归档内容与旧版相同，已记录新版本 {VersionText.Label(installedVersion)}；可更新标记将清除。",
                backupPath,
                Warning: true);
        }

        return new PackageUpdateResult(
            true,
            backupPath is null
                ? (contentChanged
                    ? $"已更新「{target.Name}」。"
                    : $"已记录「{target.Name}」新版本 {VersionText.Label(installedVersion)}（归档内容相同）。")
                : (contentChanged
                    ? $"已更新「{target.Name}」；旧版本备份在 {backupPath}。"
                    : $"已记录「{target.Name}」新版本 {VersionText.Label(installedVersion)}（归档内容相同）；旧版本备份在 {backupPath}。"),
            backupPath);
    }

    private static bool TryRestore(string staged, string target)
    {
        // If staging never happened, target is still the live install. Do not
        // delete it just because a rollback was requested.
        if (!Directory.Exists(staged)) return false;

        try
        {
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
            Directory.Move(staged, target);
            return true;
        }
        catch
        {
            // Keep the staged copy and report the failed restore to the caller.
            return false;
        }
    }

    private static bool HasContentChanges(string oldDirectory, string newDirectory)
    {
        static Dictionary<string, string> Snapshot(string root)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                if (relative.StartsWith(".modifications-known/", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (relative.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase))
                    relative = relative[..^".disabled".Length];
                using var stream = File.OpenRead(file);
                result[relative] = Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(stream));
            }

            return result;
        }

        var oldFiles = Snapshot(oldDirectory);
        var newFiles = Snapshot(newDirectory);
        return oldFiles.Count != newFiles.Count
               || oldFiles.Any(pair => !newFiles.TryGetValue(pair.Key, out var hash)
                                       || !string.Equals(hash, pair.Value, StringComparison.Ordinal));
    }

    private static void DisablePackage(string packagePath)
    {
        var files = Directory.EnumerateFiles(packagePath, "*", SearchOption.AllDirectories)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var enabled = files.Where(file => file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var file in enabled)
        {
            if (files.Contains(file + ".disabled") || Directory.Exists(file + ".disabled"))
                throw new InvalidDataException($"归档中的启用与禁用文件冲突：{Path.GetFileName(file)}");
        }
        foreach (var file in enabled) File.Move(file, file + ".disabled");
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch
        {
            // A leftover staging folder is harmless.
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(destination, Path.GetRelativePath(source, file)), overwrite: true);
    }
}
