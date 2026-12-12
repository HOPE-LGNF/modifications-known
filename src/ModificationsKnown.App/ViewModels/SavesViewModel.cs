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

public sealed class SaveGroupRow(SaveGroup group, bool active) : ObservableObject
{
    private SaveProfileSnapshot? _snapshot;
    public string Id => group.Id;
    public string Name => group.Name;
    public bool IsActive => active;
    public string DisplayName => IsActive ? $"{Name} · 使用中" : Name;
    public string? RenameToolTip => Id == SaveGroupStore.DefaultId ? "默认组名称固定，始终保留" : null;
    public string? DeleteToolTip => RenameToolTip ?? (IsActive ? "请先切换到其他组，再删除此组" : null);
    public IReadOnlyList<SaveCardRow> Files { get; private set; } = [];
    public bool IsLoading => _snapshot is null;
    public bool IsEmpty => _snapshot is { Files.Count: 0, Notice.Length: 0 };
    public int FileCount => _snapshot?.Files.Count ?? 0;
    public string CountLabel => IsLoading ? "正在读取…" : $"{FileCount} 个存档文件";
    public string Notice => IsActive ? string.Empty : _snapshot?.Notice ?? string.Empty;

    internal SaveGroupRow(SaveGroup group, SaveGroupRow previous) : this(group, previous.IsActive)
    {
        _snapshot = previous._snapshot;
        Files = previous.Files;
    }

    internal void SetSnapshot(SaveProfileSnapshot snapshot)
    {
        _snapshot = snapshot;
        Files = SaveCardRow.FromFiles(snapshot.Files);
        OnPropertyChanged(string.Empty);
    }
}

public partial class SaveInstanceItem : ObservableObject
{
    private readonly SavesViewModel _page;
    private SaveGroupRow? _selectedSaveGroup;
    private CancellationTokenSource? _previewRead;

    internal SaveInstanceItem(SavesViewModel page, GameInstallation installation, InstanceSaveProfile profile,
        SaveGroupSnapshot? groups, bool needsRecovery = false, SaveInstanceItem? previous = null)
    {
        _page = page;
        Installation = installation;
        Profile = profile;
        NeedsRecovery = needsRecovery;
        Catalog = groups;
        // Only catalog edits preserve file contents. Keep completed snapshots, never a pending preview task.
        var cached = previous?.Groups.ToDictionary(g => g.Id);
        Groups = groups?.Groups.OrderByDescending(g => g.Id == groups.ActiveId)
            .Select(g => cached is not null && cached.TryGetValue(g.Id, out var old) && old.Notice.Length == 0
                ? new SaveGroupRow(g, old) : new SaveGroupRow(g, g.Id == groups.ActiveId)).ToArray() ?? [];
        ActiveGroup = Groups.FirstOrDefault();
        if (ActiveGroup is { IsLoading: true }) ActiveGroup.SetSnapshot(profile.Snapshot);
        _selectedSaveGroup = ActiveGroup;
        OpenCommand = new AsyncRelayCommand(() => page.OpenAsync(this));
        BackupCommand = new AsyncRelayCommand(() => page.BackupAsync(this));
        CreateCommand = new AsyncRelayCommand(() => page.CreateAsync(this));
        UseSelectedSaveGroupCommand = new AsyncRelayCommand(() => page.SwitchAsync(this), () => SelectedSaveGroup is { IsActive: false });
        RenameSaveGroupCommand = new AsyncRelayCommand(() => page.RenameAsync(this), () => SelectedSaveGroup is { RenameToolTip: null });
        DeleteSaveGroupCommand = new AsyncRelayCommand(() => page.DeleteAsync(this), () => SelectedSaveGroup is { DeleteToolTip: null });
        RestoreArchivedGroupCommand = new AsyncRelayCommand(() => page.RestoreArchivedAsync(this), () => HasArchivedGroups);
        RecoverCommand = new AsyncRelayCommand(() => page.RecoverAsync(this));
    }

    public GameInstallation Installation { get; }
    public string Name => Installation.DisplayLabel;
    internal InstanceSaveProfile Profile { get; }
    public string ProfilePath => Profile.Path;
    public bool Exists => Profile.Snapshot.Exists;
    public string Edition => Profile.Snapshot.Edition;
    public string Notice => Profile.Snapshot.Notice;
    public bool IsLive => Profile.IsLive == true;
    public bool IsLiveUnknown => Profile.IsLive is null;
    public bool NeedsRecovery { get; }
    internal SaveGroupSnapshot? Catalog { get; }
    public string? ActiveId => Catalog?.ActiveId;
    public SaveGroupRow? ActiveGroup { get; }
    public IReadOnlyList<SaveGroupRow> Groups { get; }
    public bool HasGroups => Groups.Count > 0;
    public bool HasArchivedGroups => Catalog?.Archived.Count > 0;
    internal string? SelectAfterRefresh { get; set; }
    public Task PreviewTask { get; private set; } = Task.CompletedTask;
    public SaveGroupRow? SelectedSaveGroup
    {
        get => _selectedSaveGroup;
        set
        {
            if (value is null || !Groups.Contains(value) || !SetProperty(ref _selectedSaveGroup, value)) return;
            CancelPreview();
            SelectAfterRefresh = null;
            UseSelectedSaveGroupCommand.NotifyCanExecuteChanged();
            RenameSaveGroupCommand.NotifyCanExecuteChanged();
            DeleteSaveGroupCommand.NotifyCanExecuteChanged();
            PreviewTask = value.IsLoading ? ReadPreviewAsync(value) : Task.CompletedTask;
        }
    }

    internal void CancelPreview() => _previewRead?.Cancel();

    private async Task ReadPreviewAsync(SaveGroupRow group)
    {
        using var read = CancellationTokenSource.CreateLinkedTokenSource(_page.ActivationToken);
        _previewRead = read;
        try
        {
            var snapshot = await _page.ReadPreviewAsync(this, group, read.Token);
            if (!read.IsCancellationRequested && SelectedSaveGroup == group) group.SetSnapshot(snapshot);
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        finally { if (_previewRead == read) _previewRead = null; }
    }

    [ObservableProperty] private bool _isCurrent;
    [ObservableProperty] private bool _isRunning;

    public IAsyncRelayCommand OpenCommand { get; }
    public IAsyncRelayCommand BackupCommand { get; }
    public IAsyncRelayCommand CreateCommand { get; }
    public IAsyncRelayCommand UseSelectedSaveGroupCommand { get; }
    public IAsyncRelayCommand RenameSaveGroupCommand { get; }
    public IAsyncRelayCommand DeleteSaveGroupCommand { get; }
    public IAsyncRelayCommand RestoreArchivedGroupCommand { get; }
    public IAsyncRelayCommand RecoverCommand { get; }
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
    private TaskCompletionSource? _writeCompleted;
    private CancellationToken _activation;
    private bool _hasActivated;
    private bool _manualFeedback;
    private string? _selectedPath;

    internal CancellationToken ActivationToken => _activation;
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
        InitializeDisplayPreferences();
        _profiles = profiles;
        _groups = groups ?? new SaveGroupStore();
        _dialogs = dialogs;
        _filePicker = filePicker;
        _logger = logger;
        _processMonitor = processMonitor;
        _operationGate = operationGate ?? new();
        _shell.Game.Changed += (_, _) => Dispatcher.UIThread.Post(OnGameChanged);
        _processMonitor.Changed += (_, _) => Dispatcher.UIThread.Post(OnProcessesChanged);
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
        if (_hasActivated && !_activation.IsCancellationRequested && InstallationsChanged()) _ = ScanAsync(_activation);
    }

    private bool InstallationsChanged() => Instances.Count != _shell.Game.Installations.Count ||
        Instances.Any(i => !_shell.Game.Installations.Contains(i.Installation));

    private void OnProcessesChanged()
    {
        if (!_hasActivated || _activation.IsCancellationRequested) return;
        // A launch can move the shared link away from the old live profile. An exit can leave new files.
        var affected = Instances.Where(row => row.IsRunning || _processMonitor.IsRunning(row.Installation)).ToList();
        UpdateRunningState();
        if (affected.Count == 0 || IsRefreshing || _writeCompleted is not null)
        {
            _ = ScanAsync(_activation);
            return;
        }
        var targets = affected.Union(Instances.Where(row => row.IsLive || row.IsLiveUnknown));
        _ = ScanAsync(_activation, targets.Select(row => row.Installation).ToArray());
    }

    private void UpdateRunningState()
    {
        foreach (var row in Instances) row.IsRunning = _processMonitor.IsRunning(row.Installation);
        AnyRunning = Instances.Any(row => row.IsRunning);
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
        return ScanAsync(_activation);
    }

    private void ReplaceRow(SaveInstanceItem old, SaveInstanceItem row)
    {
        var id = old.SelectAfterRefresh ?? old.SelectedSaveGroup?.Id;
        old.CancelPreview();
        row.IsCurrent = old.IsCurrent;
        row.IsRunning = old.IsRunning;
        row.SelectedSaveGroup = row.Groups.FirstOrDefault(g => g.Id == id);
        Instances[Instances.IndexOf(old)] = row;
    }

    private async Task ScanAsync(CancellationToken cancellationToken, GameInstallation[]? affected = null)
    {
        _refresh?.Cancel();
        using var current = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _refresh = current;
        if (affected is not null && InstallationsChanged()) affected = null;
        var installations = _shell.Game.Installations.ToArray();
        IsRefreshing = true;
        if (Instances.Count == 0 && installations.Length > 0) EmptyMessage = "正在读取存档…";
        try
        {
            // A full refresh requested during a write owns the next read, after the lock is released.
            if (_writeCompleted is { } write) await write.Task.WaitAsync(current.Token);
            var manual = _manualFeedback;
            var rows = await Task.Run(() => (affected ?? installations).Select(i => ReadRow(i, current.Token, manual)).ToArray(), current.Token);
            if (_refresh != current || current.IsCancellationRequested) return;
            if (!installations.SequenceEqual(_shell.Game.Installations))
            {
                await ScanAsync(_activation);
                return;
            }
            if (affected is not null)
            {
                foreach (var row in rows) ReplaceRow(Instances.First(i => i.Installation == row.Installation), row);
            }
            else
            {
                var previews = Instances.ToDictionary(i => i.Installation, i => i.SelectAfterRefresh ?? i.SelectedSaveGroup?.Id);
                foreach (var old in Instances) old.CancelPreview();
                Instances.Clear();
                foreach (var row in rows)
                {
                    Instances.Add(row);
                    if (previews.TryGetValue(row.Installation, out var id))
                        row.SelectedSaveGroup = row.Groups.FirstOrDefault(g => g.Id == id);
                }
            }
            UpdateRunningState();
            PinSelection();
            EmptyMessage = rows.Length == 0 ? "还没有添加游戏版本。先在设置中添加实例。" : string.Empty;
            if (_manualFeedback)
            {
                while (rows.Any(row => !row.PreviewTask.IsCompleted))
                {
                    await Task.WhenAll(rows.Select(row => row.PreviewTask));
                    if (_refresh != current || current.IsCancellationRequested) return;
                }
                var count = rows.Sum(i => i.SelectedSaveGroup?.FileCount ?? 0);
                var warnings = rows.Count(i => i.Notice.Length > 0 || i.IsLiveUnknown || i.SelectedSaveGroup?.Notice.Length > 0);
                _logger.Info($"存档扫描完成，实例 {rows.Length}，预览存档 {count}，读取提示 {warnings}。");
                _shell.SetStatus(warnings == 0 ? $"已刷新，所选组共 {count} 个存档文件。" : $"已刷新，{warnings} 个实例有读取提示。",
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
            groups.EnsureCurrent(latest);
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

    internal Task<SaveProfileSnapshot> ReadPreviewAsync(SaveInstanceItem item, SaveGroupRow group, CancellationToken token) => Task.Run(() =>
    {
        try
        {
            item.Catalog!.EnsureCurrent(_groups.List(item.ProfilePath, token));
            var snapshot = _profiles.ReadArchive(item.Installation, item.ProfilePath, group.Id, token);
            // A switch away and back can have the same active id but a different archive.
            item.Catalog!.EnsureCurrent(_groups.List(item.ProfilePath, token));
            return snapshot;
        }
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
        {
            return new(item.Edition, [], "无法读取此组的预览，请刷新后重试。", false);
        }
    }, token);

    internal async Task OpenAsync(SaveInstanceItem item)
    {
        if (!IsCurrentRow(item) || item.ActiveGroup is not { } active) return;
        var selection = _shell.Game.Selected;
        if (!await _dialogs.ConfirmAsync("打开活动组的工作目录", $"「{item.Name}」正在使用「{active.Name}」。\n{item.ProfilePath}", "打开目录")) return;
        if (!IsCurrentRow(item) || selection != _shell.Game.Selected) return;
        try
        {
            item.Catalog!.EnsureCurrent(_groups.List(item.ProfilePath));
            if (SaveGroupPath.DirectoryPresent(item.ProfilePath)) Process.Start(new ProcessStartInfo(item.ProfilePath) { UseShellExecute = true });
            else _shell.SetStatus("该实例还没有存档目录。", StatusKind.Info);
        }
        catch (Exception exception) { _shell.SetStatus($"打开存档目录失败：{exception.Message}", StatusKind.Error); }
    }

    internal async Task CreateAsync(SaveInstanceItem item)
    {
        if (!IsCurrentRow(item) || item.ActiveGroup is not { } active) return;
        var selection = _shell.Game.Selected;
        var n = item.Groups.Count + 1;
        while (item.Groups.Any(g => g.Name == $"组 {n}")) n++;
        var name = await _dialogs.PromptAsync("新建存档组", $"为「{item.Name}」创建空组。创建后可预览新组，游戏继续使用「{active.Name}」及本实例的公共配置。",
            $"组 {n}", "存档组名称");
        if (string.IsNullOrWhiteSpace(name)) return;
        await RunForRowAsync(item, selection, () =>
        {
            var catalog = _groups.Create(item.ProfilePath, name, item.Catalog!);
            var group = catalog.Groups[^1];
            return new($"已创建「{group.Name}」。点击“切换到此组”即可使用。", SaveChange.Created, catalog, group.Id);
        });
    }

    internal Task SwitchAsync(SaveInstanceItem item)
    {
        if (!IsCurrentRow(item) || item.SelectedSaveGroup is not { IsActive: false } group) return Task.CompletedTask;
        return RunForRowAsync(item, _shell.Game.Selected, () =>
        {
            _groups.Switch(item.ProfilePath, group.Id, item.Catalog!);
            return new($"「{item.Name}」已切换到存档组「{group.Name}」。", SaveChange.Profile);
        });
    }

    internal async Task RenameAsync(SaveInstanceItem item)
    {
        if (!IsCurrentRow(item) || item.SelectedSaveGroup is not { RenameToolTip: null } group) return;
        var selection = _shell.Game.Selected;
        var name = await _dialogs.PromptAsync("重命名存档组", $"修改「{item.Name}」中「{group.Name}」的名称。", group.Name, "存档组名称");
        if (string.IsNullOrWhiteSpace(name) || !StillPreviewing(item, group)) return;
        await RunForRowAsync(item, selection, () =>
        {
            var catalog = _groups.Rename(item.ProfilePath, group.Id, name, item.Catalog!);
            return new($"存档组已命名为「{name.Trim()}」。", SaveChange.Catalog, catalog);
        });
    }

    internal async Task DeleteAsync(SaveInstanceItem item)
    {
        if (!IsCurrentRow(item) || item.SelectedSaveGroup is not { DeleteToolTip: null } group) return;
        var selection = _shell.Game.Selected;
        await item.PreviewTask;
        if (!IsCurrentRow(item) || !StillPreviewing(item, group)) return;
        var count = group.Notice.Length == 0 ? $"（{group.CountLabel}）" : string.Empty;
        var confirmed = await _dialogs.ConfirmDangerAsync("删除存档组", $"从「{item.Name}」的组列表移除「{group.Name}」{count}？游戏继续使用「{item.ActiveGroup!.Name}」。",
            "移除组", warning: "组名和存档文件将保留在本实例的存档组仓库。可从管理菜单恢复已移除的组。");
        if (!confirmed || !StillPreviewing(item, group)) return;
        await RunForRowAsync(item, selection, () =>
        {
            var catalog = _groups.Archive(item.ProfilePath, group.Id, item.Catalog!);
            return new($"已移除「{group.Name}」，可从管理菜单恢复。", SaveChange.Catalog, catalog);
        });
    }

    internal async Task RestoreArchivedAsync(SaveInstanceItem item)
    {
        if (!IsCurrentRow(item) || item.Catalog?.Archived.LastOrDefault() is not { } archived) return;
        var selection = _shell.Game.Selected;
        var name = await _dialogs.PromptAsync("恢复上次移除的组", $"将「{archived.Name}」及其存档恢复到「{item.Name}」的组列表，游戏继续使用「{item.ActiveGroup!.Name}」。", archived.Name, "恢复后的组名");
        if (string.IsNullOrWhiteSpace(name)) return;
        await RunForRowAsync(item, selection, () =>
        {
            var catalog = _groups.RestoreArchived(item.ProfilePath, archived.Id, item.Catalog!, name);
            return new($"已恢复存档组「{name.Trim()}」。", SaveChange.Catalog, catalog, archived.Id);
        });
    }

    private bool StillPreviewing(SaveInstanceItem item, SaveGroupRow group)
    {
        if (item.SelectedSaveGroup == group) return true;
        _shell.SetStatus("预览组已变更，请重新选择操作。", StatusKind.Warning);
        return false;
    }

    internal Task RecoverAsync(SaveInstanceItem item) => RunForRowAsync(item, _shell.Game.Selected, () =>
    {
        _groups.Recover(item.ProfilePath);
        return new("已恢复上次未完成的存档组切换。", SaveChange.Profile);
    });

    internal async Task BackupAsync(SaveInstanceItem item)
    {
        if (!IsCurrentRow(item) || item.ActiveGroup is not { } active) return;
        if (!item.Exists)
        {
            _shell.SetStatus("此实例还没有可备份的工作目录。", StatusKind.Info);
            return;
        }
        var selection = _shell.Game.Selected;
        if (!await _dialogs.ConfirmAsync("备份当前组与配置", $"备份「{item.Name}」正在使用的「{active.Name}」和本实例的公共文件。其他组单独保存在存档组仓库。", "选择备份目录")) return;
        var folder = await _filePicker.PickBackupFolderAsync();
        if (string.IsNullOrWhiteSpace(folder)) return;
        await RunForRowAsync(item, selection, () =>
        {
            var target = Path.Combine(folder, $"{PathSafety.GetSafeFileName(item.Name)}-{DateTime.Now:yyyyMMdd-HHmmss}");
            if (_profiles.ManagedProfilesRoot is { } root && PathSafety.IsWithinDirectory(target, root))
                throw new InvalidOperationException("请选择托管存档目录以外的位置保存备份。");
            using var held = SaveGroupStore.AcquireOperationLock(item.ProfilePath);
            item.Catalog!.EnsureCurrent(_groups.List(item.ProfilePath));
            var copied = SaveProfileBackup.Copy(item.ProfilePath, target);
            return new($"已备份「{active.Name}」和实例公共文件，共 {copied} 个文件。", SaveChange.None);
        });
    }

    private bool IsCurrentRow(SaveInstanceItem item)
    {
        if (_activation.IsCancellationRequested) return false;
        if (Instances.Contains(item) && _shell.Game.Installations.Contains(item.Installation)) return true;
        _shell.SetStatus("实例列表已变更，请重新选择存档。", StatusKind.Warning);
        return false;
    }

    private enum SaveChange { None, Catalog, Created, Profile }
    private sealed record OperationResult(string Message, SaveChange Change, SaveGroupSnapshot? Catalog = null, string? PreviewId = null);

    private async Task RunForRowAsync(SaveInstanceItem item, GameInstallation? originalSelection, Func<OperationResult> operation)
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
        var originalPreview = item.SelectedSaveGroup;
        var activation = _activation;
        var write = _writeCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        OperationResult? result = null;
        try
        {
            result = await Task.Run(() =>
            {
                if (GameProcessMonitor.IsAnyRunningNow(installations)) throw new InvalidOperationException("游戏正在运行，请关闭后操作。");
                var path = _profiles.GetProfileDirectory(item.Installation);
                if (!string.Equals(Path.GetFullPath(path), Path.GetFullPath(item.ProfilePath),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new InvalidOperationException("实例的存档目录已变更，请刷新。");
                if (item.IsLiveUnknown || _profiles.IsLive(path) is not bool live || live != item.IsLive)
                    throw new InvalidOperationException("游戏存档链接状态已变更或无法确认，请刷新。");
                if (item.Catalog is not null) item.Catalog.EnsureCurrent(_groups.List(path));
                return operation();
            });
            if (activation.IsCancellationRequested) return;
            if (result.PreviewId is not null && item.SelectedSaveGroup == originalPreview && originalSelection == _shell.Game.Selected)
                item.SelectAfterRefresh = result.PreviewId;
            _shell.SetStatus(result.Message, StatusKind.Success);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _shell.SetStatus($"存档操作未完成：{e.Message}", e is InvalidOperationException ? StatusKind.Warning : StatusKind.Error);
        }
        finally
        {
            lease.Dispose();
            _writeCompleted = null;
            write.SetResult();
        }

        if (_activation.IsCancellationRequested || IsRefreshing || result?.Change == SaveChange.None) return;
        // A failed check can reveal a shared link move even when no process event was raised.
        if (result is null || InstallationsChanged())
        {
            await ScanAsync(_activation);
            return;
        }
        if (!Instances.Contains(item)) return;
        if (result.Catalog is { } catalog && catalog.ActiveId == item.ActiveId)
        {
            var updated = new SaveInstanceItem(this, item.Installation, item.Profile, catalog, previous: item);
            if (result.Change == SaveChange.Created) updated.Groups.Single(g => g.Id == result.PreviewId).SetSnapshot(new(item.Edition, [], "", false));
            ReplaceRow(item, updated);
            return;
        }
        // Switches and recovery can change the working directory.
        await ScanAsync(_activation, [item.Installation]);
    }
}
