using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using ModificationsKnown.Core.Diagnostics;
using ModificationsKnown.Core.Games;
using ModificationsKnown.Infrastructure.Storage;
using ModificationsKnown.Infrastructure.Saves;

namespace ModificationsKnown.App.Services;

public sealed record SaveIsolationResult(bool Success, string Message, string? ProfilePath = null);

/// <summary>
/// The full game and the demo share %LocalLow%\Orsoniks\CasualtiesUnknown and
/// both write save.sv there. Before a launch we point that one directory at a
/// per-installation profile via an NTFS junction. The game then writes save.sv
/// directly into the selected profile, so Demo saves cannot overwrite full-game
/// slots (and vice versa).
/// </summary>
public sealed class SaveIsolationService
{
    private readonly IAppLogger? _logger;

    private readonly string _liveSaveDirectory;

    public SaveIsolationService(IAppLogger? logger = null, string? profilesRoot = null, string? liveSaveDirectory = null)
    {
        _logger = logger;
        ProfilesRoot = profilesRoot ?? AppPaths.SaveProfilesDirectory;
        _liveSaveDirectory = liveSaveDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "AppData", "LocalLow", "Orsoniks", "CasualtiesUnknown");
    }

    public string ProfilesRoot { get; }

    public string GetLiveSaveDirectory() => _liveSaveDirectory;

    public string GetProfileDirectory(GameInstallation installation)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(
            Path.GetFullPath(installation.GameDirectory).TrimEnd(Path.DirectorySeparatorChar).ToLowerInvariant()));
        var id = Convert.ToHexString(hash)[..16].ToLowerInvariant();
        return Path.Combine(ProfilesRoot, id);
    }

    public Task<SaveIsolationResult> PrepareAsync(GameInstallation installation, CancellationToken cancellationToken = default,
        bool alreadyRunning = false) =>
        Task.Run(() => PrepareCore(installation, alreadyRunning, cancellationToken), cancellationToken);

    private SaveIsolationResult PrepareCore(GameInstallation installation, bool alreadyRunning, CancellationToken cancellationToken)
    {
        var live = GetLiveSaveDirectory();
        var profile = GetProfileDirectory(installation);
        var parent = Path.GetDirectoryName(live)!;

        try
        {
            // A second game process may reuse the same working directory, but must never
            // repair or retarget it under the first one. List is deliberately read-only.
            var groups = new SaveGroupStore();
            if (alreadyRunning)
            {
                groups.List(profile, cancellationToken);
                return new SaveProfileSource(this).IsLive(profile) == true
                    ? new SaveIsolationResult(true, "沿用正在运行实例的存档目录。", profile)
                    : new SaveIsolationResult(false, "游戏正在运行，无法确认它使用的存档目录，请先关闭游戏。");
            }
            var group = groups.Recover(profile, cancellationToken);
            if (!OperatingSystem.IsWindows())
                return new SaveIsolationResult(true, "非 Windows 环境，跳过存档链接。", profile);
            Directory.CreateDirectory(parent);
            Directory.CreateDirectory(profile);

            if (Directory.Exists(live))
            {
                var info = new DirectoryInfo(live);
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    var target = info.LinkTarget;
                    if (string.IsNullOrWhiteSpace(target))
                        return new SaveIsolationResult(false, "现有存档目录是链接，但无法读取目标；请手动检查。");

                    var targetFull = Path.GetFullPath(target);
                    if (!IsUnder(targetFull, ProfilesRoot))
                        return new SaveIsolationResult(false, $"现有存档链接指向 MK 之外的位置：{targetFull}。未修改。");

                    if (PathEquals(targetFull, profile))
                        return new SaveIsolationResult(true, "存档已隔离到当前版本。", profile);

                    // Retarget the junction. The old target keeps its files.
                    Directory.Delete(live, recursive: false);
                    if (!CreateJunction(live, profile, out var linkError))
                    {
                        CreateJunction(live, targetFull, out _);
                        return new SaveIsolationResult(false, $"切换存档隔离失败，已尝试恢复原链接：{linkError}");
                    }
                    return new SaveIsolationResult(true, "存档已切换到当前版本。", profile);
                }

                if (!Directory.EnumerateFileSystemEntries(live).Any())
                {
                    Directory.Delete(live, recursive: false);
                }
                else if (group.ActiveId == SaveGroupStore.DefaultId && !HasRealSaveFiles(profile))
                {
                    CopyDirectory(live, profile);
                    var backup = Path.Combine(
                        AppPaths.RootDirectory, "save-backups",
                        $"{Path.GetFileName(profile)}-{DateTime.UtcNow:yyyyMMddHHmmss}");
                    Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                    Directory.Move(live, backup);
                    _logger?.Info($"Original save directory backed up to {backup}");
                    if (!CreateJunction(live, profile, out var firstLinkError))
                    {
                        try { Directory.Move(backup, live); } catch { }
                        return new SaveIsolationResult(false, $"创建存档隔离失败，已尝试恢复原目录：{firstLinkError}");
                    }
                    File.WriteAllText(Path.Combine(profile, ".mk-save-profile"), installation.GameDirectory);
                    return new SaveIsolationResult(true, "存档已隔离到当前版本。", profile);
                }
                else
                {
                    return new SaveIsolationResult(
                        false,
                        group.ActiveId != SaveGroupStore.DefaultId
                            ? "检测到游戏原有的非空存档目录。请先切回默认组启动一次，以接管原档，再切换到新组。"
                            : "游戏原有目录和当前版本的存档目录均有文件。请先备份并核对两份内容，再选择要保留的进度。",
                        profile);
                }
            }

            if (!Directory.Exists(live) && !CreateJunction(live, profile, out var createError))
                return new SaveIsolationResult(false, $"创建存档隔离失败：{createError}", profile);

            File.WriteAllText(Path.Combine(profile, ".mk-save-profile"), installation.GameDirectory);
            return new SaveIsolationResult(true, "存档已隔离到当前版本。", profile);
        }
        catch (Exception exception)
        {
            _logger?.Warn($"Save isolation failed: {exception.Message}");
            return new SaveIsolationResult(false, $"存档隔离失败：{exception.Message}", profile);
        }
    }

    private static bool CreateJunction(string link, string target, out string error)
    {
        try
        {
            var start = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var process = Process.Start(start);
            if (process is null)
            {
                error = "无法启动 mklink。";
                return false;
            }

            process.WaitForExit(15000);
            error = process.StandardError.ReadToEnd().Trim();
            if (process.ExitCode == 0 && Directory.Exists(link)) return true;
            error = string.IsNullOrWhiteSpace(error) ? $"mklink 退出码 {process.ExitCode}" : error;
            return false;
        }
        catch (Exception exception)
        {
            error = exception.Message;
            return false;
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, directory);
            Directory.CreateDirectory(Path.Combine(destination, relative));
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: false);
        }
    }

    private static bool HasRealSaveFiles(string profile) =>
        Directory.EnumerateFileSystemEntries(profile)
            .Any(path => !string.Equals(Path.GetFileName(path), ".mk-save-profile", StringComparison.OrdinalIgnoreCase));

    private static bool IsUnder(string path, string root)
    {
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        return full.Equals(rootFull, StringComparison.OrdinalIgnoreCase)
               || full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static bool PathEquals(string left, string right) =>
        string.Equals(Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);
}
