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

public partial class InstalledViewModel : ObservableObject, IAsyncPage
{
    private readonly IAppShell _shell;
    private readonly ModOperationService _operations;
    private readonly IUserDialogService _dialogs;
    private readonly IAppSettingsService _settings;
    private readonly NexusMatchService _nexusMatch;
    private readonly IInstalledSourceStore _sources;
    private readonly IFilePickerService _filePicker;
    private readonly NexusManualMatchStore _manualMatches;
    private readonly ModGroupStore _groupStore;
    private readonly INexusModsClient _nexus;
    private readonly ThumbnailService _thumbnails;
    private readonly GameProcessMonitor _processMonitor;
    private readonly IFileDownloader _downloader;
    private readonly string _downloadsDirectory;
    private readonly PackageUpdateService _updates;
    private readonly ModUpdateResolver _updateResolver;
    private readonly InstalledUpdateBatch _updateBatch;
    private readonly TimeProvider _checkClock;
    private (string Key, DateTimeOffset CheckedAt, bool Premium)? _lastAccount;
    private readonly NxmProtocolRegistrar _nxmRegistrar;
    private readonly IAppLogger _logger;
    private readonly List<InstalledModItemViewModel> _allItems = [];
    private readonly Dictionary<(string Domain, string ModId), Bitmap?> _thumbnailCache = [];
    private readonly Dictionary<string, CheckedUpdate> _updateCache = new(StringComparer.OrdinalIgnoreCase);
    private int _checkRevision;
    private bool _premiumUpdates;
    private int _refreshGeneration;
    private CancellationToken _activation = new(canceled: true);
    private CancellationToken _scanToken;
    private Task _scan = Task.CompletedTask;
    private bool _needsScan = true;

    private bool _isWriting;
    private bool _isScanning;

    public bool IsBusy
    {
        get => _isWriting || _isScanning;
        private set
        {
            if (SetProperty(ref _isWriting, value)) RefreshCommand.NotifyCanExecuteChanged();
        }
    }

    [ObservableProperty]
    private bool _isCheckingUpdates;

    [ObservableProperty]
    private bool _hasUpdates;

    [ObservableProperty]
    private bool _canOneClickUpdate;

    [ObservableProperty]
    private string _updateSummary = string.Empty;

    public bool ShowUpdateSummary => !string.IsNullOrWhiteSpace(UpdateSummary);

    partial void OnUpdateSummaryChanged(string value) =>
        OnPropertyChanged(nameof(ShowUpdateSummary));

    [ObservableProperty]
    private bool _hasGame;

    [ObservableProperty]
    private bool _bepInExMissing;

    [ObservableProperty]
    private string _countLabel = "0";

    [ObservableProperty]
    private string _enabledLabel = "0";

    [ObservableProperty]
    private string _emptyMessage = "尚未选择游戏安装。";

    [ObservableProperty]
    private string _pluginsPath = "—";

    [ObservableProperty]
    private bool _isCompactView;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private ModGroup? _selectedGroup;

    [ObservableProperty]
    private bool _isModified;

    public bool CanDeleteGroup => SelectedGroup is { IsDefault: false };

    public bool HasSelectedGroup => SelectedGroup is not null;

    /// <summary>True while the group list is being rebuilt; the view must not
    /// treat the resulting ComboBox churn as a user-initiated switch.</summary>
    public bool IsReloadingGroups { get; private set; }

    public string SaveButtonText => IsModified ? "保存修改 *" : "保存当前状态";

    public string GroupHint => IsModified
        ? "有未保存的组修改"
        : "切换组会立即应用该组的启用快照";

    partial void OnIsModifiedChanged(bool value)
    {
        OnPropertyChanged(nameof(SaveButtonText));
        OnPropertyChanged(nameof(GroupHint));
    }

    partial void OnSelectedGroupChanged(ModGroup? value)
    {
        OnPropertyChanged(nameof(CanDeleteGroup));
        OnPropertyChanged(nameof(HasSelectedGroup));
    }

    private void MarkModifiedIfNeeded()
    {
        if (SelectedGroup is null) return;
        IsModified = true;
    }

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    public bool IsDetailedView => !IsCompactView;

    public string ViewModeButtonText => IsCompactView ? "详细列表" : "紧凑列表";

    partial void OnIsCompactViewChanged(bool value)
    {
        OnPropertyChanged(nameof(IsDetailedView));
        OnPropertyChanged(nameof(ViewModeButtonText));

        foreach (var item in _allItems)
        {
            item.IsDetailed = !value;
            item.IsCompact = value;
        }
    }

    public InstalledViewModel(
        IAppShell shell,
        ModOperationService operations,
        IUserDialogService dialogs,
        IAppSettingsService settings,
        NexusMatchService nexusMatch,
        IInstalledSourceStore sources,
        IFilePickerService filePicker,
        NexusManualMatchStore manualMatches,
        ModGroupStore groupStore,
        INexusModsClient nexus,
        ThumbnailService thumbnails,
        GameProcessMonitor processMonitor,
        IFileDownloader downloader,
        PackageUpdateService updates,
        ModUpdateResolver updateResolver,
        NxmProtocolRegistrar nxmRegistrar,
        IAppLogger logger,
        TimeProvider? clock = null,
        string? downloadsDirectory = null)
    {
        _shell = shell;
        _operations = operations;
        _dialogs = dialogs;
        _settings = settings;
        _nexusMatch = nexusMatch;
        _sources = sources;
        _filePicker = filePicker;
        _manualMatches = manualMatches;
        _groupStore = groupStore;
        _nexus = nexus;
        _thumbnails = thumbnails;
        _processMonitor = processMonitor;
        _shell.ModsChanged += packageNames =>
        {
            var installation = _shell.Game.Selected;
            if (Dispatcher.UIThread.CheckAccess()) OnModsChanged(installation, packageNames);
            else Dispatcher.UIThread.Post(() => OnModsChanged(installation, packageNames));
        };
        _downloader = downloader;
        _downloadsDirectory = downloadsDirectory ?? AppPaths.DownloadsDirectory;
        _updates = updates;
        _updateResolver = updateResolver;
        _checkClock = clock ?? TimeProvider.System;
        _updateBatch = new InstalledUpdateBatch(nexus, updateResolver, _checkClock);
        _nxmRegistrar = nxmRegistrar;
        _logger = logger;
        _nexusSettings = (settings.Current.NexusApiKey, settings.Current.NexusGameDomain);
        settings.Changed += (_, _) =>
        {
            if (Dispatcher.UIThread.CheckAccess()) OnNexusSettingsChanged();
            else Dispatcher.UIThread.Post(OnNexusSettingsChanged);
        };
        _shell.Game.Changed += (_, _) =>
        {
            if (!PathEquals(PluginsPath, _shell.Game.Selected?.PluginsDirectory))
                ClearInstallation();
            _ = RefreshIfActiveAsync();
        };
    }

    internal event Action? ScanStarted;
    internal event Action<GameInstallation, IReadOnlyList<InstalledMod>>? Scanned;

    public ObservableCollection<InstalledModItemViewModel> Mods { get; } = [];

    public ObservableCollection<ModGroup> Groups { get; } = [];

    public Task OnActivatedAsync(CancellationToken cancellationToken = default)
    {
        _activation = cancellationToken;
        if (!_scan.IsCompleted && !_scanToken.IsCancellationRequested) return _scan;
        return !_needsScan && (IsCheckingUpdates || _isWriting)
            ? Task.CompletedTask : RefreshCoreAsync(cancellationToken);
    }

    private async Task RefreshIfActiveAsync()
    {
        _needsScan = true;
        var token = _activation;
        if (token.IsCancellationRequested)
        {
            // A pending manual/operation scan can outlive navigation. The next
            // activation must not join or publish that older snapshot.
            ++_refreshGeneration;
            _scan = Task.CompletedTask;
            SetProperty(ref _isScanning, false, nameof(IsBusy));
            return;
        }
        try { await RefreshCoreAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { _shell.SetStatus($"刷新模组失败：{ex.Message}", StatusKind.Error); }
    }

    private void ClearInstallation()
    {
        CancelUpdateCheck();
        _allItems.Clear();
        _updateCache.Clear();
        RefreshUpdateSummary(resetMessage: true);
        ApplyFilter();
        Groups.Clear();
        SelectedGroup = null;
        IsModified = false;
        CountLabel = "0";
        EnabledLabel = "0";
        HasGame = false;
        BepInExMissing = false;
        PluginsPath = "—";
        EmptyMessage = "尚未选择游戏安装。请先在设置中检测游戏。";
    }

    private bool CanRefresh => !_isWriting;

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private Task RefreshAsync() => CanRefresh ? RefreshCoreAsync() : Task.CompletedTask;

    private Task RefreshCoreAsync(CancellationToken token = default) => _scan = ScanAsync(token);

    private async Task ScanAsync(CancellationToken token)
    {
        _needsScan = true;
        _scanToken = token;
        // A scan belongs to the installation selected when it starts. A newer
        // scan supersedes it; the old result must never be painted over the new
        // selection.
        var installation = _shell.Game.Selected;
        var generation = ++_refreshGeneration;
        ScanStarted?.Invoke();
        var resetSummary = IsCheckingUpdates || !PathEquals(PluginsPath, installation?.PluginsDirectory);
        CancelUpdateCheck();
        SetProperty(ref _isScanning, true, nameof(IsBusy));
        try
        {
            if (installation is null || !installation.HasPluginsDirectory)
            {
                ClearInstallation();
                if (installation is not null)
                {
                    HasGame = true;
                    PluginsPath = installation.PluginsDirectory;
                    BepInExMissing = true;
                    EmptyMessage = "没有找到 BepInEx/plugins。请先安装 BepInEx。";
                    Scanned?.Invoke(installation, []);
                }
                return;
            }

            HasGame = true;
            PluginsPath = installation.PluginsDirectory;
            BepInExMissing = false;
            var mods = await _operations.ScanAsync(installation, token);

            if (token.IsCancellationRequested || generation != _refreshGeneration
                || !ReferenceEquals(_shell.Game.Selected, installation)
                || !PathEquals(_shell.Game.Selected?.GameDirectory, installation.GameDirectory))
                return;

            var present = mods.Select(mod => mod.DirectoryPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var removed in _updateCache.Keys.Where(path => !present.Contains(path)).ToList())
                _updateCache.Remove(removed);

            _allItems.Clear();
            foreach (var mod in mods)
                _allItems.Add(CreateItem(mod));

            RefreshUpdateSummary(resetSummary);
            ApplyFilter();
            LoadGroups(installation);
            CountLabel = mods.Count.ToString();
            EnabledLabel = mods.Count(mod => mod.IsEnabled).ToString();
            EmptyMessage = mods.Count == 0
                ? "插件目录还是空的。去「模组发现」看看，或手动放入 BepInEx/plugins。"
                : string.Empty;

            _needsScan = false;
            Scanned?.Invoke(installation, mods);
            _ = MatchAndLoadThumbnailsAsync(generation);
        }
        finally
        {
            if (generation == _refreshGeneration)
            {
                _scanToken = default;
                SetProperty(ref _isScanning, false, nameof(IsBusy));
            }
        }
    }

    private static bool PathEquals(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    [RelayCommand]
    private void ToggleViewMode() => IsCompactView = !IsCompactView;

    [RelayCommand]
    private Task OpenPluginsFolderAsync()
    {
        OpenDirectory(_shell.Game.Selected?.PluginsDirectory, "插件目录");
        return Task.CompletedTask;
    }

    private void OpenDirectory(string? path, string label)
    {
        if (!Directory.Exists(path))
        {
            _shell.SetStatus($"{label}不存在或无法访问。", StatusKind.Warning);
            return;
        }

        try
        {
            using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            _shell.SetStatus($"已打开{label}。", StatusKind.Success);
        }
        catch (Exception exception)
        {
            _shell.SetStatus($"打开{label}失败：{exception.Message}", StatusKind.Error);
        }
    }

    private async Task ToggleAsync(InstalledMod mod)
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var installation = _shell.Game.Selected
                ?? throw new InvalidOperationException("尚未选择游戏安装。");
            if (!EnsureGameNotRunning(installation, "修改模组启用状态")) return;

            var action = mod.IsEnabled ? "禁用" : "启用";
            var result = await _operations.SetEnabledAsync(installation, mod, !mod.IsEnabled);
            if (!ReferenceEquals(installation, _shell.Game.Selected)) return;
            if (result.Success) MarkModifiedIfNeeded();
            _shell.SetStatus(
                result.Success ? $"已{action}「{mod.Name}」。" : $"{action}「{mod.Name}」失败：{result.Message}",
                result.Success ? StatusKind.Success : StatusKind.Error);
            await RefreshCoreAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LinkNexusAsync(InstalledMod mod)
    {
        if (IsBusy) return;
        var installation = _shell.Game.Selected;
        if (installation is null) return;

        var domain = _settings.Current.NexusGameDomain;
        var match = await _dialogs.PickNexusMatchAsync(domain, mod.Name);
        if (match is null || !ReferenceEquals(installation, _shell.Game.Selected)) return;
        match = match with { GameDomain = domain };

        _manualMatches.Set(installation.GameDirectory, mod.PackageId, match);
        var item = _allItems.FirstOrDefault(candidate =>
            string.Equals(candidate.Mod.PackageId, mod.PackageId, StringComparison.OrdinalIgnoreCase)
            && PathEquals(candidate.Mod.DirectoryPath, mod.DirectoryPath));
        if (item is not null)
        {
            if (!SameNexusTarget(item.NexusMatch, match) || item.NexusDomain != domain)
            {
                ClearUpdate(item);
                RefreshUpdateSummary();
            }
            item.NexusDomain = domain;
            item.NexusMatch = match;
        }

        _shell.SetStatus($"已关联「{mod.Name}」→ {match.Name}。", StatusKind.Success);
    }

    private async Task AdoptAsync(InstalledMod mod)
    {
        if (IsBusy) return;
        if (!mod.CanAdopt)
        {
            _shell.SetStatus("这个包不能接管；只有未托管的目录或 plugins 根目录的裸 DLL 可以生成基线清单。", StatusKind.Warning);
            return;
        }

        var installation = _shell.Game.Selected;
        var isLooseDll = installation is not null
            && string.Equals(
                Path.GetFullPath(mod.DirectoryPath).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(installation.PluginsDirectory).TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        var confirmed = await _dialogs.ConfirmAsync(
            "接管为托管模组",
            isLooseDll
                ? $"会为这个裸 DLL 新建同名文件夹，并只把「{mod.Name}」及其同名 PDB/XML/JSON/配置一起移入。\n\n不会把 plugins 根目录的其他裸 DLL 合并进来；每个裸 DLL 需要单独接管。\n\n{mod.Plugins.FirstOrDefault()?.FilePath}"
                : $"会把「{mod.Name}」当前目录中的所有文件写入托管清单。\n之后选择“解除托管”会按清单删除未修改的文件，保留用户新增或修改的文件。\n\n{mod.DirectoryPath}",
            "接管",
            "取消");
        if (!confirmed) return;

        IsBusy = true;
        try
        {
            installation ??= _shell.Game.Selected
                ?? throw new InvalidOperationException("尚未选择游戏安装。");
            var sidecar = _sources.Get(installation.GameDirectory, mod.PackageId);
            var source = sidecar?.ToPackageSource();

            var result = await _operations.AdoptAsync(installation, mod, source);
            if (!ReferenceEquals(installation, _shell.Game.Selected)) return;
            _shell.SetStatus(result.Message, result.Success ? StatusKind.Success : StatusKind.Error);
            await RefreshCoreAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task UninstallAsync(InstalledMod mod)
    {
        if (IsBusy) return;
        if (!mod.CanDelete)
        {
            _shell.SetStatus("此模组没有有效的安装清单，无法解除托管。", StatusKind.Warning);
            return;
        }

        if (_settings.Current.ConfirmBeforeDelete)
        {
            var confirmed = await _dialogs.ConfirmAsync(
                "解除托管",
                $"要解除「{mod.Name}」的托管吗？\n{InstalledModItemViewModel.UninstallDescription}\n\n{mod.DirectoryPath}",
                "解除托管",
                "取消");
            if (!confirmed) return;
        }

        IsBusy = true;
        try
        {
            var installation = _shell.Game.Selected
                ?? throw new InvalidOperationException("尚未选择游戏安装。");
            if (!EnsureGameNotRunning(installation, "解除托管")) return;

            var result = await _operations.UninstallManagedAsync(installation, mod);
            if (!ReferenceEquals(installation, _shell.Game.Selected)) return;
            if (result.Success) InvalidateUpdate(mod.PackageId);
            _shell.SetStatus(result.Message, result.Success ? StatusKind.Success : StatusKind.Error);
            await RefreshCoreAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task DeleteWholeAsync(InstalledMod mod)
    {
        if (IsBusy) return;
        if (!mod.CanDeleteWhole)
        {
            _shell.SetStatus("根目录 DLL 不能删除整个插件目录。", StatusKind.Warning);
            return;
        }

        var confirmed = await _dialogs.ConfirmDangerAsync(
            "删除模组",
            $"「{mod.Name}」\n{InstalledModItemViewModel.DeleteWholeDescription}\n\n{mod.DirectoryPath}",
            "删除模组",
            warning: "此操作不可恢复，确认继续吗？");
        if (!confirmed) return;

        IsBusy = true;
        try
        {
            var installation = _shell.Game.Selected
                ?? throw new InvalidOperationException("尚未选择游戏安装。");
            if (!EnsureGameNotRunning(installation, "删除模组目录")) return;

            var result = await _operations.DeleteWholePackageAsync(installation, mod);
            if (!ReferenceEquals(installation, _shell.Game.Selected)) return;
            if (result.Success) InvalidateUpdate(mod.PackageId);
            _shell.SetStatus(result.Message, result.Success ? StatusKind.Success : StatusKind.Error);
            await RefreshCoreAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private InstalledModItemViewModel CreateItem(InstalledMod mod)
    {
        var installation = _shell.Game.Selected;
        var sidecar = installation is null ? null : _sources.Get(installation.GameDirectory, mod.PackageId);
        var manual = installation is null ? null : _manualMatches.Get(installation.GameDirectory, mod.PackageId);
        var source = mod.Source;
        var match = manual
            ?? (source is { Provider: "nexus", GameScopedId: not null }
                ? new NexusMatch(source.NexusName ?? $"Nexus 模组 #{source.GameScopedId}", source.GameScopedId, source.ModUid ?? string.Empty)
                : sidecar is null
                    ? null
                    : new NexusMatch(sidecar.NexusName, sidecar.GameScopedId, sidecar.ModUid));

        var item = new InstalledModItemViewModel(mod, ToggleAsync, UninstallAsync, DeleteWholeAsync, AdoptAsync,
            LinkNexusAsync, UpdateAsync, path => OpenDirectory(path, "模组所在目录"))
        {
            IsDetailed = IsDetailedView,
            IsCompact = IsCompactView,
            NexusDomain = manual is not null ? manual.GameDomain ?? _settings.Current.NexusGameDomain
                : (source is { Provider: "nexus", GameScopedId: not null } ? source.GameDomain : sidecar?.GameDomain)
                  ?? _settings.Current.NexusGameDomain,
            NexusMatch = match
        };

        if (match is not null && _thumbnailCache.TryGetValue((item.NexusDomain, match.GameScopedId), out var cached))
            item.Thumbnail = cached;

        RestoreCheckedUpdate(item);

        return item;
    }

    private void ApplyFilter()
    {
        var query = SearchText.Trim();
        var filtered = string.IsNullOrWhiteSpace(query)
            ? _allItems
            : _allItems.Where(item =>
                    item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || item.PackagePath.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || item.SourceLabel.Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToList();

        Mods.Clear();
        foreach (var item in filtered)
            Mods.Add(item);

        if (_allItems.Count > 0 && filtered.Count == 0)
            EmptyMessage = "没有匹配当前搜索的模组。";
        else if (_allItems.Count > 0)
            EmptyMessage = string.Empty;
    }

    [RelayCommand]
    private async Task InstallLocalArchiveAsync()
    {
        if (IsBusy || !EnsureInstallTarget(out _)) return;

        var path = await _filePicker.PickArchiveAsync();
        if (string.IsNullOrWhiteSpace(path)) return;

        await InstallArchivesAsync([path]);
    }

    public async Task InstallArchivesAsync(IReadOnlyList<string> paths)
    {
        if (_isWriting || paths.Count == 0 || !EnsureInstallTarget(out var installation)) return;
        // Shell can deliver a drop before the first activation or while it is scanning.
        // Replacement detection must never use another installation's package list.
        try
        {
            if (!_scan.IsCompleted) await _scan;
            if (!ReferenceEquals(installation, _shell.Game.Selected)) return;
            if (_needsScan) await RefreshCoreAsync();
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            _shell.SetStatus($"无法检查已安装模组：{ex.Message}", StatusKind.Error);
            return;
        }
        if (_needsScan || IsBusy || !ReferenceEquals(installation, _shell.Game.Selected)) return;
        if (!EnsureGameNotRunning(installation, "安装模组")) return;

        IsBusy = true;
        try
        {
            var failures = new List<string>();
            ModInstallResult? last = null;
            foreach (var path in paths)
            {
                var inspection = await _operations.InspectArchiveAsync(path);
                if (!ReferenceEquals(installation, _shell.Game.Selected)) return;
                var archived = inspection.Packages.Count == 1 ? inspection.Packages[0] : null;
                var installed = archived is null
                    ? null
                    : _allItems
                        .Select(item => item.Mod)
                        .FirstOrDefault(mod => string.Equals(
                            mod.PackageId,
                            archived.PackageName,
                            StringComparison.OrdinalIgnoreCase));

                if (installed is not null && archived is not null)
                {
                    var release = new InstalledRelease(installed.UpdateVersion, "manifest");
                    if (archived.Version is { } incoming && installed.Source is { GameDomain: { } domain, GameScopedId: { } modId } source)
                    {
                        release = await _updateResolver.ResolveForReplacementAsync(installed, incoming, domain,
                            new NexusMatch(source.NexusName ?? installed.Name, modId, source.ModUid ?? string.Empty));
                    }
                    if (release.Confirmed && !string.IsNullOrWhiteSpace(archived.Version)
                        && !string.IsNullOrWhiteSpace(release.Version)
                        && !VersionText.IsNewer(archived.Version, release.Version))
                    {
                        failures.Add($"{Path.GetFileName(path)}：已安装 {installed.UpdateVersion}，归档版本 {archived.Version} 不高于当前，已跳过。");
                        continue;
                    }

                    var choice = await _dialogs.ConfirmUpdateAsync(
                        "更新模组",
                        $"检测到已安装「{installed.Name}」{VersionText.Label(release.Version)}。\n\n将使用本地归档 {Path.GetFileName(path)} 更新到 {VersionText.Label(archived.Version)}。旧版本可备份，失败会尝试恢复。",
                        showBackupOption: true);
                    if (!ReferenceEquals(installation, _shell.Game.Selected)) return;
                    if (choice is null) continue;

                    var replacement = (installed.Source ?? PackageSource.Local) with { Version = archived.Version, FileId = null, FileIdKind = null };
                    var update = await _updates.InstallReplacingAsync(installation, installed, path, replacement,
                        choice.Backup, previousReleaseVersion: release.Version);
                    if (update.Success && replacement is { Provider: "nexus", GameScopedId: not null, GameDomain: not null })
                        await _sources.RecordAsync([InstalledSource.FromNexus(installation.GameDirectory, installed.PackageId, replacement)]);
                    last = new ModInstallResult(
                        update.Success,
                        update.Message,
                        update.Success
                            ? [new InstalledPackageResult(installed.PackageId, true, update.Message)]
                            : []);
                }
                else
                {
                    last = await _operations.InstallArchiveAsync(installation, path);
                }

                if (!ReferenceEquals(installation, _shell.Game.Selected)) return;
                foreach (var package in last.Packages.Where(package => package.Success))
                    InvalidateUpdate(package.PackageName);
                if (!last.AllSucceeded) failures.Add($"{Path.GetFileName(path)}：{last.Message}");
            }

            if (paths.Count == 1 && last is not null)
            {
                _shell.SetStatus(last.Message, last.AllSucceeded ? StatusKind.Success : StatusKind.Warning);
            }
            else if (paths.Count == 1)
            {
                _shell.SetStatus(failures.FirstOrDefault() ?? "没有安装任何压缩包。", StatusKind.Warning);
            }
            else if (failures.Count == 0)
            {
                _shell.SetStatus($"已安装 {paths.Count} 个压缩包。", StatusKind.Success);
            }
            else
            {
                _shell.SetStatus(
                    $"{paths.Count - failures.Count}/{paths.Count} 个压缩包处理完成。问题：{string.Join("；", failures)}",
                    StatusKind.Warning);
            }

            if (last is not null) await RefreshCoreAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool EnsureGameNotRunning(GameInstallation installation, string action)
    {
        if (!_processMonitor.IsRunning(installation)) return true;

        _shell.SetStatus($"游戏正在运行，先关闭「{installation.DisplayLabel}」再{action}。", StatusKind.Warning);
        return false;
    }

    private bool EnsureInstallTarget([NotNullWhen(true)] out GameInstallation? installation)
    {
        installation = _shell.Game.Selected;
        if (installation is { HasPluginsDirectory: true }) return true;

        _shell.SetStatus("请先选择已安装 BepInEx 的游戏。", StatusKind.Warning);
        return false;
    }

    [RelayCommand]
    private async Task EnableAllAsync()
    {
        await SetAllEnabledAsync(true);
    }

    [RelayCommand]
    private async Task DisableAllAsync()
    {
        await SetAllEnabledAsync(false);
    }

    private async Task SetAllEnabledAsync(bool enabled)
    {
        if (IsBusy) return;
        var installation = _shell.Game.Selected;
        if (installation is null || !EnsureGameNotRunning(installation, "批量修改模组")) return;

        IsBusy = true;
        try
        {
            var failures = new List<string>();
            var changed = false;
            foreach (var item in _allItems.ToList())
            {
                if (item.Mod.IsEnabled == enabled) continue;
                var result = await _operations.SetEnabledAsync(installation, item.Mod, enabled);
                if (result.Success) changed = true;
                else failures.Add($"{item.Name}: {result.Message}");
            }

            if (!ReferenceEquals(installation, _shell.Game.Selected)) return;
            if (changed) MarkModifiedIfNeeded();
            _shell.SetStatus(
                failures.Count == 0
                    ? (enabled ? "已启用全部模组。" : "已禁用全部模组。")
                    : $"部分操作失败：{string.Join("；", failures)}",
                failures.Count == 0 ? StatusKind.Success : StatusKind.Warning);
            if (changed || failures.Count != 0) await RefreshCoreAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void LoadGroups(GameInstallation installation)
    {
        var previousId = SelectedGroup?.Id;
        var groups = _groupStore.Get(installation.GameDirectory).ToList();
        if (groups.All(group => !group.IsDefault))
        {
            var defaultGroup = new ModGroup(
                Guid.NewGuid().ToString("N"),
                "默认组",
                SnapshotEnabledPackageIds(),
                DateTimeOffset.UtcNow,
                IsDefault: true);
            _groupStore.Add(installation.GameDirectory, defaultGroup);
            groups.Add(defaultGroup);
        }

        IsReloadingGroups = true;
        try
        {
            Groups.Clear();
            foreach (var group in groups.OrderByDescending(group => group.IsDefault)
                         .ThenBy(group => group.CreatedAt))
                Groups.Add(group);

            var next = Groups.FirstOrDefault(group => group.Id == previousId)
                       ?? Groups.FirstOrDefault(group => group.IsDefault)
                       ?? Groups.FirstOrDefault();

            // Refresh keeps the current group; only an actual group change
            // clears the unsaved marker, otherwise a toggle would be wiped by
            // the rescan.
            var switching = !string.Equals(previousId, next?.Id, StringComparison.Ordinal);
            if (!switching)
            {
                // Rebuilding ItemsSource clears the ComboBox's local selection;
                // the one-way binding only refreshes when the value changes, so
                // nudge it even when the same group comes back.
                SelectedGroup = null;
            }

            SelectedGroup = next;
            if (switching) IsModified = false;
        }
        finally
        {
            IsReloadingGroups = false;
        }
    }

    private List<string> SnapshotEnabledPackageIds() =>
        _allItems
            .Where(item => item.Mod.IsEnabled)
            .Select(item => item.Mod.PackageId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Called by the view when the group ComboBox changes. When the current
    /// group has unsaved edits the switch is confirmed first; a false result
    /// tells the view to restore the previous selection.
    /// </summary>
    public async Task<bool> TrySelectGroupAsync(ModGroup group)
    {
        if (SelectedGroup?.Id == group.Id) return true;
        if (IsBusy) return false;

        var installation = _shell.Game.Selected;
        if (installation is null) return false;
        if (!EnsureGameNotRunning(installation, "切换 Mod 组")) return false;

        if (IsModified)
        {
            var confirmed = await _dialogs.ConfirmAsync(
                "切换 Mod 组",
                $"「{SelectedGroup?.Name ?? "当前组"}」有尚未保存到组快照的启用状态修改。\n\n" +
                "切换会丢弃这些修改，并立即应用目标组的启用快照。要继续吗？",
                "丢弃并切换",
                "取消");
            if (!confirmed) return false;
        }

        if (!ReferenceEquals(installation, _shell.Game.Selected) || IsBusy) return false;
        var selected = Groups.FirstOrDefault(candidate => candidate.Id == group.Id) ?? group;
        SelectedGroup = selected;
        IsBusy = true;
        try
        {
            var enabledIds = selected.EnabledPackageIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var failures = new List<string>();
            var attempted = false;
            foreach (var item in _allItems.ToList())
            {
                var desired = enabledIds.Contains(item.Mod.PackageId);
                if (item.Mod.IsEnabled == desired) continue;
                attempted = true;
                var result = await _operations.SetEnabledAsync(installation, item.Mod, desired);
                if (!ReferenceEquals(installation, _shell.Game.Selected)) return false;
                if (!result.Success) failures.Add($"{item.Name}: {result.Message}");
            }

            IsModified = failures.Count != 0;
            if (attempted) await RefreshCoreAsync();
            if (!ReferenceEquals(installation, _shell.Game.Selected)) return false;
            _shell.SetStatus(
                failures.Count == 0
                    ? $"已切换到 Mod 组「{selected.Name}」并应用其启用快照。"
                    : $"已切换到 Mod 组「{selected.Name}」，但部分包失败：{string.Join("；", failures)}",
                failures.Count == 0 ? StatusKind.Success : StatusKind.Warning);
            return true;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task CreateGroupAsync()
    {
        var installation = _shell.Game.Selected;
        if (installation is null) return;

        var input = await _dialogs.PromptAsync(
            "新建 Mod 组",
            "新组会保存当前版本的启用状态快照。",
            $"组 {Groups.Count + 1}",
            "Mod 组名称");
        if (input is null) return;

        var name = input.Trim();
        if (name.Length == 0)
        {
            _shell.SetStatus("Mod 组名称不能为空。", StatusKind.Warning);
            return;
        }

        if (Groups.Any(group => string.Equals(group.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            _shell.SetStatus($"已存在同名 Mod 组「{name}」；请先重命名或选择它。", StatusKind.Warning);
            return;
        }

        var group = new ModGroup(
            Guid.NewGuid().ToString("N"),
            name,
            SnapshotEnabledPackageIds(),
            DateTimeOffset.UtcNow);
        _groupStore.Add(installation.GameDirectory, group);
        LoadGroups(installation);
        SelectedGroup = Groups.FirstOrDefault(candidate => candidate.Id == group.Id) ?? group;
        IsModified = false;
        _shell.SetStatus($"已新建 Mod 组「{name}」。", StatusKind.Success);
    }

    [RelayCommand]
    private async Task RenameGroupAsync()
    {
        if (SelectedGroup is not { } group) return;
        if (group.IsDefault)
        {
            _shell.SetStatus("默认组名称固定；可以修改默认组内的启用集合。", StatusKind.Warning);
            return;
        }

        var installation = _shell.Game.Selected;
        if (installation is null) return;

        var input = await _dialogs.PromptAsync(
            "重命名 Mod 组",
            "只修改组名，不影响组内保存的启用状态。",
            group.Name,
            "Mod 组名称");
        if (input is null) return;

        var name = input.Trim();
        if (name.Length == 0)
        {
            _shell.SetStatus("Mod 组名称不能为空。", StatusKind.Warning);
            return;
        }

        if (string.Equals(name, group.Name, StringComparison.Ordinal))
        {
            _shell.SetStatus("组名没有变化。", StatusKind.Info);
            return;
        }

        if (Groups.Any(candidate => candidate.Id != group.Id
                                    && string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            _shell.SetStatus($"已存在同名 Mod 组「{name}」。", StatusKind.Warning);
            return;
        }

        var updated = group with { Name = name };
        _groupStore.Update(installation.GameDirectory, updated);
        LoadGroups(installation);
        SelectedGroup = Groups.FirstOrDefault(candidate => candidate.Id == group.Id) ?? updated;
        _shell.SetStatus($"已重命名为「{name}」。", StatusKind.Success);
    }

    [RelayCommand]
    private async Task SaveCurrentGroupAsync()
    {
        if (SelectedGroup is not { } group) return;
        var installation = _shell.Game.Selected;
        if (installation is null) return;

        var updated = group with { EnabledPackageIds = SnapshotEnabledPackageIds() };
        _groupStore.Update(installation.GameDirectory, updated);
        LoadGroups(installation);
        SelectedGroup = Groups.FirstOrDefault(candidate => candidate.Id == group.Id) ?? updated;
        IsModified = false;
        _shell.SetStatus($"已把当前启用集合保存到「{group.Name}」。", StatusKind.Success);
        await Task.CompletedTask;
    }

    [RelayCommand]
    private async Task DeleteGroupAsync()
    {
        if (SelectedGroup is not { } group) return;
        if (group.IsDefault)
        {
            _shell.SetStatus("默认组不能删除。", StatusKind.Warning);
            return;
        }

        var installation = _shell.Game.Selected;
        if (installation is null) return;

        var confirmed = await _dialogs.ConfirmAsync(
            "删除 Mod 组",
            $"将删除组快照「{group.Name}」。\n\n这不会改变当前启用状态，也不会删除任何模组文件。",
            "删除组",
            "取消");
        if (!confirmed) return;

        _groupStore.Remove(installation.GameDirectory, group.Id);
        LoadGroups(installation);
        IsModified = false;
        _shell.SetStatus($"已删除 Mod 组「{group.Name}」。", StatusKind.Success);
    }

    private async Task MatchAndLoadThumbnailsAsync(int generation)
    {
        try { await MatchNexusAsync(generation); }
        catch (NexusApiException ex) when (ex.StatusCode == 429) { return; }
        if (generation != _refreshGeneration) return;

        foreach (var item in _allItems.ToList())
        {
            if (generation != _refreshGeneration) return;
            if (item.NexusMatch is null || item.Thumbnail is not null) continue;

            var key = (item.NexusDomain, item.NexusMatch.GameScopedId);
            if (_thumbnailCache.TryGetValue(key, out var cached))
            {
                if (cached is not null) item.Thumbnail = cached;
                continue;
            }

            try
            {
                var details = await _nexus.GetModAsync(item.NexusDomain, item.NexusMatch.GameScopedId);
                var url = details.Summary.ThumbnailUrl ?? details.GalleryUrls.FirstOrDefault();
                var bitmap = await _thumbnails.LoadAsync(url);
                _thumbnailCache[key] = bitmap;
                if (bitmap is not null && generation == _refreshGeneration)
                    item.Thumbnail = bitmap;
            }
            catch (NexusApiException ex) when (ex.StatusCode == 429) { return; }
            catch
            {
                // Cache the failure for this window session so toggling a mod
                // does not re-hit Nexus for every cover again.
                _thumbnailCache[key] = null;
            }
        }
    }

    private async Task MatchNexusAsync(int generation)
    {
        foreach (var item in _allItems.ToList())
        {
            if (generation != _refreshGeneration) return;
            if (item.IsNexusMatched) continue;

            var match = await _nexusMatch.ResolveAsync(
                item.Mod.PackageId,
                item.Name,
                item.Mod.UpdateVersion);
            if (generation != _refreshGeneration) return;
            // A user may have linked this row while the automatic search was running.
            if (!item.IsNexusMatched)
            {
                if (match?.GameDomain is { } domain) item.NexusDomain = domain;
                item.NexusMatch = match;
                RestoreCheckedUpdate(item, matchResolved: true);
                if (item.HasUpdate) RefreshUpdateSummary();
            }
        }
    }
}
