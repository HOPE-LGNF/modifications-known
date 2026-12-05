using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ModificationsKnown.App.Services;
using ModificationsKnown.Core.Diagnostics;
using ModificationsKnown.Core.Games;
using ModificationsKnown.Infrastructure.Saves;

namespace ModificationsKnown.App.ViewModels;

public sealed record SaveFileRow(string RelativePath, string SizeLabel, string Format, string Detail, string UpdatedLabel);

public partial class SaveInstanceItem : ObservableObject
{
    public SaveInstanceItem(
        GameInstallation installation,
        string profilePath,
        SaveProfileSnapshot snapshot,
        bool isLive,
        bool isRunning,
        Func<SaveInstanceItem, Task> open,
        Func<SaveInstanceItem, Task> backup,
        Func<SaveInstanceItem, Task> delete)
    {
        Installation = installation;
        ProfilePath = profilePath;
        Exists = snapshot.Exists;
        Edition = snapshot.Edition;
        Notice = snapshot.Notice;
        Files = snapshot.Files.Select(f => new SaveFileRow(f.RelativePath, FormatSize(f.Length), f.Format, f.Detail,
            f.Modified.ToString("yyyy-MM-dd HH:mm"))).ToList();
        SizeLabel = FormatSize(snapshot.Files.Sum(f => (decimal)f.Length));
        UpdatedLabel = snapshot.Files.Count == 0 ? "—" : snapshot.Files.Max(f => f.Modified).ToString("yyyy-MM-dd HH:mm");
        IsLive = isLive;
        IsRunning = isRunning;
        OpenCommand = new AsyncRelayCommand(() => open(this));
        BackupCommand = new AsyncRelayCommand(() => backup(this));
        DeleteCommand = new AsyncRelayCommand(() => delete(this));
    }

    public GameInstallation Installation { get; }

    public string Name => Installation.DisplayLabel;

    public string GamePath => Installation.GameDirectory;

    public string ProfilePath { get; }

    public bool Exists { get; }

    public IReadOnlyList<SaveFileRow> Files { get; }

    public string SizeLabel { get; }

    public string UpdatedLabel { get; }

    public string Edition { get; }

    public string Notice { get; }

    private static string FormatSize(decimal bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024m:0.#} KB",
        _ => $"{bytes / 1024m / 1024m:0.#} MB"
    };

    public bool IsLive { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDelete))]
    private bool _isRunning;

    public bool CanDelete => Exists && !IsLive && !IsRunning;

    public bool IsEmpty => Files.Count == 0 && Notice.Length == 0;

    public string FileCountLabel => $"{Files.Count} 个文件 · {SizeLabel}";

    public IAsyncRelayCommand OpenCommand { get; }

    public IAsyncRelayCommand BackupCommand { get; }

    public IAsyncRelayCommand DeleteCommand { get; }
}

public partial class SavesViewModel : ObservableObject, IAsyncPage
{
    private readonly IAppShell _shell;
    private readonly ISaveProfileSource _profiles;
    private readonly IUserDialogService _dialogs;
    private readonly IFilePickerService _filePicker;
    private readonly IAppLogger _logger;
    private readonly GameProcessMonitor _processMonitor;
    private CancellationTokenSource? _refresh;

    [ObservableProperty]
    private string _emptyMessage = string.Empty;

    public SavesViewModel(
        IAppShell shell,
        SaveIsolationService saveIsolation,
        IUserDialogService dialogs,
        IFilePickerService filePicker,
        IAppLogger logger,
        GameProcessMonitor processMonitor)
        : this(shell, new SaveProfileSource(saveIsolation), dialogs, filePicker, logger, processMonitor) { }

    public SavesViewModel(IAppShell shell, ISaveProfileSource profiles, IUserDialogService dialogs,
        IFilePickerService filePicker, IAppLogger logger, GameProcessMonitor processMonitor)
    {
        _shell = shell;
        _profiles = profiles;
        _dialogs = dialogs;
        _filePicker = filePicker;
        _logger = logger;
        _processMonitor = processMonitor;
        _shell.Game.Changed += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = RefreshAsync());
        _processMonitor.Changed += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = RefreshAsync());
    }

    public ObservableCollection<SaveInstanceItem> Instances { get; } = [];

    public Task OnActivatedAsync() => RefreshAsync();

    [RelayCommand]
    private async Task RefreshAsync()
    {
        // Page activation, game selection and manual refresh may overlap. Only the newest UI request may publish.
        _refresh?.Cancel();
        using var current = new CancellationTokenSource();
        _refresh = current;
        var installations = _shell.Game.Installations.ToArray();
        foreach (var row in Instances) row.IsRunning = row.ProfilePath.Length != 0 && _processMonitor.IsRunning(row.Installation);
        if (Instances.Count == 0 && installations.Length > 0) EmptyMessage = "正在读取存档详情…";
        try
        {
            var rows = await Task.Run(() =>
            {
                return installations.Select(installation =>
                {
                    current.Token.ThrowIfCancellationRequested();
                    InstanceSaveProfile profile;
                    try { profile = _profiles.Read(installation, current.Token); }
                    catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
                    {
                        _logger.Warn($"读取实例存档失败：{e.Message}");
                        profile = new("", false, new(installation.Profile.EditionLabel, [], "此实例的存档目录无法读取。", false));
                    }
                    return new SaveInstanceItem(installation, profile.Path, profile.Snapshot,
                        profile.IsLive, profile.Path.Length != 0 && _processMonitor.IsRunning(installation),
                        OpenAsync, BackupAsync, DeleteAsync);
                }).ToArray();
            }, current.Token);
            if (_refresh != current) return;
            Instances.Clear();
            foreach (var row in rows) Instances.Add(row);
            EmptyMessage = rows.Length == 0 ? "还没有添加游戏版本。先在设置中添加实例。" : string.Empty;
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (_refresh != current) return;
            _logger.Warn($"读取存档失败：{exception.Message}");
            EmptyMessage = "无法完成存档扫描。";
        }
        finally
        {
            if (_refresh == current) _refresh = null;
        }
    }

    private Task OpenAsync(SaveInstanceItem item)
    {
        try
        {
            if (!Directory.Exists(item.ProfilePath))
            {
                _shell.SetStatus("该版本的存档目录还不存在；首次从 MK 启动时会创建。", StatusKind.Info);
                return Task.CompletedTask;
            }

            Process.Start(new ProcessStartInfo(item.ProfilePath) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            _shell.SetStatus($"打开存档目录失败：{exception.Message}", StatusKind.Error);
        }

        return Task.CompletedTask;
    }

    private async Task BackupAsync(SaveInstanceItem item)
    {
        if (!item.Exists || item.IsEmpty)
        {
            _shell.SetStatus("该版本还没有可备份的存档。", StatusKind.Warning);
            return;
        }

        var folder = await _filePicker.PickBackupFolderAsync();
        if (string.IsNullOrWhiteSpace(folder)) return;

        try
        {
            var target = Path.Combine(
                folder,
                $"{PathSafetySafe(item.Name)}-{DateTime.Now:yyyyMMdd-HHmmss}");
            var copied = await Task.Run(() => SaveProfileBackup.Copy(item.ProfilePath, target));

            _shell.SetStatus($"已备份「{item.Name}」的 {copied} 个文件到 {target}（跳过链接）。", StatusKind.Success);
        }
        catch (Exception exception)
        {
            _shell.SetStatus($"备份存档失败：{exception.Message}", StatusKind.Error);
        }
    }

    private async Task DeleteAsync(SaveInstanceItem item)
    {
        if (!CanDeleteNow(item)) return;

        if (!item.Exists)
        {
            _shell.SetStatus("该版本的存档目录不存在。", StatusKind.Info);
            return;
        }

        var confirmed = await _dialogs.ConfirmAsync(
            "删除存档目录",
            $"将删除「{item.Name}」的托管存档：\n{item.ProfilePath}\n\n已列出 {item.FileCountLabel}。{item.Notice}整个目录都会删除，此操作不可恢复。",
            "删除存档",
            "取消");
        if (!confirmed || !CanDeleteNow(item)) return;

        try
        {
            Directory.Delete(item.ProfilePath, recursive: true);
            _shell.SetStatus($"已删除「{item.Name}」的存档目录。", StatusKind.Success);
            await RefreshAsync();
        }
        catch (Exception exception)
        {
            _shell.SetStatus($"删除存档失败：{exception.Message}", StatusKind.Error);
        }
    }

    private static string PathSafetySafe(string name)
    {
        foreach (var invalid in Path.GetInvalidFileNameChars())
            name = name.Replace(invalid, '_');
        return name.Trim();
    }

    private bool CanDeleteNow(SaveInstanceItem item)
    {
        string? reason = null;
        try
        {
            if (!Instances.Contains(item) || !_shell.Game.Installations.Contains(item.Installation)) reason = "实例列表已变更，请重新选择存档。";
            else if (!item.Exists || !Directory.Exists(item.ProfilePath)
                || !string.Equals(Path.GetFullPath(item.ProfilePath), Path.GetFullPath(_profiles.GetProfileDirectory(item.Installation)),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                || SaveProfileReader.HasLinkedAncestor(new DirectoryInfo(item.ProfilePath))) reason = "无法确认存档目录与当前实例一致。";
            else if (_processMonitor.IsRunning(item.Installation)) reason = "游戏正在运行，先关闭再删除存档。";
            else if (_profiles.IsLive(item.ProfilePath) != false) reason = "无法确认该目录已与游戏存档链接断开。";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        { reason = "无法确认存档目录的状态。"; }
        if (reason is null) return true;
        _shell.SetStatus(reason, StatusKind.Warning);
        return false;
    }
}
