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
    private sealed record CheckedUpdate(string? LocalId, PackageSource? Source, string? PluginVersion,
        InstalledRelease Installed, string Domain, NexusMatch Match, LatestFile Latest);

    private static bool InstalledEvidenceMatches(InstalledMod mod, CheckedUpdate cached) =>
        cached.Source == mod.Source && cached.PluginVersion == mod.Version &&
        (cached.Installed.Evidence != "legacy-upload+plugin" || ModUpdateResolver.PluginConfirms(mod, cached.Installed.Version));

    private static bool SameNexusTarget(NexusMatch? left, NexusMatch right) =>
        left?.ModUid == right.ModUid && left?.GameScopedId == right.GameScopedId;

    private int _visibleUpdateCount;
    private (string Key, string Domain) _nexusSettings;

    private void OnNexusSettingsChanged()
    {
        var current = _settings.Current;
        var accountChanged = _nexusSettings.Key != current.NexusApiKey;
        var domainChanged = !string.Equals(_nexusSettings.Domain, current.NexusGameDomain, StringComparison.OrdinalIgnoreCase);
        if (!accountChanged && !domainChanged) return;
        _nexusSettings = (current.NexusApiKey, current.NexusGameDomain);
        CancelUpdateCheck();
        if (accountChanged)
        {
            _lastAccount = null;
            _premiumUpdates = false;
        }
        if (domainChanged)
        {
            // The next activation resolves automatic matches under the new domain.
            // Explicit source domains remain authoritative for installed packages.
            foreach (var item in _allItems.Where(item => item.Mod.Source?.GameDomain is null))
                ClearUpdate(item);
        }
        RefreshUpdateSummary(resetMessage: true);
    }

    private void RestoreCheckedUpdate(InstalledModItemViewModel item, bool matchResolved = false)
    {
        var mod = item.Mod;
        if (!_updateCache.TryGetValue(mod.DirectoryPath, out var update)) return;
        if (update.LocalId != mod.Manifest?.LocalId || !InstalledEvidenceMatches(mod, update)
            || update.Domain != item.NexusDomain
            || ((item.IsNexusMatched || matchResolved) && !SameNexusTarget(item.NexusMatch, update.Match))
            || !VersionText.IsNewer(update.Latest.EffectiveVersion, update.Installed.Version))
        {
            ClearUpdate(item);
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
        CancelUpdateCheck();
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

    private void OnModsChanged(GameInstallation? installation, IReadOnlyCollection<string> packageNames)
    {
        if (installation is null || !ReferenceEquals(_shell.Game.Selected, installation) || packageNames.Count == 0) return;
        foreach (var packageName in packageNames) InvalidateUpdate(packageName);
        RefreshUpdateSummary(resetMessage: IsCheckingUpdates);
        _ = RefreshIfActiveAsync();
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
        if (!ReferenceEquals(installation, _shell.Game.Selected) || IsBusy) return;

        IsBusy = true;
        try
        {
            var result = await UpdateItemCoreAsync(installation, item, askConfirmation: true, backup: true);
            if (result is null || !ReferenceEquals(installation, _shell.Game.Selected)) return;
            if (result.Success) InvalidateUpdate(item.Mod.PackageId);
            await RefreshCoreAsync();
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
        if (!ReferenceEquals(installation, _shell.Game.Selected) || IsBusy) return;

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
        if (choice is null || !ReferenceEquals(installation, _shell.Game.Selected) || IsBusy) return;

        IsBusy = true;
        var succeeded = 0;
        var skipped = 0;
        var attempted = false;
        try
        {
            foreach (var item in targets)
            {
                var result = await UpdateItemCoreAsync(installation, item, askConfirmation: false, choice.Backup);
                if (!ReferenceEquals(installation, _shell.Game.Selected)) return;
                attempted |= result is not null;
                if (result is { Success: true })
                {
                    succeeded++;
                    InvalidateUpdate(item.Mod.PackageId);
                }
                else
                {
                    skipped++;
                }
            }

            if (attempted) await RefreshCoreAsync();
            _shell.SetStatus(
                $"一键更新完成：成功 {succeeded} 个" + (skipped > 0 ? $"，跳过/失败 {skipped} 个。" : "。"),
                skipped == 0 ? StatusKind.Success : StatusKind.Warning);
        }
        finally
        {
            IsBusy = false;
        }
    }

    // Null means no installation was attempted. Even a failed replacement may
    // have touched files, so it participates in the final reconciliation scan.
    private async Task<PackageUpdateResult?> UpdateItemCoreAsync(
        GameInstallation installation,
        InstalledModItemViewModel item,
        bool askConfirmation,
        bool backup)
    {
        var match = item.NexusMatch;
        if (match is null) return null;

        var domain = item.NexusDomain;
        bool TargetIsCurrent()
        {
            if (ReferenceEquals(installation, _shell.Game.Selected) && _allItems.Contains(item)
                && SameNexusTarget(item.NexusMatch, match) && item.NexusDomain == domain) return true;
            _shell.SetStatus($"「{item.Name}」更新目标已变化，请刷新后重试。", StatusKind.Warning);
            return false;
        }

        var useNxm = _openNexusWithNxm;
        var updateLinks = new InstalledUpdateLinks(_nexus, _logger, _shell.SetStatus, OpenInBrowser);
        LatestFile? latest = null;
        _logger.Info($"[Update] start package={item.Mod.PackageId} installed={item.Mod.UpdateVersion ?? "unknown"} match={match.GameScopedId}/{match.ModUid}");
        try
        {
            latest = item.HasUpdate && _updateCache.TryGetValue(item.Mod.DirectoryPath, out var update)
                ? update.Latest
                : await _updateResolver.ResolveLatestAsync(match, gameDomain: domain);
            if (!TargetIsCurrent()) return null;
            if (latest is null)
            {
                _shell.SetStatus($"「{item.Name}」没有可下载的 Nexus 文件。", StatusKind.Warning);
                return null;
            }

            var file = latest.File;
            var version = latest.Version;
            var effectiveVersion = latest.EffectiveVersion;
            _logger.Info($"[Update] candidate file={file.Id} version={effectiveVersion} fileVersionId={version.GameScopedId}");
            var installed = await _updateResolver.ResolveInstalledAsync(item.Mod, domain, match, effectiveVersion, latest);
            if (!TargetIsCurrent()) return null;
            if (!installed.Confirmed)
            {
                _shell.SetStatus("无法确认已安装的 Nexus 文件版本，请稍后重试。", StatusKind.Warning);
                return null;
            }
            if (!VersionText.IsNewer(effectiveVersion, installed.Version))
            {
                InvalidateUpdate(item.Mod.PackageId);
                RefreshUpdateSummary();
                if (!HasUpdates) UpdateSummary = "已是最新版本。";
                _shell.SetStatus($"「{item.Name}」已是最新版本。", StatusKind.Info);
                return null;
            }

            var link = await updateLinks.GetOrOpenFilePageAsync(domain, match, latest, item.Name, useNxm);
            if (link is null) return null;

            if (askConfirmation)
            {
                var choice = await _dialogs.ConfirmUpdateAsync(
                    "更新模组",
                    $"「{item.Name}」已安装 {item.Mod.VersionLabel}，将更新到 {VersionText.Label(effectiveVersion)}。\n\n下载后替换旧包；更新失败会尝试回滚。",
                    showBackupOption: true);
                if (choice is null) return null;
                backup = choice.Backup;
            }

            Directory.CreateDirectory(_downloadsDirectory);
            var extension = Path.GetExtension(new Uri(link.Url).AbsolutePath);
            if (string.IsNullOrWhiteSpace(extension) || extension.Length > 8) extension = ".zip";
            var fileName = PathSafety.GetSafeFileName(
                $"{item.Name}-{effectiveVersion}-{DateTime.Now:HHmmss}{extension}");
            var destination = Path.Combine(_downloadsDirectory, fileName);

            _shell.ReportProgress($"正在下载「{item.Name}」{VersionText.Label(effectiveVersion)}…");
            _logger.Info($"[Update] downloading from {new Uri(link.Url).Host} -> {destination}");
            var download = await _downloader.DownloadAsync(link.Url, destination);
            _logger.Info($"[Update] download success={download.Success} message={download.Message}");
            if (!download.Success)
            {
                _shell.SetStatus(download.Message, StatusKind.Error);
                return null;
            }

            if (!TargetIsCurrent()) return null;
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
                backup, previousReleaseVersion: installed.Version);
            if (result.Success)
                await _sources.RecordAsync([InstalledSource.FromNexus(installation.GameDirectory, item.Mod.PackageId, source)]);
            _logger.Info($"[Update] install success={result.Success} backup={result.BackupPath ?? "none"} message={result.Message}");
            _shell.SetStatus(
                result.Message,
                result.Success
                    ? result.Warning ? StatusKind.Warning : StatusKind.Success
                    : StatusKind.Error);
            return result;
        }
        catch (NexusApiException exception)
        {
            _logger.Warn($"[Update] Nexus API failed status={exception.StatusCode} message={exception.Message}");
            _shell.SetStatus(exception.Message, StatusKind.Error);
            if (exception.StatusCode is 401 or 403)
                await updateLinks.TryOpenFilePageAsync(domain, match, latest, useNxm);
            return null;
        }
        catch (Exception exception)
        {
            _shell.SetStatus($"更新「{item.Name}」失败：{exception.Message}", StatusKind.Error);
            return null;
        }
    }

    private void OpenInBrowser(string url)
    {
        using var process = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        _logger.Info($"[Update] Process.Start returned pid={process?.Id.ToString() ?? "null"}");
    }

    private void LogComparison(InstalledMod mod, NexusUpdateTarget target, LatestFile? latest, InstalledRelease? installed, bool newer)
    {
        // Whitelist public numeric identifiers and numeric versions; never print raw metadata, paths, or URLs.
        static string Number(string? text) => text is { Length: > 0 and <= 32 } && text.All(char.IsAsciiDigit) ? text : "?";
        static string Version(string? text) => text is { Length: > 0 and <= 32 } && text.TrimStart('v', 'V').All(c => char.IsAsciiDigit(c) || c == '.') ? text : "?";
        var dlls = string.Join(',', mod.Plugins.Select(plugin => Version(plugin.Version)).Distinct().Take(8));
        var decision = latest is null ? "no-file" : installed is not { Confirmed: true } ? "unconfirmed" : newer ? "update" : "current";
        _logger.Debug($"[UpdateCheck] mod={Number(target.GameScopedId)} uid={Number(target.ModUid)} installedFile={Number(mod.Source?.FileId)} " +
            $"source={Version(mod.Source?.Version)} dll={dlls} installed={Version(installed?.Version)} evidence={installed?.Evidence ?? "none"} " +
            $"candidateFile={Number(latest?.File.Id)} candidate={Version(latest?.EffectiveVersion)} decision={decision}");
    }

    private void ClearUpdate(InstalledModItemViewModel item)
    {
        item.HasUpdate = false;
        item.LatestVersionLabel = string.Empty;
        _updateCache.Remove(item.Mod.DirectoryPath);
    }

    private void CancelUpdateCheck()
    {
        _checkRevision++;
        if (IsCheckingUpdates) CheckUpdatesCommand.Cancel();
    }

    [RelayCommand]
    private async Task CheckUpdatesAsync(CancellationToken token)
    {
        if (IsBusy || IsCheckingUpdates) return;
        IsCheckingUpdates = true;
        var previousSummary = UpdateSummary;
        UpdateSummary = "正在检查更新…";
        var revision = _checkRevision;
        try
        {
            var installation = _shell.Game.Selected;
            var rows = new List<(InstalledModItemViewModel Item, NexusMatch Match, NexusUpdateTarget Target)>();
            foreach (var item in _allItems)
            {
                if (installation is not null && ModUpdateResolver.IsPluginsRoot(installation, item.Mod))
                {
                    ClearUpdate(item);
                    continue;
                }
                if (item.NexusMatch is { } match && !string.IsNullOrWhiteSpace(match.GameScopedId))
                    rows.Add((item, match, new(item.NexusDomain, match.GameScopedId, match.ModUid)));
            }

            var result = await _updateBatch.CheckAsync(rows.Select(row => row.Target).ToList(), token);
            var retryAt = result.RetryAt;
            var key = _settings.Current.NexusApiKey;
            var now = _checkClock.GetUtcNow();
            var last = _lastAccount;
            var premium = last is { } known && known.Key == key && known.Premium;
            if (retryAt is null && (last is null || last.Value.Key != key || now < last.Value.CheckedAt
                                    || now - last.Value.CheckedAt >= InstalledUpdateBatch.FreshFor))
            {
                try
                {
                    premium = (await _nexus.GetAccountStatusAsync(token)).IsPremium;
                    token.ThrowIfCancellationRequested();
                    _lastAccount = (key, now, premium);
                }
                catch (NexusApiException ex) when (ex.StatusCode == 429) { retryAt = _updateBatch.RecordRateLimit(ex); }
                catch (Exception) when (!token.IsCancellationRequested) { _lastAccount = null; premium = false; }
            }

            token.ThrowIfCancellationRequested();
            if (revision != _checkRevision) return;
            var comparisons = new Dictionary<InstalledModItemViewModel, InstalledRelease>();
            foreach (var (item, match, target) in rows)
            {
                if (!result.Completed.TryGetValue(target, out var latest) || latest is null) continue;
                try
                {
                    comparisons[item] = await _updateResolver.ResolveInstalledAsync(item.Mod, target.Domain, match,
                        latest.EffectiveVersion, latest, token);
                }
                catch (NexusApiException ex) when (ex.StatusCode == 429) { retryAt = _updateBatch.RecordRateLimit(ex); }
                catch (Exception) when (!token.IsCancellationRequested) { /* Keep the prior result on metadata failure. */ }
            }
            token.ThrowIfCancellationRequested();
            if (revision != _checkRevision) return;
            var checkedCount = 0;
            var confirmedUpdates = 0;
            var failed = 0;
            foreach (var (item, match, target) in rows)
            {
                if (!SameNexusTarget(item.NexusMatch, match) || item.NexusDomain != target.Domain) continue;
                checkedCount++;
                if (!result.Completed.TryGetValue(target, out var latest)) { failed++; continue; }
                comparisons.TryGetValue(item, out var installed);
                var newer = latest is not null && installed is { Confirmed: true } && VersionText.IsNewer(latest.EffectiveVersion, installed.Version);
                LogComparison(item.Mod, target, latest, installed, newer);
                if (latest is not null && installed is not { Confirmed: true }) { failed++; continue; }
                if (latest is null || !newer)
                {
                    ClearUpdate(item);
                    continue;
                }
                item.HasUpdate = true;
                item.LatestVersionLabel = VersionText.Label(latest.EffectiveVersion);
                _updateCache[item.Mod.DirectoryPath] = new CheckedUpdate(
                    item.Mod.Manifest?.LocalId, item.Mod.Source, item.Mod.Version, installed!, target.Domain, match, latest);
                confirmedUpdates++;
            }

            _premiumUpdates = premium;
            RefreshUpdateSummary();
            var status = retryAt is { } until
                ? ($"Nexus 请求受限，已确认 {confirmedUpdates} 个可更新，{failed} 个未完成。可于 {until.ToLocalTime():HH:mm:ss} 后重试。", StatusKind.Warning)
                : UpdateStatus.ForCheck(checkedCount, confirmedUpdates, failed);
            UpdateSummary = status.Item1;
            _shell.SetStatus(status.Item1, status.Item2);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (revision == _checkRevision) UpdateSummary = previousSummary;
        }
        finally { IsCheckingUpdates = false; }
    }
}
