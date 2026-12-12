using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ModificationsKnown.App.Services;
using ModificationsKnown.Core.Games;
using ModificationsKnown.Core.Diagnostics;
using ModificationsKnown.Core.Mods;
using ModificationsKnown.Core.Nexus;
using ModificationsKnown.Core.Settings;
using ModificationsKnown.Infrastructure.Storage;
using ModificationsKnown.Infrastructure.Windows;

namespace ModificationsKnown.App.ViewModels;

public sealed record HomeChecklistItem(
    int Number,
    string Title,
    string Detail,
    bool IsDone,
    string ActionText,
    string TargetPage)
{
    public bool IsPending => !IsDone;

    public string Marker => IsDone ? "✓" : Number.ToString();
}

public partial class HomeViewModel : ObservableObject, IAsyncPage
{
    private readonly IAppShell _shell;
    private readonly IGameLocator _locator;
    private readonly IModManager _modManager;
    private readonly IGameLauncher _launcher;
    private readonly IAppSettingsService _settings;
    private readonly INexusModsClient _nexus;
    private readonly ActivityLogService _activity;
    private readonly SaveIsolationService _saveIsolation;
    private readonly GameProcessMonitor _processMonitor;
    private readonly NxmProtocolRegistrar _nxmRegistrar;
    private readonly IUserDialogService _dialogs;
    private readonly ModGroupStore _groups;
    private readonly Func<GameInstallation, string?>? _selectedGroup;
    private CancellationToken? _activation;
    private bool _hasPluginsDirectory;
    private DateTimeOffset? _lastLaunchAt;
    private DateTimeOffset _lastAccountCheck;
    private (string? Key, string? Domain) _accountScope;
    private int _accountGeneration;
    private int _modCount;
    private int _refreshGeneration;
    private int _homeGenerationAtInstalledScanStart;

    [ObservableProperty]
    private bool _hasGame;

    [ObservableProperty]
    private string _gameTitle = "尚未检测到游戏";

    [ObservableProperty]
    private string _gameSubtitle = "安装游戏后，启动器会自动找到正式版或试玩版。";

    [ObservableProperty]
    private string _gamePath = "—";

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BepInExShortLabel))]
    private bool _bepInExReady;

    public string BepInExShortLabel => BepInExReady ? "已就绪" : "未安装";

    [ObservableProperty]
    private string _modCountLabel = "0";

    [ObservableProperty]
    private string _enabledCountLabel = "0";

    [ObservableProperty]
    private string _nexusAccountLabel = "账号类型未知";

    [ObservableProperty]
    private string _nexusAccountDetail = "配置 API Key 后可检查";

    [ObservableProperty]
    private bool _nexusConfigured;

    [ObservableProperty]
    private string _lastLaunchLabel = "尚未通过 MK 启动";

    [ObservableProperty]
    private string _saveIsolationLabel = "未检测存档隔离";

    [ObservableProperty]
    private string _saveProfilePath = "—";

    [ObservableProperty]
    private string _dataRoot = "—";

    [ObservableProperty]
    private string _currentGroupLabel = "—";

    [ObservableProperty]
    private bool _isRunning;

    [ObservableProperty]
    private string _runningLabel = "未运行";

    public ObservableCollection<HomeChecklistItem> Checklist { get; } = [];

    public ObservableCollection<ActivityEntry> RecentActivity { get; } = [];

    public bool CanLaunch => _shell.CanLaunch;

    public string LaunchButtonText => _shell.LaunchButtonText;

    public bool IsCloseAction => _shell.IsCloseAction;

    [RelayCommand]
    private Task LaunchGame() => _shell.LaunchGameAsync();

    [RelayCommand]
    private Task ChecklistActionAsync(HomeChecklistItem? item)
    {
        if (item is null) return Task.CompletedTask;

        if (string.Equals(item.TargetPage, "nxm", StringComparison.OrdinalIgnoreCase))
            _shell.NavigateSettings("nxm");
        else if (string.Equals(item.TargetPage, "settings#bepinex", StringComparison.OrdinalIgnoreCase))
            _shell.NavigateSettings("bepinex");
        else
            _shell.NavigateTo(item.TargetPage);

        return Task.CompletedTask;
    }

    public bool HasActivity => RecentActivity.Count > 0;

    public bool HasNoActivity => !HasActivity;

    public HomeViewModel(
        IAppShell shell,
        IGameLocator locator,
        IModManager modManager,
        IGameLauncher launcher,
        IAppSettingsService settings,
        INexusModsClient nexus,
        ActivityLogService activity,
        SaveIsolationService saveIsolation,
        GameProcessMonitor processMonitor,
        NxmProtocolRegistrar nxmRegistrar,
        IUserDialogService dialogs,
        ModGroupStore? groups = null,
        Func<GameInstallation, string?>? selectedGroup = null)
    {
        _groups = groups ?? new();
        _selectedGroup = selectedGroup;
        _shell = shell;
        _locator = locator;
        _modManager = modManager;
        _launcher = launcher;
        _settings = settings;
        _nexus = nexus;
        _activity = activity;
        _saveIsolation = saveIsolation;
        _processMonitor = processMonitor;
        _nxmRegistrar = nxmRegistrar;
        _dialogs = dialogs;
        _shell.Game.Changed += OnGameChanged;
        _shell.ModsChanged += OnModsChanged;
        _activity.Changed += (_, _) => Dispatcher.UIThread.Post(LoadActivity);
        _settings.Changed += (_, _) => Dispatcher.UIThread.Post(OnSettingsChanged);
        _processMonitor.Changed += (_, _) => Dispatcher.UIThread.Post(UpdateRunningState);

        if (_shell is System.ComponentModel.INotifyPropertyChanged notifier)
        {
            notifier.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName is nameof(IAppShell.CanLaunch) or nameof(IAppShell.LaunchButtonText))
                {
                    OnPropertyChanged(nameof(CanLaunch));
                    OnPropertyChanged(nameof(LaunchButtonText));
                    OnPropertyChanged(nameof(IsCloseAction));
                }
            };
        }
    }

    public Task OnActivatedAsync(CancellationToken cancellationToken = default)
    {
        // Shell cancels this token when the page leaves the screen, even after loading finishes.
        _activation = cancellationToken;
        return RefreshCoreAsync(cancellationToken);
    }

    [RelayCommand]
    private Task RefreshAsync() => RefreshCoreAsync(_activation ?? default);

    private Task RefreshCoreAsync(CancellationToken token)
    {
        if (token.IsCancellationRequested) return Task.CompletedTask;
        DataRoot = AppPaths.RootDirectory;
        LoadActivity();
        UpdateAccountScope();
        return Task.WhenAll(RefreshInstallationAsync(token), RefreshNexusAccountAsync(token));
    }

    private Task RefreshInstallationAsync(CancellationToken token, bool forceScan = true)
    {
        var installation = _shell.Game.Selected;
        var sameDirectory = string.Equals(GamePath, installation?.GameDirectory, StringComparison.OrdinalIgnoreCase);
        var scan = forceScan || !sameDirectory || _hasPluginsDirectory != installation?.HasPluginsDirectory;
        if (!sameDirectory) SetModCounts(0, 0);
        _hasPluginsDirectory = installation?.HasPluginsDirectory == true;
        HasGame = installation is not null;
        GameTitle = installation?.DisplayLabel ?? "尚未检测到游戏";
        GameSubtitle = installation is null
            ? "请在设置中添加游戏实例，或安装 Steam 版《未知伤亡》。"
            : $"{installation.Profile.EditionLabel} · {installation.Profile.SteamAppId}";
        GamePath = installation?.GameDirectory ?? "—";
        BepInExReady = installation?.HasBepInEx == true;
        SaveProfilePath = installation is null ? "—" : _saveIsolation.GetProfileDirectory(installation);
        CurrentGroupLabel = installation is null ? "—"
            : _selectedGroup?.Invoke(installation) ?? DescribeCurrentGroup(installation.GameDirectory);
        UpdateLaunchState();
        UpdateRunningState();
        RebuildChecklist();
        return scan ? RefreshModCountsAsync(token) : Task.CompletedTask;
    }

    private async Task RefreshModCountsAsync(CancellationToken token)
    {
        var generation = ++_refreshGeneration;
        IsBusy = true;
        try
        {
            if (_shell.Game.Selected is not { HasPluginsDirectory: true } installation)
            {
                SetModCounts(0, 0);
                return;
            }

            var mods = await _modManager.ScanAsync(installation, token);
            if (generation == _refreshGeneration && !token.IsCancellationRequested)
                SetModCounts(mods.Count, mods.Count(mod => mod.IsEnabled));
        }
        catch (Exception exception)
        {
            if (generation == _refreshGeneration && !token.IsCancellationRequested)
                _shell.SetStatus($"刷新模组统计失败：{exception.Message}", StatusKind.Error);
        }
        finally
        {
            if (generation == _refreshGeneration) IsBusy = false;
        }
    }

    // Installed publishes only its latest scan. A manual scan can finish after Home has started a newer one.
    internal void OnInstalledScanStarted() => _homeGenerationAtInstalledScanStart = _refreshGeneration;

    internal void ApplyModCounts(GameInstallation installation, IReadOnlyList<InstalledMod> mods)
    {
        if (_homeGenerationAtInstalledScanStart != _refreshGeneration || _shell.Game.Selected != installation ||
            !string.Equals(GamePath, installation.GameDirectory, StringComparison.OrdinalIgnoreCase)) return;
        ++_refreshGeneration;
        IsBusy = false;
        SetModCounts(mods.Count, mods.Count(mod => mod.IsEnabled));
    }

    internal void UpdateLaunchState()
    {
        _lastLaunchAt = _settings.Current.LastLaunchAt;
        LastLaunchLabel = FormatLastLaunch(HasGame ? _lastLaunchAt : null);
        SaveIsolationLabel = _shell.Game.Selected is { } game ? DescribeIsolation(game) : "未选择版本";
    }

    private void OnSettingsChanged()
    {
        if (_activation is not { IsCancellationRequested: false } token) return;
        if (_lastLaunchAt != _settings.Current.LastLaunchAt) UpdateLaunchState();
        if (UpdateAccountScope()) _ = RefreshNexusAccountAsync(token);
    }

    private void UpdateRunningState()
    {
        if (_shell.Game.Selected is not { } installation)
        {
            IsRunning = false;
            RunningLabel = "未运行";
            return;
        }

        var count = _processMonitor.Count(installation);
        IsRunning = count > 0;
        RunningLabel = count switch
        {
            0 => "未运行",
            1 => "运行中",
            _ => $"运行中 · {count} 个进程"
        };
    }

    private void LoadActivity()
    {
        RecentActivity.Clear();
        foreach (var entry in _activity.Recent(4))
            RecentActivity.Add(entry);
        OnPropertyChanged(nameof(HasActivity));
        OnPropertyChanged(nameof(HasNoActivity));
    }

    private void SetModCounts(int total, int enabled)
    {
        _modCount = total;
        ModCountLabel = total.ToString();
        EnabledCountLabel = enabled.ToString();
        UpdateStep(ModStep());
    }

    private void UpdateStep(HomeChecklistItem step)
    {
        var index = step.Number - 1;
        if (index == Checklist.Count) Checklist.Add(step);
        else if (index < Checklist.Count && Checklist[index] != step) Checklist[index] = step;
    }

    private HomeChecklistItem ModStep() => new(5, "安装第一个模组",
        _modCount > 0 ? $"已安装 {_modCount} 个包" : "到模组发现浏览，或把压缩包拖进窗口",
        _modCount > 0, "去模组发现", "discover");

    private HomeChecklistItem AccountStep() => new(3, "配置 Nexus API Key",
        NexusConfigured ? NexusAccountDetail : "浏览可匿名，查看文件和下载需要 API Key",
        NexusConfigured, "去设置", "settings");

    private void RebuildChecklist()
    {
        UpdateStep(new(1, "选择游戏版本",
            HasGame ? GameTitle : "在设置中添加游戏实例",
            HasGame, "去设置", "settings"));
        UpdateStep(new(2, "安装 BepInEx",
            BepInExReady ? "BepInEx 已就绪" : "在设置的版本列表里点 ⋯ 安装",
            BepInExReady, "去安装", "settings#bepinex"));
        UpdateStep(AccountStep());

        var nxmStatus = _nxmRegistrar.GetStatus();
        var nxmRegistered = nxmStatus.RegisteredForCurrentExecutable;
        UpdateStep(new(4, "注册 NXM 链接",
            nxmRegistered
                ? "NXM 已注册，浏览器下载可自动接管"
                : nxmStatus.Supported
                    ? "免费账号下载模组需要；注册后可接收浏览器下载"
                    : "当前平台不支持 NXM 协议",
            nxmRegistered || !nxmStatus.Supported,
            "去注册",
            "nxm"));

        UpdateStep(ModStep());
    }

    private string DescribeIsolation(GameInstallation installation)
    {
        if (!OperatingSystem.IsWindows()) return "非 Windows：跳过存档隔离";

        var live = _saveIsolation.GetLiveSaveDirectory();
        var profile = _saveIsolation.GetProfileDirectory(installation);
        try
        {
            if (!Directory.Exists(live)) return "首次启动时创建存档隔离";
            var info = new DirectoryInfo(live);
            if (!info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return "当前存档目录未隔离";

            var target = info.LinkTarget;
            if (string.IsNullOrWhiteSpace(target)) return "存档链接不可读";
            return string.Equals(
                Path.GetFullPath(target).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(profile).TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase)
                ? "已隔离到当前版本"
                : "存档链接指向其他版本";
        }
        catch
        {
            return "存档链接状态未知";
        }
    }

    private string DescribeCurrentGroup(string gameDirectory)
    {
        try
        {
            var groups = _groups.Get(gameDirectory);
            return groups.FirstOrDefault(group => group.IsDefault)?.Name
                   ?? groups.FirstOrDefault()?.Name
                   ?? "未创建";
        }
        catch
        {
            return "未创建";
        }
    }

    private static string FormatLastLaunch(DateTimeOffset? timestamp)
    {
        if (timestamp is null) return "尚未通过 MK 启动";

        var delta = DateTimeOffset.Now - timestamp.Value;
        if (delta < TimeSpan.FromMinutes(1)) return "刚刚启动";
        if (delta < TimeSpan.FromHours(1)) return $"{(int)delta.TotalMinutes} 分钟前启动";
        if (delta < TimeSpan.FromDays(1)) return $"{(int)delta.TotalHours} 小时前启动";
        if (delta < TimeSpan.FromDays(2)) return "昨天启动";
        return timestamp.Value.ToLocalTime().ToString("MM-dd HH:mm") + " 启动";
    }

    [RelayCommand]
    private void GoTo(string page) => _shell.NavigateTo(page);

    private bool UpdateAccountScope()
    {
        var scope = (_settings.Current.NexusApiKey, _settings.Current.NexusGameDomain);
        if (_accountScope == scope) return false;
        _accountScope = scope;
        _lastAccountCheck = default;
        ++_accountGeneration;
        NexusConfigured = !string.IsNullOrWhiteSpace(scope.NexusApiKey);
        NexusAccountLabel = NexusConfigured ? "账号类型未知" : "未配置";
        NexusAccountDetail = NexusConfigured ? "正在查询账号…" : "配置 API Key 后可显示普通 / Premium";
        UpdateStep(AccountStep());
        return true;
    }

    private async Task RefreshNexusAccountAsync(CancellationToken token)
    {
        if (!NexusConfigured || DateTimeOffset.UtcNow - _lastAccountCheck < TimeSpan.FromMinutes(5)) return;
        var generation = ++_accountGeneration;
        try
        {
            var status = await _nexus.GetAccountStatusAsync(token);
            if (generation != _accountGeneration || token.IsCancellationRequested) return;
            NexusAccountLabel = status.TierLabel;
            NexusAccountDetail = status.IsPremium
                ? "Premium · 可直接生成下载链接"
                : $"普通账号 · {status.QuotaLabel}";
        }
        catch (Exception exception)
        {
            if (generation != _accountGeneration || token.IsCancellationRequested) return;
            NexusAccountLabel = "未知";
            NexusAccountDetail = $"账号查询失败：{exception.Message}";
        }
        _lastAccountCheck = DateTimeOffset.UtcNow;
        UpdateStep(AccountStep());
    }

    [RelayCommand]
    private async Task OpenFolderAsync()
    {
        if (_shell.Game.Selected is not { } installation)
        {
            _shell.SetStatus("尚未选择游戏安装。", StatusKind.Warning);
            return;
        }

        var result = await _launcher.OpenGameFolderAsync(installation);
        _shell.SetStatus(result.Message, result.Success ? StatusKind.Success : StatusKind.Error);
    }

    [RelayCommand]
    private async Task RefreshGameAsync()
    {
        var generation = _refreshGeneration;
        await _shell.RefreshGameAsync();
        // Re-detection can leave the installation unchanged while files inside plugins changed.
        if (generation == _refreshGeneration) await RefreshAsync();
    }

    private void OnModsChanged(IReadOnlyCollection<string> packages)
    {
        if (_activation is not { IsCancellationRequested: false } token) return;
        var target = _shell.Game.Selected;
        void RefreshCounts()
        {
            if (!token.IsCancellationRequested && target == _shell.Game.Selected)
                _ = RefreshModCountsAsync(token);
        }
        if (Dispatcher.UIThread.CheckAccess()) RefreshCounts();
        else Dispatcher.UIThread.Post(RefreshCounts);
    }

    private void OnGameChanged(object? sender, EventArgs e)
    {
        if (_activation is { IsCancellationRequested: false } token)
            _ = RefreshInstallationAsync(token, forceScan: false);
    }
}
