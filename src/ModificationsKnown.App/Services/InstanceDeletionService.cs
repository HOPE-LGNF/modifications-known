using System.Security.Cryptography;
using ModificationsKnown.Infrastructure.Saves;
using ModificationsKnown.Core.Common;
using ModificationsKnown.Core.Diagnostics;
using ModificationsKnown.Core.Games;
using ModificationsKnown.Core.Mods;
using ModificationsKnown.Infrastructure.Storage;

namespace ModificationsKnown.App.Services;

public enum SaveDisposition
{
    Copy,
    Move,
    Keep
}

public sealed record InstanceDeletionPlan(
    SaveDisposition Disposition,
    string? TargetDirectory,
    bool DeleteInstanceFolder)
{
    public bool? ReviewedWithGroups { get; init; }
}

public sealed record InstanceSaveFile(string RelativePath, long Length)
{
    public string SizeLabel => Length < 1024
        ? $"{Length} B"
        : Length < 1024 * 1024
            ? $"{Length / 1024.0:0.#} KB"
            : $"{Length / 1024.0 / 1024.0:0.#} MB";
}

public sealed record DeletionStepResult(string Name, bool Success, string Message);

public sealed record InstanceDeletionReport(IReadOnlyList<DeletionStepResult> Steps, bool Aborted)
{
    public bool Success => !Aborted && Steps.All(step => step.Success);

    public string Summary
    {
        get
        {
            var failed = Steps.Count(step => !step.Success);
            if (Aborted) return "删除已中止；没有删除实例记录。";
            return failed == 0
                ? "实例已删除。"
                : $"实例删除完成，但有 {failed} 个步骤失败（见下表）。";
        }
    }
}

/// <summary>
/// Archives the working profile and its group store under the same operation lock.
/// Requested filesystem operations finish before removing the instance record.
/// </summary>
public sealed class InstanceDeletionService
{
    private readonly GameInstanceStore _instances;
    private readonly ModGroupStore _groups;
    private readonly NexusManualMatchStore _manualMatches;
    private readonly IInstalledSourceStore _sources;
    private readonly SaveIsolationService _saveIsolation;
    private readonly IAppLogger? _logger;
    private readonly SaveOperationGate _operationGate;

    public InstanceDeletionService(
        GameInstanceStore instances,
        ModGroupStore groups,
        NexusManualMatchStore manualMatches,
        IInstalledSourceStore sources,
        SaveIsolationService saveIsolation,
        IAppLogger? logger = null,
        SaveOperationGate? operationGate = null)
    {
        _instances = instances;
        _groups = groups;
        _manualMatches = manualMatches;
        _sources = sources;
        _saveIsolation = saveIsolation;
        _logger = logger;
        _operationGate = operationGate ?? new SaveOperationGate();
    }

    public string GetProfileDirectory(GameInstallation installation) =>
        _saveIsolation.GetProfileDirectory(installation);

    public IReadOnlyList<InstanceSaveFile> ListSaves(GameInstallation installation)
    {
        var profile = GetProfileDirectory(installation);
        return ArchiveEntries(profile, HasGroupStorage(profile), includeMarker: false)
            .Where(entry => entry.Source is FileInfo)
            .Select(entry => new InstanceSaveFile(entry.Relative, ((FileInfo)entry.Source).Length))
            .OrderBy(file => file.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public string SuggestSaveTarget(GameInstallation installation)
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrWhiteSpace(documents))
            documents = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var name = PathSafety.GetSafeFileName(installation.DisplayLabel);
        return Path.Combine(documents, "ModificationsKnown Saves", $"{name}-{DateTime.Now:yyyyMMdd-HHmmss}");
    }

    public static bool IsInstanceRunning(GameInstallation installation) =>
        GameProcessMonitor.IsAnyRunningNow([installation]);

    public async Task<InstanceDeletionReport> ExecuteAsync(
        GameInstallation installation,
        InstanceDeletionPlan plan,
        CancellationToken cancellationToken = default,
        IReadOnlyList<GameInstallation>? installations = null)
    {
        var steps = new List<DeletionStepResult>();
        var profile = GetProfileDirectory(installation);
        var folder = Path.GetFullPath(installation.GameDirectory);

        using var operation = _operationGate.TryEnter();
        if (operation is null)
            return new([new("存档处理", false, "游戏正在启动或有存档操作进行中，请稍后重试。")], true);

        // Any installation started outside MK can write through the shared live junction.
        var runningCandidates = (installations ?? [installation]).Append(installation).Distinct().ToArray();
        if (GameProcessMonitor.IsAnyRunningNow(runningCandidates))
            return new([new("运行状态", false, "有游戏实例正在运行，请关闭游戏后重试。")], true);

        IDisposable profileLock;
        try { profileLock = SaveGroupStore.AcquireOperationLock(profile); }
        catch (Exception exception) { return new([new("存档锁定", false, exception.Message)], true); }
        using var locked = profileLock;

        string? relocated = null;
        var cleanupRelocated = false;
        try
        {
            var profileSource = new SaveProfileSource(_saveIsolation);
            var live = profileSource.IsLive(profile) ?? throw new IOException("无法核对游戏的存档链接，请检查后重试。");
            var grouped = HasGroupStorage(profile);
            if (plan.ReviewedWithGroups is bool reviewed && reviewed != grouped)
                throw new IOException("确认期间存档组布局发生变化，请重新打开删除窗口。");
            ValidateLocations(profile, folder, plan);
            if (plan.Disposition == SaveDisposition.Keep)
            {
                // A retained save could link into the game folder selected for removal.
                if (plan.DeleteInstanceFolder)
                    foreach (var _ in ArchiveEntries(profile, grouped, includeMarker: true))
                        cancellationToken.ThrowIfCancellationRequested();
                steps.Add(new("存档保留", true, grouped
                    ? $"活动组和公共配置保留在 {profile}，历史组保留在 {SaveGroupStore.GetStorageDirectory(profile)}。"
                    : $"存档和公共配置保留在 {profile}。"));
            }
            else if (grouped || plan.Disposition == SaveDisposition.Copy)
            {
                var target = Path.GetFullPath(plan.TargetDirectory!);
                Archive(profile, grouped, target, cancellationToken);
                steps.Add(new("存档归档", true, grouped
                    ? $"全部存档组和公共配置已校验并归档到 {target}，两个原目录均保留。"
                    : $"存档和公共配置已校验并复制到 {target}。"));
            }
            else
            {
                // A same-volume move preserves the complete legacy directory, including read-only files.
                foreach (var _ in ArchiveEntries(profile, grouped: false, includeMarker: true))
                    cancellationToken.ThrowIfCancellationRequested();
            }

            if (GameProcessMonitor.IsAnyRunningNow(runningCandidates) || profileSource.IsLive(profile) != live)
                throw new IOException("游戏已启动或存档链接已改变，请关闭游戏并重新确认。");

            if (!grouped && plan.Disposition != SaveDisposition.Keep)
            {
                var moving = plan.Disposition == SaveDisposition.Move;
                var destination = moving ? Path.GetFullPath(plan.TargetDirectory!) :
                    Path.Combine(Path.GetDirectoryName(profile)!, $".mk-remove-{Guid.NewGuid():N}");
                if (live)
                {
                    Directory.Delete(_saveIsolation.GetLiveSaveDirectory(), recursive: false);
                    steps.Add(new("移除存档链接", true, "下次启动时会重新连接当前版本。"));
                }
                if (SaveGroupPath.DirectoryPresent(profile))
                {
                    if (moving)
                    {
                        if (SaveGroupPath.DirectoryPresent(destination)) Directory.Delete(destination, recursive: false);
                        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    }
                    try { Directory.Move(profile, destination); }
                    catch (IOException e) when (moving)
                    {
                        throw new IOException($"移动失败，原目录保留。跨卷归档可选择“复制”。{e.Message}", e);
                    }
                    relocated = destination;
                    cleanupRelocated = !moving;
                }
                else if (moving) Directory.CreateDirectory(destination);
                if (moving) steps.Add(new("存档移动", true, $"存档和公共配置已移至 {destination}。"));
            }

            if (plan.DeleteInstanceFolder)
            {
                if (SaveGroupPath.DirectoryPresent(folder)) Directory.Delete(folder, recursive: true);
                steps.Add(new("删除实例文件夹", true, folder));
            }
            else steps.Add(new("实例文件夹", true, "保留原目录，仅从 MK 中移除记录。"));
        }
        catch (Exception exception)
        {
            _logger?.Warn($"实例删除已中止：{exception.Message}");
            steps.Add(new("实例删除", false, exception.Message));
            if (relocated is not null)
            {
                try
                {
                    Directory.Move(relocated, profile);
                    steps.Add(new("恢复存档原位", true, profile));
                }
                catch (Exception rollbackError)
                {
                    steps.Add(new("恢复存档原位", false, $"原件保留在 {relocated}。{rollbackError.Message}"));
                }
            }
            return new(steps, true);
        }

        // Change metadata once the save data is safe and game-folder removal has succeeded.
        try
        {
            _instances.RemoveAlias(folder);
            steps.Add(new DeletionStepResult("移除版本记录", true, installation.DisplayLabel));
        }
        catch (Exception exception)
        {
            steps.Add(new DeletionStepResult("移除版本记录", false, exception.Message));
        }

        try
        {
            _groups.RemoveAll(folder);
            steps.Add(new DeletionStepResult("移除 Mod 组快照", true, "按实例隔离的组已删除。"));
        }
        catch (Exception exception)
        {
            steps.Add(new DeletionStepResult("移除 Mod 组快照", false, exception.Message));
        }

        try
        {
            var removed = _manualMatches.RemoveAll(folder);
            steps.Add(new DeletionStepResult("移除 Nexus 手动关联", true, $"删除 {removed} 条。"));
        }
        catch (Exception exception)
        {
            steps.Add(new DeletionStepResult("移除 Nexus 手动关联", false, exception.Message));
        }

        try
        {
            var removed = await _sources.RemoveAllAsync(folder, cancellationToken);
            steps.Add(new DeletionStepResult("移除安装来源记录", true, $"删除 {removed} 条。"));
        }
        catch (Exception exception)
        {
            steps.Add(new DeletionStepResult("移除安装来源记录", false, exception.Message));
        }

        if (cleanupRelocated && relocated is not null)
        {
            try
            {
                if (SaveGroupPath.DirectoryPresent(relocated)) Directory.Delete(relocated, recursive: true);
            }
            catch (Exception exception)
            {
                steps.Add(new("清理已归档的原件", false, $"备份已完成，剩余原件位于 {relocated}。{exception.Message}"));
            }
        }
        return new InstanceDeletionReport(steps, Aborted: false);
    }

    internal static bool HasGroupStorage(string profile) => SaveGroupPath.DirectoryPresent(SaveGroupStore.GetStorageDirectory(profile));

    internal static void ValidateLocations(string profile, string game, InstanceDeletionPlan plan)
    {
        var profilesRoot = Path.GetDirectoryName(profile)!;
        if (plan.DeleteInstanceFolder)
        {
            SaveGroupPath.Inspect(game);
            if (Overlap(game, profilesRoot)) throw new IOException("游戏目录与托管存档目录重叠，不能同时删除文件夹。");
        }
        if (plan.Disposition == SaveDisposition.Keep) return;
        if (string.IsNullOrWhiteSpace(plan.TargetDirectory)) throw new IOException("请选择存档目标目录。");
        var target = Path.GetFullPath(plan.TargetDirectory);
        if (Overlap(target, profilesRoot)) throw new IOException("请选择托管存档目录及其上级目录以外的位置。");
        if (plan.DeleteInstanceFolder && Overlap(target, game)) throw new IOException("备份目标与待删除的游戏目录重叠。");
        if (SaveGroupPath.DirectoryPresent(target) && Directory.EnumerateFileSystemEntries(target).Any())
            throw new IOException("目标目录已存在且不为空，请选择其他空目录。");
    }

    private static bool Overlap(string left, string right) =>
        PathSafety.IsWithinDirectory(left, right) || PathSafety.IsWithinDirectory(right, left);

    private static IEnumerable<(FileSystemInfo Source, string Relative)> ArchiveEntries(string profile, bool grouped, bool includeMarker)
    {
        var roots = grouped ? new[] { profile, SaveGroupStore.GetStorageDirectory(profile) } : [profile];
        var relativeRoot = grouped ? Path.GetDirectoryName(profile)! : profile;
        foreach (var root in roots)
        {
            if (!SaveGroupPath.DirectoryPresent(root))
            {
                if (root != profile) throw new IOException("历史组目录已改变，请重新检查存档。");
                continue;
            }
            var pending = new Stack<FileSystemInfo>();
            pending.Push(new DirectoryInfo(root));
            while (pending.TryPop(out var item))
            {
                SaveGroupPath.Inspect(item.FullName);
                if (!includeMarker && item is FileInfo && item.FullName == Path.Combine(profile, ".mk-save-profile")) continue;
                yield return (item, Path.GetRelativePath(relativeRoot, item.FullName));
                if (item is DirectoryInfo directory)
                    foreach (var child in directory.EnumerateFileSystemInfos()) pending.Push(child);
            }
        }
    }

    private static void Archive(string profile, bool grouped, string target, CancellationToken cancellationToken)
    {
        var staging = Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(target))!, $".mk-archive-{Guid.NewGuid():N}.partial");
        var includeMarker = grouped;
        var copied = new HashSet<string>(StringComparer.Ordinal);
        Directory.CreateDirectory(staging);
        try
        {
            foreach (var (source, relative) in ArchiveEntries(profile, grouped, includeMarker))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var destination = Path.Combine(staging, relative);
                SaveGroupPath.Inspect(destination);
                if (source is DirectoryInfo) Directory.CreateDirectory(destination);
                else File.Copy(source.FullName, destination, overwrite: false);
                copied.Add(relative);
            }
            foreach (var (source, relative) in ArchiveEntries(profile, grouped, includeMarker))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!copied.Remove(relative)) throw new IOException("归档期间存档清单发生变化，请重试。");
                var destination = Path.Combine(staging, relative);
                if (source is DirectoryInfo)
                {
                    if (!SaveGroupPath.DirectoryPresent(destination)) throw new IOException($"目录校验失败：{relative}");
                    continue;
                }
                SaveGroupPath.Inspect(destination);
                using var original = File.OpenRead(source.FullName);
                using var copy = File.OpenRead(destination);
                if (!SHA256.HashData(original).AsSpan().SequenceEqual(SHA256.HashData(copy)))
                    throw new IOException($"存档校验失败：{relative}");
            }

            if (copied.Count > 0) throw new IOException("归档期间存档清单发生变化，请重试。");
            if (SaveGroupPath.DirectoryPresent(target)) Directory.Delete(target, recursive: false);
            Directory.Move(staging, target);
        }
        finally
        {
            if (SaveGroupPath.DirectoryPresent(staging)) Directory.Delete(staging, recursive: true);
        }
    }
}
