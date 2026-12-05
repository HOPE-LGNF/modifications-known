using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ModificationsKnown.App.Services;
using ModificationsKnown.Core.Common;
using ModificationsKnown.Core.Diagnostics;
using ModificationsKnown.Core.Games;
using ModificationsKnown.Infrastructure.Saves;

namespace ModificationsKnown.App.ViewModels;

public sealed record SaveFileRow(string RelativePath, string SizeLabel, string Format, string Detail, string UpdatedLabel);

public sealed record SaveGroupRow(string Id, string Name, bool IsActive, IReadOnlyList<SaveFileRow> Files,
    IAsyncRelayCommand SwitchCommand)
{
    public bool IsEmpty => IsActive && Files.Count == 0;
    public string CountLabel => $"{Files.Count} 个存档";
}

public partial class SaveInstanceItem : ObservableObject
{
    internal SaveInstanceItem(SavesViewModel page, GameInstallation installation, InstanceSaveProfile profile,
        SaveGroupSnapshot? groups, bool needsRecovery = false)
    {
        Installation = installation;
        ProfilePath = profile.Path;
        Exists = profile.Snapshot.Exists;
        Edition = profile.Snapshot.Edition;
        Notice = profile.Snapshot.Notice;
        IsLive = profile.IsLive == true;
        IsLiveUnknown = profile.IsLive is null;
        NeedsRecovery = needsRecovery;
        ActiveId = groups?.ActiveId;
        var files = profile.Snapshot.Files.Select(f => new SaveFileRow(f.RelativePath, FormatSize(f.Length), f.Format,
            f.Detail, f.Modified.ToString("yyyy-MM-dd HH:mm"))).ToArray();
        Groups = groups?.Groups.OrderByDescending(g => g.Id == ActiveId)
            .Select(g => new SaveGroupRow(g.Id, g.Name, g.Id == ActiveId, g.Id == ActiveId ? files : [],
                new AsyncRelayCommand(() => page.SwitchAsync(this, g))))
            .ToArray() ?? [];
        OpenCommand = new AsyncRelayCommand(() => page.OpenAsync(this));
        BackupCommand = new AsyncRelayCommand(() => page.BackupAsync(this));
        CreateCommand = new AsyncRelayCommand(() => page.CreateAsync(this, archive: false));
        ArchiveCommand = new AsyncRelayCommand(() => page.CreateAsync(this, archive: true));
        RecoverCommand = new AsyncRelayCommand(() => page.RecoverAsync(this));
    }

    public GameInstallation Installation { get; }
    public string Name => Installation.DisplayLabel;
    public string ProfilePath { get; }
    public bool Exists { get; }
    public string Edition { get; }
    public string Notice { get; }
    public bool IsLive { get; }
    public bool IsLiveUnknown { get; }
    public bool NeedsRecovery { get; }
    public string? ActiveId { get; }
    public IReadOnlyList<SaveGroupRow> Groups { get; }
    public bool HasGroups => Groups.Count > 0;

    [ObservableProperty] private bool _isCurrent;
    [ObservableProperty] private bool _isRunning;

    public IAsyncRelayCommand OpenCommand { get; }
    public IAsyncRelayCommand BackupCommand { get; }
    public IAsyncRelayCommand CreateCommand { get; }
    public IAsyncRelayCommand ArchiveCommand { get; }
    public IAsyncRelayCommand RecoverCommand { get; }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024m:0.#} KB",
        _ => $"{bytes / 1024m / 1024m:0.#} MB"
    };
}

public partial class SavesViewModel : ObservableObject, IAsyncPage
{
    private readonly IAppShell _shell;
    private readonly ISaveProfileSource _profiles;
    private readonly ISaveGroupStore _groups;
    private readonly IUserDialogService _dialogs;
    private readonly IFilePickerService _filePicker;
    private readonly IAppLogger _logger;
    private readonly GameProcessMonitor _processMonitor;
    private readonly SaveOperationGate _operationGate;
    private CancellationTokenSource? _refresh;
    private CancellationToken _activation;
    private bool _hasActivated;
    private bool _manualFeedback;
    private string? _selectedPath;

    public event Action? SelectedInstanceChanged;

    [ObservableProperty] private string _emptyMessage = string.Empty;
    [ObservableProperty] private bool _isRefreshing;
    [ObservableProperty] private bool _anyRunning;

    public SavesViewModel(IAppShell shell, SaveIsolationService saveIsolation, IUserDialogService dialogs,
        IFilePickerService filePicker, IAppLogger logger, GameProcessMonitor processMonitor, SaveOperationGate? operationGate = null)
        : this(shell, new SaveProfileSource(saveIsolation), dialogs, filePicker, logger, processMonitor, operationGate) { }

    public SavesViewModel(IAppShell shell, ISaveProfileSource profiles, IUserDialogService dialogs,
        IFilePickerService filePicker, IAppLogger logger, GameProcessMonitor processMonitor,
        SaveOperationGate? operationGate = null, ISaveGroupStore? groups = null)
    {
        _shell = shell;
        _profiles = profiles;
        _groups = groups ?? new SaveGroupStore();
        _dialogs = dialogs;
        _filePicker = filePicker;
        _logger = logger;
        _processMonitor = processMonitor;
        _operationGate = operationGate ?? new();
        _shell.Game.Changed += (_, _) => Dispatcher.UIThread.Post(OnGameChanged);
        _processMonitor.Changed += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (_hasActivated && !_activation.IsCancellationRequested) _ = ScanAsync(_activation);
        });
    }

    public ObservableCollection<SaveInstanceItem> Instances { get; } = [];

    public Task OnActivatedAsync(CancellationToken cancellationToken = default)
    {
        _activation = cancellationToken;
        _hasActivated = true;
        return ScanAsync(cancellationToken);
    }

    private void OnGameChanged()
    {
        PinSelection();
        if (_hasActivated && !_activation.IsCancellationRequested &&
            (Instances.Count != _shell.Game.Installations.Count || Instances.Any(i => !_shell.Game.Installations.Contains(i.Installation))))
            _ = ScanAsync(_activation);
    }

    private void PinSelection()
    {
        SaveInstanceItem? current = null;
        foreach (var item in Instances)
        {
            item.IsCurrent = item.Installation == _shell.Game.Selected;
            if (item.IsCurrent) current = item;
        }
        if (current is not null && Instances[0] != current) Instances.Move(Instances.IndexOf(current), 0);
        var path = _shell.Game.Selected?.GameDirectory;
        if (string.Equals(_selectedPath, path, StringComparison.OrdinalIgnoreCase)) return;
        _selectedPath = path;
        SelectedInstanceChanged?.Invoke();
    }

    [RelayCommand]
    private Task RefreshAsync()
    {
        _manualFeedback = true;
        _shell.ReportProgress("正在刷新存档…");
        return ScanAsync();
    }

    private async Task ScanAsync(CancellationToken cancellationToken = default)
    {
        _refresh?.Cancel();
        using var current = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _refresh = current;
        var installations = _shell.Game.Installations.ToArray();
        IsRefreshing = true;
        if (Instances.Count == 0 && installations.Length > 0) EmptyMessage = "正在读取存档…";
        try
        {
            var manual = _manualFeedback;
            var rows = await Task.Run(() => installations.Select(i => ReadRow(i, current.Token, manual)).ToArray(), current.Token);
            if (_refresh != current || current.IsCancellationRequested) return;
            Instances.Clear();
            foreach (var row in rows)
            {
                row.IsRunning = _processMonitor.IsRunning(row.Installation);
                Instances.Add(row);
            }
            AnyRunning = rows.Any(row => row.IsRunning);
            PinSelection();
            EmptyMessage = rows.Length == 0 ? "还没有添加游戏版本。先在设置中添加实例。" : string.Empty;
            if (_manualFeedback)
            {
                var count = rows.Sum(i => i.Groups.Sum(g => g.Files.Count));
                var warnings = rows.Count(i => i.Notice.Length > 0 || i.IsLiveUnknown);
                _logger.Info($"存档扫描完成，实例 {rows.Length}，存档 {count}，读取提示 {warnings}。");
                _shell.SetStatus(warnings == 0 ? $"已刷新，共 {count} 个存档。" : $"已刷新，{warnings} 个实例有读取提示。",
                    warnings == 0 ? StatusKind.Success : StatusKind.Warning);
                _manualFeedback = false;
            }
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (_refresh != current) return;
            _logger.Warn($"读取存档失败（{exception.GetType().Name}）。");
            EmptyMessage = "无法完成存档扫描。";
            if (_manualFeedback) _shell.SetStatus(EmptyMessage, StatusKind.Error);
            _manualFeedback = false;
        }
        finally
        {
            if (_refresh == current)
            {
                _refresh = null;
                IsRefreshing = false;
                if (_manualFeedback && current.IsCancellationRequested)
                {
                    _shell.SetStatus("存档刷新已取消。", StatusKind.Info);
                    _manualFeedback = false;
                }
            }
        }
    }

    private SaveInstanceItem ReadRow(GameInstallation installation, CancellationToken token, bool manual)
    {
        token.ThrowIfCancellationRequested();
        var path = string.Empty;
        try
        {
            path = _profiles.GetProfileDirectory(installation);
            var groups = _groups.List(path, token);
            var profile = _profiles.Read(installation, token);
            var latest = _groups.List(path, token);
            if (latest.ActiveId != groups.ActiveId) throw new IOException("读取期间存档组已切换。");
            if (manual)
                _logger.Debug($"存档扫描：{installation.Profile.EditionLabel}，目录存在={profile.Snapshot.Exists}，" +
                    $"组数={latest.Groups.Count}，识别存档={profile.Snapshot.Files.Count}，读取提示={profile.Snapshot.Notice.Length > 0}。");
            return new(this, installation, profile, latest);
        }
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
        {
            var recover = e is SaveGroupRecoveryRequiredException;
            var notice = recover ? "上次存档组切换未完成，可在关闭游戏后恢复。" : "此实例的存档目录或存档组无法读取，请刷新重试。";
            if (manual) _logger.Warn($"读取{installation.Profile.EditionLabel}存档失败（{e.GetType().Name}）。");
            return new(this, installation, new(path, recover ? _profiles.IsLive(path) : null,
                new(installation.Profile.EditionLabel, [], notice, false)), null, recover);
        }
    }

    internal Task OpenAsync(SaveInstanceItem item)
    {
        if (!IsCurrentRow(item)) return Task.CompletedTask;
        try
        {
            if (Directory.Exists(item.ProfilePath)) Process.Start(new ProcessStartInfo(item.ProfilePath) { UseShellExecute = true });
            else _shell.SetStatus("该实例还没有存档目录。", StatusKind.Info);
        }
        catch (Exception exception) { _shell.SetStatus($"打开存档目录失败：{exception.Message}", StatusKind.Error); }
        return Task.CompletedTask;
    }

    internal async Task CreateAsync(SaveInstanceItem item, bool archive)
    {
        if (!IsCurrentRow(item) || !item.HasGroups) return;
        var selection = _shell.Game.Selected;
        var name = await _dialogs.PromptAsync(archive ? "归档并新建存档组" : "新建存档组", archive
            ? $"输入新组名称。切换后可选择原存档组，继续使用「{item.Name}」的旧存档。"
            : $"为「{item.Name}」新建一个空组，稍后可手动切换。", watermark: "存档组名称");
        if (string.IsNullOrWhiteSpace(name)) return;
        await RunForRowAsync(item, selection, () =>
        {
            var created = _groups.Create(item.ProfilePath, name.Trim());
            if (!archive) return $"已新建存档组「{name.Trim()}」。";
            var newGroup = created.Groups[^1];
            try { _groups.Switch(item.ProfilePath, newGroup.Id, item.ActiveId!); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                throw new InvalidOperationException($"新组「{newGroup.Name}」已创建，旧组已保留。{e.Message} " +
                    "刷新后可点“切换到此组”重试；如有未完成的切换，请先点“恢复未完成的切换”。", e);
            }
            return $"原组已归档，已切换到「{newGroup.Name}」。";
        });
    }

    internal Task SwitchAsync(SaveInstanceItem item, SaveGroup group) => RunForRowAsync(item, _shell.Game.Selected, () =>
    {
        _groups.Switch(item.ProfilePath, group.Id, item.ActiveId!);
        return $"「{item.Name}」已切换到存档组「{group.Name}」。";
    });

    internal Task RecoverAsync(SaveInstanceItem item) => RunForRowAsync(item, _shell.Game.Selected, () =>
    {
        _groups.Recover(item.ProfilePath);
        return "已恢复上次未完成的存档组切换。";
    });

    internal async Task BackupAsync(SaveInstanceItem item)
    {
        if (!IsCurrentRow(item)) return;
        if (!item.Exists)
        {
            _shell.SetStatus("此实例还没有可备份的工作目录。", StatusKind.Info);
            return;
        }
        var selection = _shell.Game.Selected;
        var folder = await _filePicker.PickBackupFolderAsync();
        if (string.IsNullOrWhiteSpace(folder)) return;
        await RunForRowAsync(item, selection, () =>
        {
            var target = Path.Combine(folder, $"{PathSafety.GetSafeFileName(item.Name)}-{DateTime.Now:yyyyMMdd-HHmmss}");
            if (_profiles.ManagedProfilesRoot is { } root && PathSafety.IsWithinDirectory(target, root))
                throw new InvalidOperationException("请选择托管存档目录以外的位置保存备份。");
            using var held = SaveGroupStore.AcquireOperationLock(item.ProfilePath);
            if (_groups.List(item.ProfilePath).ActiveId != item.ActiveId)
                throw new InvalidOperationException("当前存档组已变更，请重新选择。");
            var copied = SaveProfileBackup.Copy(item.ProfilePath, target);
            return $"已备份当前存档组和实例公共文件，共 {copied} 个文件。";
        });
    }

    private bool IsCurrentRow(SaveInstanceItem item)
    {
        if (Instances.Contains(item) && _shell.Game.Installations.Contains(item.Installation)) return true;
        _shell.SetStatus("实例列表已变更，请重新选择存档。", StatusKind.Warning);
        return false;
    }

    private async Task RunForRowAsync(SaveInstanceItem item, GameInstallation? originalSelection, Func<string> operation)
    {
        if (!IsCurrentRow(item)) return;
        if (originalSelection != _shell.Game.Selected || IsRefreshing)
        {
            _shell.SetStatus("页面正在更新，请重新选择存档组。", StatusKind.Warning);
            return;
        }
        var lease = _operationGate.TryEnter();
        if (lease is null)
        {
            _shell.SetStatus("游戏正在启动或其他存档操作尚未完成，请稍后重试。", StatusKind.Warning);
            return;
        }
        var installations = _shell.Game.Installations.ToArray();
        try
        {
            var message = await Task.Run(() =>
            {
                if (GameProcessMonitor.IsAnyRunningNow(installations)) throw new InvalidOperationException("游戏正在运行，请关闭后操作。");
                var path = _profiles.GetProfileDirectory(item.Installation);
                if (!string.Equals(Path.GetFullPath(path), Path.GetFullPath(item.ProfilePath),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new InvalidOperationException("实例的存档目录已变更，请刷新。");
                if (_profiles.IsLive(path) is not bool live || live != item.IsLive)
                    throw new InvalidOperationException("游戏存档链接状态已变更或无法确认，请刷新。");
                if (!item.NeedsRecovery && _groups.List(path).ActiveId != item.ActiveId)
                    throw new InvalidOperationException("当前存档组已变更，请重新选择。");
                return operation();
            });
            _shell.SetStatus(message, StatusKind.Success);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _shell.SetStatus($"存档操作未完成：{e.Message}", e is InvalidOperationException ? StatusKind.Warning : StatusKind.Error);
        }
        finally { lease.Dispose(); }
        await ScanAsync(_activation);
    }
}
