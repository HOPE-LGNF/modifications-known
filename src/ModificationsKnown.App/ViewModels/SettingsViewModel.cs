using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ModificationsKnown.App.Presentation;
using ModificationsKnown.App.Services;
using ModificationsKnown.Core.Diagnostics;
using ModificationsKnown.Core.Games;
using ModificationsKnown.Core.Nexus;
using ModificationsKnown.Core.Settings;
using ModificationsKnown.Infrastructure.Installation;
using ModificationsKnown.Infrastructure.Windows;

namespace ModificationsKnown.App.ViewModels;

public partial class SettingsViewModel : ObservableObject, IAsyncPage
{
    private readonly IAppShell _shell;
    private readonly IAppSettingsService _settings;
    private readonly IGameLocator _locator;
    private readonly INexusModsClient _nexus;
    private readonly IFilePickerService _filePicker;
    private readonly IAppLogger _logger;
    private readonly NxmProtocolRegistrar _nxmRegistrar;
    private readonly IUserDialogService _dialogs;
    private readonly GameInstanceStore _instances;
    private readonly InstanceDeletionService _deletion;
    private readonly GameProcessMonitor _processMonitor;
    private readonly DataLocationService _dataLocation = new();
    private readonly BepInExInstaller _bepInExInstaller;
    private readonly AppUpdateService _appUpdates;
    private bool _loadingSettings;

    [ObservableProperty]
    private string _gamePath = string.Empty;

    [ObservableProperty]
    private string _nexusApiKey = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanResetDomain))]
    [NotifyCanExecuteChangedFor(nameof(ResetDomainCommand))]
    private string _nexusDomain = AppSettings.DefaultNexusGameDomain;

    public bool CanResetDomain => NexusDomain != AppSettings.DefaultNexusGameDomain;

    [RelayCommand(CanExecute = nameof(CanResetDomain))]
    private void ResetDomain() => NexusDomain = AppSettings.DefaultNexusGameDomain;

    [ObservableProperty]
    private int _pageSize = 24;

    [ObservableProperty]
    private bool _includeAdultMods;

    [ObservableProperty]
    private bool _confirmBeforeDelete = true;

    [ObservableProperty]
    private bool _preventMultipleInstances = true;

    [ObservableProperty]
    private bool _hideUserName;

    [ObservableProperty]
    private bool _anonymizeConsole;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSaveCharacterPicker))]
    private SaveCardArtwork _saveArtwork;

    [ObservableProperty]
    private SaveCardCharacter _saveCharacter;

    [ObservableProperty]
    private SaveLayerFont _saveFont;

    public bool ShowSaveCharacterPicker => SaveArtwork == SaveCardArtwork.CharacterLoading;

    private SaveCardPreferences EditedSaveCardPreferences => new(SaveArtwork, SaveFont, SaveCharacter);

    partial void OnHideUserNameChanged(bool value) => PrivacyDisplay.Current.HideUserName = value;
    partial void OnAnonymizeConsoleChanged(bool value) => PrivacyDisplay.Current.AnonymizeConsole = value;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private int _focusRequest;

    [ObservableProperty]
    private bool _isCheckingAppUpdate;

    [ObservableProperty]
    private bool _appUpdateAvailable;

    [ObservableProperty]
    private string _appUpdateStatus = "尚未检查更新。";

    private string _pendingReleaseUrl = AppUpdateService.OfficialReleasePage;

    public string CurrentAppVersion => $"v{_appUpdates.CurrentVersion}";

    public string RequestedFocus { get; private set; } = string.Empty;

    internal void ClearFocusRequest() => RequestedFocus = string.Empty;

    public void RequestFocus(string focus)
    {
        RequestedFocus = focus;
        FocusRequest++;
        RefreshGameVersions();
    }

    [ObservableProperty]
    private string _connectionStatus = "测试连接会使用当前填写的游戏域和凭据。";

    [ObservableProperty]
    private bool _nxmProtocolSupported;

    [ObservableProperty]
    private bool _nxmProtocolRegistered;

    [ObservableProperty]
    private string _nxmProtocolStatus = "正在读取…";

    [ObservableProperty]
    private string _accountStatus = "尚未检查";

    [ObservableProperty]
    private string _dataRoot = string.Empty;

    [ObservableProperty]
    private bool _isCustomDataRoot;

    [ObservableProperty]
    private string _instanceHint = string.Empty;

    public ObservableCollection<GameVersionRow> GameVersions { get; } = [];

    private static readonly HashSet<string> EditableSettings =
    [
        nameof(GamePath),
        nameof(NexusApiKey),
        nameof(NexusDomain),
        nameof(PageSize),
        nameof(IncludeAdultMods),
        nameof(ConfirmBeforeDelete),
        nameof(PreventMultipleInstances),
        nameof(HideUserName),
        nameof(AnonymizeConsole),
        nameof(SaveArtwork),
        nameof(SaveCharacter),
        nameof(SaveFont)
    ];

    public bool HasUnsavedChanges
    {
        get
        {
            var saved = _settings.Current;
            return NormalizeGamePath(GamePath) != saved.GamePath
                   || NexusApiKey.Trim() != (saved.NexusApiKey ?? string.Empty)
                   || NormalizeDomain(NexusDomain) != saved.NexusGameDomain
                   || Math.Clamp(PageSize, 1, 100) != saved.PageSize
                   || IncludeAdultMods != saved.IncludeAdultMods
                   || ConfirmBeforeDelete != saved.ConfirmBeforeDelete
                   || PreventMultipleInstances != saved.PreventMultipleInstances
                   || HideUserName != saved.HideUserName
                   || AnonymizeConsole != saved.AnonymizeConsole
                   || EditedSaveCardPreferences != saved.SaveCardPreferences;
        }
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is not null && EditableSettings.Contains(e.PropertyName))
            base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(HasUnsavedChanges)));
    }

    private static string? NormalizeGamePath(string path) =>
        string.IsNullOrWhiteSpace(path) ? null : path.Trim();

    private static string NormalizeDomain(string domain) =>
        string.IsNullOrWhiteSpace(domain) ? AppSettings.DefaultNexusGameDomain : domain.Trim();

    partial void OnConfirmBeforeDeleteChanged(bool value)
    {
        if (_loadingSettings || value) return;
        _ = WarnAboutDisablingDeleteConfirmationAsync();
    }

    public SettingsViewModel(
        IAppShell shell,
        IAppSettingsService settings,
        IGameLocator locator,
        INexusModsClient nexus,
        IFilePickerService filePicker,
        IAppLogger logger,
        NxmProtocolRegistrar nxmRegistrar,
        IUserDialogService dialogs,
        GameInstanceStore instances,
        InstanceDeletionService deletion,
        GameProcessMonitor processMonitor,
        AppUpdateService? appUpdates = null)
    {
        _appUpdates = appUpdates ?? new AppUpdateService();
        _shell = shell;
        _settings = settings;
        _locator = locator;
        _nexus = nexus;
        _filePicker = filePicker;
        _logger = logger;
        _nxmRegistrar = nxmRegistrar;
        _dialogs = dialogs;
        _instances = instances;
        _deletion = deletion;
        _processMonitor = processMonitor;
        _bepInExInstaller = new BepInExInstaller(logger);
        _processMonitor.Changed += (_, _) => Dispatcher.UIThread.Post(UpdateRunningStates);
        _shell.Game.Changed += OnGameChanged;
        DataRoot = _dataLocation.CurrentRoot;
        IsCustomDataRoot = _dataLocation.IsCustom;
        LoadFromSettings();
        RefreshNxmStatus();
        RefreshGameVersions();
    }

    public string LogDirectory => _logger.LogDirectory;

    public Task OnActivatedAsync(CancellationToken cancellationToken = default)
    {
        if (!HasUnsavedChanges) LoadFromSettings();
        RefreshNxmStatus();
        RefreshGameVersions();
        DataRoot = _dataLocation.CurrentRoot;
        IsCustomDataRoot = _dataLocation.IsCustom;
        return Task.CompletedTask;
    }

    private void RefreshGameVersions()
    {
        var index = 0;
        foreach (var installation in _shell.Game.Installations
                     .OrderByDescending(game => game.Profile.Edition)
                     .ThenBy(game => game.DisplayLabel, StringComparer.OrdinalIgnoreCase))
        {
            // Reuse the row (including a partially typed alias) across selection and tab changes.
            var row = GameVersions.FirstOrDefault(r => string.Equals(r.Path, installation.GameDirectory,
                StringComparison.OrdinalIgnoreCase));
            if (row is null || row.Installation != installation)
            {
                var replacement = new GameVersionRow(installation, false, SaveVersionAliasAsync,
                    InstallLoaderAsync, UninstallBepInExAsync, OpenBepInExDownloadAsync, DeleteVersionAsync);
                if (row is null) GameVersions.Insert(index, replacement);
                else
                {
                    if (row.IsAliasDirty && row.Installation.Alias == installation.Alias) replacement.Alias = row.Alias;
                    GameVersions[GameVersions.IndexOf(row)] = replacement;
                }
                row = replacement;
            }
            if (GameVersions[index] != row) GameVersions.Move(GameVersions.IndexOf(row), index);
            row.IsCurrent = installation == _shell.Game.Selected;
            row.IsRunning = _processMonitor.IsRunning(installation);
            row.IsHighlighted = row.IsCurrent && string.Equals(RequestedFocus, "bepinex", StringComparison.OrdinalIgnoreCase);
            index++;
        }
        while (GameVersions.Count > index) GameVersions.RemoveAt(GameVersions.Count - 1);
        var current = _shell.Game.Selected;
        InstanceHint = GameVersions.Count == 0
            ? "还没有添加版本。点“添加实例”选择游戏目录或可执行文件。"
            : current is null
                ? $"{GameVersions.Count} 个版本；用顶部下拉栏选择当前版本。"
                : $"{GameVersions.Count} 个版本；当前：{current.DisplayLabel}";
    }

    private void OnGameChanged(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(RefreshGameVersions);

    private void UpdateRunningStates()
    {
        foreach (var row in GameVersions)
            row.IsRunning = _processMonitor.IsRunning(row.Installation);
    }

    private Task SaveVersionAliasAsync(GameVersionRow row)
    {
        var alias = row.Alias.Trim();
        if (string.IsNullOrWhiteSpace(alias))
        {
            _shell.SetStatus("版本名称不能为空。", StatusKind.Warning);
            return Task.CompletedTask;
        }

        _shell.Game.Rename(row.Path, alias);
        RefreshGameVersions();
        _shell.SetStatus($"版本已重命名为「{alias}」。", StatusKind.Success);
        return Task.CompletedTask;
    }

    private async Task DeleteVersionAsync(GameVersionRow row)
    {
        var installation = row.Installation;
        if (InstanceDeletionService.IsInstanceRunning(installation))
        {
            await _dialogs.AlertAsync(
                "无法删除版本",
                $"「{installation.DisplayLabel}」正在运行。\n\n请先关闭游戏，再回来删除；本次没有做任何修改。");
            return;
        }

        var profile = _deletion.GetProfileDirectory(installation);
        InstanceDeletionPlan? plan;
        try
        {
            var saves = await Task.Run(() => _deletion.ListSaves(installation));
            plan = await _dialogs.PickInstanceDeletionAsync(
                installation, saves, profile, _deletion.SuggestSaveTarget(installation));
        }
        catch (Exception exception)
        {
            await _dialogs.AlertAsync("无法读取实例存档", $"{exception.Message}\n请检查存档目录后重试。");
            return;
        }
        if (plan is null) return;

        if (InstanceDeletionService.IsInstanceRunning(installation))
        {
            await _dialogs.AlertAsync(
                "无法删除版本",
                "实例在确认过程中启动了。请先关闭游戏；本次没有做任何修改。");
            return;
        }

        IsBusy = true;
        try
        {
            var installations = _shell.Game.Installations.ToArray();
            var report = await Task.Run(() => _deletion.ExecuteAsync(installation, plan, installations: installations));
            var lines = report.Steps
                .Select(step => $"{(step.Success ? "成功" : "失败")} · {step.Name}：{step.Message}")
                .ToList();
            var message = string.Join(Environment.NewLine, lines);
            if (!string.IsNullOrWhiteSpace(message)) message = Environment.NewLine + message;

            if (!report.Aborted)
            {
                var wasSelected = string.Equals(
                    _shell.Game.Selected?.GameDirectory,
                    installation.GameDirectory,
                    StringComparison.OrdinalIgnoreCase);
                _shell.Game.Remove(installation.GameDirectory);

                if (wasSelected)
                {
                    _shell.Settings.Current.PreferredGamePath = _shell.Game.Selected?.GameDirectory;
                    _shell.Settings.Current.PreferredInstallationId = _shell.Game.Selected?.Profile.Id;
                    await _shell.Settings.SaveAsync();
                }

                RefreshGameVersions();
                _shell.SetStatus(
                    report.Success ? $"已删除版本「{installation.DisplayLabel}」。" : report.Summary,
                    report.Success ? StatusKind.Success : StatusKind.Warning);
            }

            await _dialogs.AlertAsync(
                report.Aborted ? "删除已中止" : report.Success ? "版本已删除" : "删除完成，但有失败项",
                report.Summary + message,
                "知道了");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task AddInstanceAsync(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;

        IsBusy = true;
        try
        {
            var installation = await _shell.Game.AddPathAsync(path, _locator);
            if (installation is null)
            {
                _shell.SetStatus("没有在该路径找到《未知伤亡》的游戏数据目录。", StatusKind.Error);
                return;
            }

            GamePath = installation.GameDirectory;
            _settings.Current.GamePath = installation.GameDirectory;
            _settings.Current.PreferredGamePath = installation.GameDirectory;
            _settings.Current.PreferredInstallationId = installation.Profile.Id;
            await _settings.SaveAsync();
            RefreshGameVersions();
            _shell.SetStatus($"已添加版本「{installation.DisplayLabel}」。", StatusKind.Success);
        }
        catch (Exception exception)
        {
            _shell.SetStatus($"添加实例失败：{exception.Message}", StatusKind.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task AddInstanceFromFileAsync()
    {
        var path = await _filePicker.PickExecutableAsync();
        await AddInstanceAsync(path);
    }

    [RelayCommand]
    private async Task AddInstanceFromFolderAsync()
    {
        var path = await _filePicker.PickFolderAsync();
        await AddInstanceAsync(path);
    }

    [RelayCommand]
    private async Task RediscoverInstancesAsync()
    {
        IsBusy = true;
        try
        {
            await _shell.RefreshGameAsync();
            RefreshGameVersions();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task InstallLoaderAsync(GameVersionRow row)
    {
        if (row.Installation.HasBepInEx)
        {
            _shell.SetStatus("这个版本已经安装了 BepInEx。", StatusKind.Info);
            return;
        }

        var confirmed = await _dialogs.ConfirmAsync(
            "安装 BepInEx",
            $"将为「{row.Installation.DisplayLabel}」安装 BepInEx。\n\n请选择与本游戏版本匹配的 BepInEx 压缩包；MK 会先校验布局再复制到游戏目录。",
            "选择压缩包",
            "取消");
        if (!confirmed) return;

        var archive = await _filePicker.PickArchiveAsync();
        if (string.IsNullOrWhiteSpace(archive)) return;

        IsBusy = true;
        try
        {
            var result = await _bepInExInstaller.InstallAsync(row.Path, archive);
            _shell.SetStatus(result.Message, result.Success ? StatusKind.Success : StatusKind.Error);
            if (result.Success)
            {
                _shell.Game.RefreshLoader(row.Path);
                RefreshGameVersions();
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task UninstallBepInExAsync(GameVersionRow row)
    {
        var installation = row.Installation;
        if (InstanceDeletionService.IsInstanceRunning(installation))
        {
            await _dialogs.AlertAsync(
                "无法卸载 BepInEx",
                $"「{installation.DisplayLabel}」正在运行。\n\n请先关闭游戏，再回来卸载。");
            return;
        }

        if (!await _dialogs.ConfirmBepInExUninstallAsync(installation)) return;

        if (InstanceDeletionService.IsInstanceRunning(installation))
        {
            await _dialogs.AlertAsync(
                "无法卸载 BepInEx",
                "实例在确认过程中启动了。请先关闭游戏；本次没有做任何修改。");
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _bepInExInstaller.UninstallAsync(installation.GameDirectory);
            _shell.SetStatus(result.Message, result.Success ? StatusKind.Success : StatusKind.Error);
            if (result.Success)
            {
                _shell.Game.RefreshLoader(row.Path);
                RefreshGameVersions();
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private Task OpenBepInExDownloadAsync(GameVersionRow row)
    {
        // BepInEx 5 is the stable line used by Mono Unity games; /latest skips
        // the 6.x pre-releases, so this resolves to the newest BepInEx 5 build.
        OpenUrl("https://github.com/BepInEx/BepInEx/releases/latest");
        _shell.SetStatus(
            "已打开 BepInEx 最新稳定版；下载 zip 后回到这里，用“本地导入压缩包”安装。",
            StatusKind.Info);
        return Task.CompletedTask;
    }

    [RelayCommand]
    private async Task ChangeDataRootAsync()
    {
        var path = await _filePicker.PickDataFolderAsync();
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            var root = _dataLocation.SetRoot(path);
            DataRoot = root;
            IsCustomDataRoot = _dataLocation.IsCustom;
            await _dialogs.AlertAsync(
                "需要重启",
                $"数据目录已设置为：\n{root}\n\n设置与主题已复制到新目录；日志从下次启动起写入新目录。\n请关闭并重新启动 MK 后生效。",
                "知道了");
        }
        catch (Exception exception)
        {
            _shell.SetStatus($"切换数据目录失败：{exception.Message}", StatusKind.Error);
        }
    }

    [RelayCommand]
    private async Task ResetDataRootAsync()
    {
        try
        {
            _dataLocation.Reset();
            DataRoot = _dataLocation.DefaultRoot;
            IsCustomDataRoot = false;
            await _dialogs.AlertAsync(
                "需要重启",
                $"数据目录已恢复为默认位置：\n{DataRoot}\n\n请关闭并重新启动 MK 后生效。",
                "知道了");
        }
        catch (Exception exception)
        {
            _shell.SetStatus($"恢复默认数据目录失败：{exception.Message}", StatusKind.Error);
        }
    }

    private void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            _shell.SetStatus($"打开页面失败：{exception.Message}", StatusKind.Error);
        }
    }

    [RelayCommand]
    private void OpenApiKeyPage()
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://www.nexusmods.com/settings/api-keys")
            {
                UseShellExecute = true
            });
        }
        catch (Exception exception)
        {
            _shell.SetStatus($"打开 API Key 页面失败：{exception.Message}", StatusKind.Error);
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        IsBusy = true;
        try
        {
            var previousPath = _settings.Current.GamePath;
            var previousDomain = _settings.Current.NexusGameDomain;
            var previousApiKey = _settings.Current.NexusApiKey;
            var draftDomain = NexusDomain;
            var nextPath = NormalizeGamePath(GamePath);
            var pathChanged = !string.Equals(previousPath, nextPath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            _settings.Current.GamePath = nextPath;
            _settings.Current.NexusApiKey = NexusApiKey.Trim();
            _settings.Current.NexusGameDomain = NormalizeDomain(draftDomain);
            _settings.Current.PageSize = Math.Clamp(PageSize, 1, 100);
            _settings.Current.IncludeAdultMods = IncludeAdultMods;
            _settings.Current.ConfirmBeforeDelete = ConfirmBeforeDelete;
            _settings.Current.PreventMultipleInstances = PreventMultipleInstances;
            _settings.Current.HideUserName = HideUserName;
            _settings.Current.AnonymizeConsole = AnonymizeConsole;
            var previousPreferences = _settings.Current.SaveCardPreferences;
            _settings.Current.SaveCardPreferences = EditedSaveCardPreferences;
            try
            {
                await _settings.SaveAsync();
            }
            catch
            {
                _settings.Current.GamePath = previousPath;
                _settings.Current.NexusGameDomain = previousDomain;
                _settings.Current.NexusApiKey = previousApiKey;
                _settings.Current.SaveCardPreferences = previousPreferences;
                throw;
            }
            if (NexusDomain == draftDomain) NexusDomain = _settings.Current.NexusGameDomain;
            OnPropertyChanged(nameof(HasUnsavedChanges));
            _shell.SetStatus("设置已保存。", StatusKind.Success);
            if (pathChanged) await _shell.RefreshGameAsync();
        }
        catch (Exception exception)
        {
            _shell.SetStatus($"保存设置失败：{exception.Message}", StatusKind.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task TestNexusAsync()
    {
        IsBusy = true;
        ConnectionStatus = "正在测试 Nexus API…";
        try
        {
            var result = await _nexus.TestConnectionAsync(NormalizeDomain(NexusDomain),
                new NexusSearchQuery(PageSize: 1, IncludeAdult: IncludeAdultMods), NexusApiKey.Trim());

            ConnectionStatus = $"连接成功，找到 {result.TotalCount} 个模组。";
            _shell.SetStatus(ConnectionStatus, StatusKind.Success);
        }
        catch (NexusApiException exception)
        {
            ConnectionStatus = exception.Message;
            _shell.SetStatus(exception.Message, StatusKind.Error);
        }
        catch (Exception exception)
        {
            ConnectionStatus = $"连接失败：{exception.Message}";
            _shell.SetStatus(ConnectionStatus, StatusKind.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task CheckAccountAsync()
    {
        IsBusy = true;
        AccountStatus = "正在查询 Nexus 账号…";
        try
        {
            var status = await _nexus.TestAccountAsync(NexusApiKey.Trim());
            AccountStatus = $"{status.TierLabel} · {status.QuotaLabel}";
            _shell.SetStatus($"Nexus 账号：{status.TierLabel}", StatusKind.Success);
        }
        catch (NexusApiException exception)
        {
            AccountStatus = exception.Message;
            _shell.SetStatus(exception.Message, StatusKind.Error);
        }
        catch (Exception exception)
        {
            AccountStatus = $"查询失败：{exception.Message}";
            _shell.SetStatus(AccountStatus, StatusKind.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RegisterNxmProtocolAsync()
    {
        var status = _nxmRegistrar.GetStatus();
        var hasOtherHandler = !status.RegisteredForCurrentExecutable
                              && !string.IsNullOrWhiteSpace(status.CurrentCommand);

        if (hasOtherHandler)
        {
            var confirmed = await _dialogs.ConfirmAsync(
                "覆盖 NXM 关联",
                $"当前 nxm:// 由以下程序处理：\n{status.CurrentCommand}\n\n是否让 MK 覆盖它？其他程序的关联会先备份，取消注册时尝试恢复。",
                "覆盖",
                "取消");
            if (!confirmed) return;
        }

        var result = _nxmRegistrar.Register(overwriteExisting: hasOtherHandler);
        _shell.SetStatus(result.Message, result.Success ? StatusKind.Success : StatusKind.Error);
        RefreshNxmStatus();
    }

    private async Task WarnAboutDisablingDeleteConfirmationAsync()
    {
        var confirmation = _dialogs.ConfirmAsync(
            "关闭删除确认",
            "关闭后，删除模组将不再弹出二次确认，误删无法从 MK 内恢复。\n\n建议保持开启。",
            "仍然关闭",
            "保持开启",
            preferCancel: true);
        // A synchronous dismissal can arrive while the switch is still writing its two-way binding.
        if (confirmation.IsCompleted) await Task.Yield();
        if (!await confirmation) ConfirmBeforeDelete = true;
    }

    [RelayCommand]
    private void UnregisterNxmProtocol()
    {
        var result = _nxmRegistrar.Unregister();
        _shell.SetStatus(result.Message, result.Success ? StatusKind.Success : StatusKind.Error);
        RefreshNxmStatus();
    }

    [RelayCommand]
    private async Task CheckAppUpdateAsync()
    {
        if (IsCheckingAppUpdate) return;

        IsCheckingAppUpdate = true;
        AppUpdateAvailable = false;
        AppUpdateStatus = "正在检查更新…";
        try
        {
            await RefreshAppUpdateAsync();
        }
        finally
        {
            IsCheckingAppUpdate = false;
        }
    }

    private async Task<AppUpdateCheck> RefreshAppUpdateAsync(bool forInstallation = false)
    {
        var check = await _appUpdates.CheckAsync(forInstallation: forInstallation);
        DisplayAppUpdate(check);
        return check;
    }

    private void DisplayAppUpdate(AppUpdateCheck check)
    {
        _pendingReleaseUrl = check.ReleaseUrl;
        AppUpdateAvailable = check.HasUpdate;
        AppUpdateStatus = check.Message;
    }

    [RelayCommand]
    private async Task InstallAppUpdateAsync()
    {
        if (!AppUpdateAvailable) return;
        var check = await RefreshAppUpdateAsync(forInstallation: true);
        if (!check.HasUpdate) return;

        if (string.IsNullOrWhiteSpace(check.AssetUrl))
        {
            OpenReleasePage();
            return;
        }

        if (string.IsNullOrWhiteSpace(check.AssetSha256))
        {
            AppUpdateStatus = "Release 未提供 SHA-256 校验值，已打开 Release 页，请手动下载并核对。";
            OpenReleasePage();
            return;
        }

        var confirmed = await _dialogs.ConfirmDangerAsync(
            "安装启动器更新",
            $"将下载 v{check.LatestVersion} 并关闭当前启动器，替换完成后自动重新启动。\n\n请先保存正在进行的操作。继续吗？",
            "下载并安装",
            "取消");
        if (!confirmed) return;

        check = await _appUpdates.RecheckConfirmedInstallAsync(check);
        DisplayAppUpdate(check);
        if (!check.HasUpdate || check.AssetUrl is null || check.AssetSha256 is null) return;

        var target = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(target) || !File.Exists(target))
        {
            AppUpdateStatus = "无法定位当前启动器路径，请手动下载更新。";
            OpenReleasePage();
            return;
        }

        var downloadDirectory = Path.Combine(Path.GetTempPath(), "ModificationsKnown-update");
        Directory.CreateDirectory(downloadDirectory);
        var downloaded = Path.Combine(downloadDirectory, $"ModificationsKnown-{Guid.NewGuid():N}.exe");

        AppUpdateStatus = "正在下载更新…";
        if (!await _appUpdates.DownloadAsync(check.AssetUrl, downloaded, check.AssetSha256, expectedSize: check.AssetSize))
        {
            AppUpdateStatus = "下载失败或文件大小、SHA-256 校验未通过。已打开官方发布页。";
            OpenReleasePage();
            return;
        }

        try
        {
            var escapedTarget = target.Replace("'", "''");
            var escapedSource = downloaded.Replace("'", "''");
            var scriptPath = Path.Combine(downloadDirectory, $"apply-{Guid.NewGuid():N}.ps1");
            var script = $$"""
                $ErrorActionPreference = 'Stop'
                $pidToWait = {{Environment.ProcessId}}
                $deadline = (Get-Date).AddSeconds(30)
                while (Get-Process -Id $pidToWait -ErrorAction SilentlyContinue) {
                    if ((Get-Date) -gt $deadline) { exit 1 }
                    Start-Sleep -Milliseconds 400
                }
                $target = '{{escapedTarget}}'
                $source = '{{escapedSource}}'
                $new = $target + '.new'
                $backup = $target + '.bak'
                try {
                    Copy-Item -LiteralPath $source -Destination $new -Force
                    if ((Get-Item -LiteralPath $new).Length -ne (Get-Item -LiteralPath $source).Length) { throw 'copy length mismatch' }
                    if (Test-Path -LiteralPath $target) { Move-Item -LiteralPath $target -Destination $backup -Force }
                    Move-Item -LiteralPath $new -Destination $target -Force
                    Start-Process -FilePath $target
                    Remove-Item -LiteralPath $MyInvocation.MyCommand.Path -Force
                }
                catch {
                    if (Test-Path -LiteralPath $backup) { Move-Item -LiteralPath $backup -Destination $target -Force }
                    Set-Content -LiteralPath (Join-Path (Split-Path $source) 'apply.log') -Value $_.Exception.Message
                    exit 1
                }
                """;
            File.WriteAllText(scriptPath, script);

            Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File \"{scriptPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            });

            AppUpdateStatus = "正在重启以完成更新…";
            Environment.Exit(0);
        }
        catch (Exception exception)
        {
            AppUpdateStatus = $"启动更新脚本失败：{exception.Message}";
        }
    }

    [RelayCommand]
    private void OpenReleasePage()
    {
        try
        {
            Process.Start(new ProcessStartInfo(_pendingReleaseUrl) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            AppUpdateStatus = $"打开 Release 页失败：{exception.Message}。地址：{_pendingReleaseUrl}";
        }
    }

    [RelayCommand]
    private void OpenLogs()
    {
        try
        {
            Directory.CreateDirectory(_logger.LogDirectory);
            Process.Start(new ProcessStartInfo
            {
                FileName = _logger.LogDirectory,
                UseShellExecute = true
            });
        }
        catch (Exception exception)
        {
            _shell.SetStatus($"打开日志目录失败：{exception.Message}", StatusKind.Error);
        }
    }

    private void RefreshNxmStatus()
    {
        var status = _nxmRegistrar.GetStatus();
        NxmProtocolSupported = status.Supported;
        NxmProtocolRegistered = status.RegisteredForCurrentExecutable;
        NxmProtocolStatus = !status.Supported
            ? "当前平台不支持 NXM 协议注册。"
            : status.RegisteredForCurrentExecutable
                ? "已注册到当前启动器；浏览器点击 Mod manager download 会回到这里。"
                : string.IsNullOrWhiteSpace(status.CurrentCommand)
                    ? "尚未注册；只能手动粘贴 NXM 链接。"
                    : $"nxm:// 当前由其他程序处理：{status.CurrentCommand}";
    }

    [RelayCommand]
    private void DiscardChanges()
    {
        LoadFromSettings();
        _shell.SetStatus("已撤销未保存的修改。");
    }

    private void LoadFromSettings()
    {
        _loadingSettings = true;
        try
        {
            GamePath = _settings.Current.GamePath ?? string.Empty;
            NexusApiKey = _settings.Current.NexusApiKey;
            NexusDomain = _settings.Current.NexusGameDomain;
            PageSize = _settings.Current.PageSize;
            IncludeAdultMods = _settings.Current.IncludeAdultMods;
            ConfirmBeforeDelete = _settings.Current.ConfirmBeforeDelete;
            PreventMultipleInstances = _settings.Current.PreventMultipleInstances;
            HideUserName = _settings.Current.HideUserName;
            AnonymizeConsole = _settings.Current.AnonymizeConsole;
            var preferences = _settings.Current.SaveCardPreferences;
            SaveArtwork = preferences.Artwork;
            SaveCharacter = preferences.CharacterOverride;
            SaveFont = preferences.LayerFont;
        }
        finally
        {
            _loadingSettings = false;
        }
    }

}
