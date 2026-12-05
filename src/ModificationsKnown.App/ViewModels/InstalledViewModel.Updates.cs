using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ModificationsKnown.App.Services;
using ModificationsKnown.Core.Games;
using ModificationsKnown.Core.Common;
using ModificationsKnown.Core.Diagnostics;
using ModificationsKnown.Core.Mods;
using ModificationsKnown.Core.Network;
using ModificationsKnown.Core.Nexus;
using ModificationsKnown.Core.Settings;
using ModificationsKnown.Infrastructure.Installation;
using ModificationsKnown.Infrastructure.Storage;
using ModificationsKnown.Infrastructure.Windows;

namespace ModificationsKnown.App.ViewModels;

public partial class InstalledViewModel
{
    private sealed record CheckedUpdate(string? LocalId, string? InstalledVersion, string Domain, NexusMatch Match, LatestFile Latest);

    private static bool SameNexusTarget(NexusMatch? left, NexusMatch right) =>
        left?.ModUid == right.ModUid && left?.GameScopedId == right.GameScopedId;

    private int _visibleUpdateCount;

    private void RestoreCheckedUpdate(InstalledModItemViewModel item, bool matchResolved = false)
    {
        var mod = item.Mod;
        if (!_updateCache.TryGetValue(mod.DirectoryPath, out var update)) return;
        if (update.LocalId != mod.Manifest?.LocalId || update.InstalledVersion != mod.UpdateVersion
            || update.Domain != item.NexusDomain
            || ((item.IsNexusMatched || matchResolved) && !SameNexusTarget(item.NexusMatch, update.Match))
            || !VersionText.IsNewer(update.Latest.EffectiveVersion, mod.UpdateVersion))
        {
            _updateCache.Remove(mod.DirectoryPath);
            return;
        }

        if (item.IsNexusMatched)
        {
            item.HasUpdate = true;
            item.LatestVersionLabel = VersionText.Label(update.Latest.EffectiveVersion);
        }
    }

    private void InvalidateUpdate(string packageId)
    {
        _checkRevision++;
        foreach (var item in _allItems.Where(candidate =>
                     string.Equals(candidate.Mod.PackageId, packageId, StringComparison.OrdinalIgnoreCase)))
            ClearUpdate(item);
    }

    private void RefreshUpdateSummary(bool resetMessage = false)
    {
        var count = _allItems.Count(item => item.HasUpdate);
        HasUpdates = count > 0;
        CanOneClickUpdate = _premiumUpdates && HasUpdates;
        if (resetMessage || count != _visibleUpdateCount)
            UpdateSummary = HasUpdates ? $"有 {count} 个可更新。" : string.Empty;
        _visibleUpdateCount = count;
    }

    private void OnModsChanged(IReadOnlyCollection<string> packageNames)
    {
        if (packageNames.Count == 0) return;
        foreach (var packageName in packageNames) InvalidateUpdate(packageName);
        RefreshUpdateSummary();
        _ = RefreshCoreAsync();
    }

    private bool _openNexusWithNxm = true;

    private async Task EnsureNxmReadyAsync()
    {
        _openNexusWithNxm = _nxmRegistrar.GetStatus().RegisteredForCurrentExecutable;
        if (_openNexusWithNxm) return;

        var premium = false;
        try
        {
            var account = await _nexus.GetAccountStatusAsync();
            premium = account.IsPremium;
        }
        catch
        {
            // Unknown tier: let the user choose.
        }

        if (premium) return;

        var go = await _dialogs.PromptNxmAsync();
        if (!go)
        {
            _openNexusWithNxm = false;
            return;
        }

        await NxmRegistrationFlow.RegisterAsync(_dialogs, _nxmRegistrar, _shell);
        _openNexusWithNxm = _nxmRegistrar.GetStatus().RegisteredForCurrentExecutable;
    }

    [RelayCommand]
    private async Task UpdateAsync(InstalledModItemViewModel item)
    {
        if (IsBusy || !item.IsNexusMatched) return;
        if (_shell.Game.Selected is not { } installation) return;
        if (!EnsureGameNotRunning(installation, "更新模组")) return;
        await EnsureNxmReadyAsync();

        IsBusy = true;
        try
        {
            var result = await UpdateItemCoreAsync(installation, item, askConfirmation: true, backup: true);
            if (result)
            {
                InvalidateUpdate(item.Mod.PackageId);
                await RefreshCoreAsync();
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task UpdateAllAsync()
    {
        if (IsBusy) return;
        if (!CanOneClickUpdate)
        {
            _shell.SetStatus("一键更新需要 Nexus Premium 直链；免费账号请逐项更新。", StatusKind.Info);
            return;
        }

        if (_shell.Game.Selected is not { } installation) return;
        if (!EnsureGameNotRunning(installation, "更新模组")) return;
        await EnsureNxmReadyAsync();

        var targets = _allItems.Where(item => item.HasUpdate && item.IsNexusMatched).ToList();
        if (targets.Count == 0)
        {
            _shell.SetStatus("没有可更新的模组，请先检查更新。", StatusKind.Info);
            return;
        }

        var choice = await _dialogs.ConfirmUpdateAsync(
            "一键更新",
            $"将依次更新 {targets.Count} 个模组：\n\n{string.Join(Environment.NewLine, targets.Select(item => "· " + item.Name + " → " + item.UpdateBadgeLabel))}\n\n免费账号若无法获取直链，会在浏览器中打开对应页面并跳过；其余模组继续。",
            showBackupOption: true);
        if (choice is null) return;

        IsBusy = true;
        var succeeded = 0;
        var skipped = 0;
        try
        {
            foreach (var item in targets)
            {
                if (await UpdateItemCoreAsync(installation, item, askConfirmation: false, choice.Backup))
                {
                    succeeded++;
                    InvalidateUpdate(item.Mod.PackageId);
                }
                else
                {
                    skipped++;
                }
            }

            await RefreshCoreAsync();
            _shell.SetStatus(
                $"一键更新完成：成功 {succeeded} 个" + (skipped > 0 ? $"，跳过/失败 {skipped} 个。" : "。"),
                skipped == 0 ? StatusKind.Success : StatusKind.Warning);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task<bool> UpdateItemCoreAsync(
        GameInstallation installation,
        InstalledModItemViewModel item,
        bool askConfirmation,
        bool backup)
    {
        var match = item.NexusMatch;
        if (match is null) return false;

        var domain = _settings.Current.NexusGameDomain;
        var useNxm = _openNexusWithNxm;
        var updateLinks = new InstalledUpdateLinks(_nexus, _logger, _shell.SetStatus, OpenInBrowser);
        LatestFile? latest = null;
        _logger.Info($"[Update] start package={item.Mod.PackageId} installed={item.Mod.UpdateVersion ?? "unknown"} match={match.GameScopedId}/{match.ModUid}");
        try
        {
            latest = item.HasUpdate && _updateCache.TryGetValue(item.Mod.DirectoryPath, out var update)
                ? update.Latest
                : await _updateResolver.ResolveLatestAsync(match);
            if (!_allItems.Contains(item) || !SameNexusTarget(item.NexusMatch, match) || item.NexusDomain != domain) return false;
            if (latest is null)
            {
                _shell.SetStatus($"「{item.Name}」没有可下载的 Nexus 文件。", StatusKind.Warning);
                return false;
            }

            var file = latest.File;
            var version = latest.Version;
            var effectiveVersion = latest.EffectiveVersion;
            _logger.Info($"[Update] candidate file={file.Id} version={effectiveVersion} fileVersionId={version.GameScopedId}");
            if (!VersionText.IsNewer(effectiveVersion, item.Mod.UpdateVersion))
            {
                InvalidateUpdate(item.Mod.PackageId);
                RefreshUpdateSummary();
                if (!HasUpdates) UpdateSummary = "已是最新版本。";
                _shell.SetStatus($"「{item.Name}」已是最新版本。", StatusKind.Info);
                return false;
            }

            var link = await updateLinks.GetOrOpenFilePageAsync(domain, match, latest, item.Name, useNxm);
            if (link is null) return false;

            if (askConfirmation)
            {
                var choice = await _dialogs.ConfirmUpdateAsync(
                    "更新模组",
                    $"「{item.Name}」已安装 {item.Mod.VersionLabel}，将更新到 {VersionText.Label(effectiveVersion)}。\n\n下载后替换旧包；更新失败会尝试回滚。",
                    showBackupOption: true);
                if (choice is null) return false;
                backup = choice.Backup;
            }

            Directory.CreateDirectory(AppPaths.DownloadsDirectory);
            var extension = Path.GetExtension(new Uri(link.Url).AbsolutePath);
            if (string.IsNullOrWhiteSpace(extension) || extension.Length > 8) extension = ".zip";
            var fileName = PathSafety.GetSafeFileName(
                $"{item.Name}-{effectiveVersion}-{DateTime.Now:HHmmss}{extension}");
            var destination = Path.Combine(AppPaths.DownloadsDirectory, fileName);

            _shell.ReportProgress($"正在下载「{item.Name}」{VersionText.Label(effectiveVersion)}…");
            _logger.Info($"[Update] downloading {link.Url} -> {destination}");
            var download = await _downloader.DownloadAsync(link.Url, destination);
            _logger.Info($"[Update] download success={download.Success} message={download.Message}");
            if (!download.Success)
            {
                _shell.SetStatus(download.Message, StatusKind.Error);
                return false;
            }

            var source = PackageSource.Nexus(
                item.Name,
                domain,
                match.GameScopedId,
                match.ModUid,
                file.Id,
                effectiveVersion);
            var result = await _updates.InstallReplacingAsync(
                installation,
                item.Mod,
                destination,
                source,
                backup);
            _logger.Info($"[Update] install success={result.Success} backup={result.BackupPath ?? "none"} message={result.Message}");
            _shell.SetStatus(
                result.Message,
                result.Success
                    ? result.Warning ? StatusKind.Warning : StatusKind.Success
                    : StatusKind.Error);
            return result.Success;
        }
        catch (NexusApiException exception)
        {
            _logger.Warn($"[Update] Nexus API failed status={exception.StatusCode} message={exception.Message}");
            _shell.SetStatus(exception.Message, StatusKind.Error);
            if (exception.StatusCode is 401 or 403)
                await updateLinks.TryOpenFilePageAsync(domain, match, latest, useNxm);
            return false;
        }
        catch (Exception exception)
        {
            _shell.SetStatus($"更新「{item.Name}」失败：{exception.Message}", StatusKind.Error);
            return false;
        }
    }

    private void OpenInBrowser(string url)
    {
        using var process = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        _logger.Info($"[Update] Process.Start returned pid={process?.Id.ToString() ?? "null"}");
    }

    private void ClearUpdate(InstalledModItemViewModel item)
    {
        item.HasUpdate = false;
        item.LatestVersionLabel = string.Empty;
        _updateCache.Remove(item.Mod.DirectoryPath);
    }

    [RelayCommand]
    private async Task CheckUpdatesAsync()
    {
        if (IsBusy || IsCheckingUpdates) return;

        IsCheckingUpdates = true;
        UpdateSummary = "正在检查更新…";
        var revision = _checkRevision;
        var checkedCount = 0;
        var confirmedUpdates = 0;
        var failed = 0;

        try
        {
            var installation = _shell.Game.Selected;
            foreach (var item in _allItems.ToList())
            {
                if (revision != _checkRevision) return;
                if (item.NexusMatch is not { } match || string.IsNullOrWhiteSpace(match.GameScopedId))
                    continue;

                // Loose plugins-root DLLs are separate scanner rows but cannot
                // be safely replaced as a package; don't advertise an update
                // that PackageUpdateService will always refuse.
                if (installation is not null
                    && string.Equals(
                        Path.GetFullPath(item.Mod.DirectoryPath).TrimEnd(Path.DirectorySeparatorChar),
                        Path.GetFullPath(installation.PluginsDirectory).TrimEnd(Path.DirectorySeparatorChar),
                        StringComparison.OrdinalIgnoreCase))
                {
                    ClearUpdate(item);
                    continue;
                }

                var domain = item.NexusDomain;
                try
                {
                    var latest = await _updateResolver.ResolveLatestAsync(match);
                    if (revision != _checkRevision) return;
                    if (!SameNexusTarget(item.NexusMatch, match) || item.NexusDomain != domain) continue;
                    checkedCount++;
                    if (latest is not null
                        && VersionText.IsNewer(latest.EffectiveVersion, item.Mod.UpdateVersion))
                    {
                        item.HasUpdate = true;
                        item.LatestVersionLabel = VersionText.Label(latest.EffectiveVersion);
                        _updateCache[item.Mod.DirectoryPath] = new CheckedUpdate(
                            item.Mod.Manifest?.LocalId, item.Mod.UpdateVersion, domain, match, latest);
                        confirmedUpdates++;
                    }
                    else
                    {
                        ClearUpdate(item);
                    }
                }
                catch
                {
                    if (revision != _checkRevision) return;
                    if (!SameNexusTarget(item.NexusMatch, match) || item.NexusDomain != domain) continue;
                    checkedCount++;
                    failed++;
                }
            }

            var premium = false;
            try
            {
                var account = await _nexus.GetAccountStatusAsync();
                premium = account.IsPremium;
            }
            catch
            {
                // Unknown tier: keep one-click hidden.
            }

            if (revision != _checkRevision) return;
            _premiumUpdates = premium;
            RefreshUpdateSummary();
            var checkStatus = UpdateStatus.ForCheck(checkedCount, confirmedUpdates, failed);
            UpdateSummary = checkStatus.Message;
            _shell.SetStatus(checkStatus.Message, checkStatus.Kind);
        }
        finally
        {
            IsCheckingUpdates = false;
        }
    }
}
