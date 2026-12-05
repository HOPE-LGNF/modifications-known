using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using static ModificationsKnown.Infrastructure.Saves.SaveGroupPath;

namespace ModificationsKnown.Infrastructure.Saves;

/// <summary>Inspect an absolute profile or archive path, rejecting links even at missing endpoints' ancestors.</summary>
public static class SaveGroupPath
{
    public static FileAttributes? Inspect(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("需要绝对存档路径。", nameof(path));
        var parent = Path.GetDirectoryName(path);
        if (parent is not null)
        {
            var parentAttributes = Inspect(parent);
            if (parentAttributes is null) return null;
            if (!parentAttributes.Value.HasFlag(FileAttributes.Directory)) throw new IOException("存档路径的父目录被文件占用。");
        }
        try
        {
            var attributes = File.GetAttributes(path);
            if (attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("存档组路径经过链接，已停止操作。");
            return attributes;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public static bool DirectoryPresent(string path)
    {
        var attributes = Inspect(path);
        if (attributes is null) return false;
        if (!attributes.Value.HasFlag(FileAttributes.Directory)) throw new IOException("存档组目录被文件占用。");
        return true;
    }

}

/// <summary>Group transactions require same-volume, non-overwriting renames and durable directory entries.</summary>
internal static class SaveGroupFiles
{
    internal sealed record Entry(string Path, string Sha256);

    public static bool FilePresent(string path)
    {
        var attributes = SaveGroupPath.Inspect(path);
        if (attributes is null) return false;
        if (attributes.Value.HasFlag(FileAttributes.Directory)) throw new IOException("存档文件路径被目录占用。");
        return true;
    }

    public static void EnsureDirectory(string path)
    {
        if (DirectoryPresent(path)) return;
        var parent = Path.GetDirectoryName(path)!;
        EnsureDirectory(parent);
        Directory.CreateDirectory(path);
        SyncDirectory(parent);
    }

    public static Entry[] Inventory(string root, bool archive, CancellationToken token)
    {
        var entries = new List<Entry>();
        if (DirectoryPresent(root)) Visit(root);
        return entries.OrderBy(e => e.Path, StringComparer.Ordinal).ToArray();

        void Visit(string directory)
        {
            foreach (var item in Directory.EnumerateFileSystemEntries(directory))
            {
                token.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(root, item).Replace(Path.DirectorySeparatorChar, '/');
                if (SaveFileClassifier.IsGroupOwned(relative))
                {
                    if (!ValidPath(relative) || !FilePresent(item)) throw new IOException("存档组文件路径无效。");
                    entries.Add(new(relative, Digest(item)));
                }
                else if (SaveFileClassifier.IsGroupDirectory(relative) && DirectoryPresent(item)) Visit(item);
                else if (archive) throw new IOException("存档组仓库含有未识别文件，已保留原件。");
            }
        }
    }

    public static bool ValidPath(string path) => !string.IsNullOrEmpty(path) && path.Split('/').All(part =>
        part.Length > 0 && !part.EndsWith('.') && !part.EndsWith(' ') && !part.Any(c => char.IsControl(c) || "<>:\"\\|?*".Contains(c)) &&
        !IsDeviceName(part)) && SaveFileClassifier.IsGroupOwned(path);

    private static bool IsDeviceName(string part)
    {
        var stem = part.Split('.')[0].ToUpperInvariant();
        return stem is "CON" or "NUL" or "AUX" or "PRN" ||
               stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3]);
    }

    public static string Digest(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public static void Transfer(Entry entry, string sourceRoot, string destinationRoot)
    {
        var source = Path.Combine(sourceRoot, entry.Path);
        var destination = Path.Combine(destinationRoot, entry.Path);
        var hasSource = FilePresent(source);
        var hasDestination = FilePresent(destination);
        if (hasSource == hasDestination || Digest(hasSource ? source : destination) != entry.Sha256)
            throw new IOException("存档文件缺失、内容已改变或目标已存在。已保留原件，请排除冲突后重试。");
        if (!hasSource)
        {
            // A prior rename may have completed just before its directory flush failed.
            SyncParents(source, destination);
            return;
        }
        EnsureDirectory(Path.GetDirectoryName(destination)!);
        Rename(source, destination, replace: false);
    }

    public static void RemoveEmptySaveDirectories(string profile, IEnumerable<Entry> outgoing)
    {
        var parents = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in outgoing)
            for (var path = Path.GetDirectoryName(entry.Path); !string.IsNullOrEmpty(path); path = Path.GetDirectoryName(path))
                if (SaveFileClassifier.IsGroupDirectory(path)) parents.Add(path);
        foreach (var parent in parents.OrderByDescending(p => p.Length))
        {
            var path = Path.Combine(profile, parent);
            if (!DirectoryPresent(path) || Directory.EnumerateFileSystemEntries(path).Any()) continue;
            Directory.Delete(path, recursive: false);
            SyncDirectory(Path.GetDirectoryName(path)!);
        }
    }

    public static void Rename(string source, string destination, bool replace)
    {
        if (OperatingSystem.IsWindows())
        {
            // MOVEFILE_WRITE_THROUGH; deliberately omit MOVEFILE_COPY_ALLOWED.
            if (!MoveFileExW(source, destination, replace ? 9u : 8u)) ThrowLastError();
            return;
        }
        int result;
        if (replace) result = rename(source, destination);
        else if (OperatingSystem.IsLinux()) result = renameat2(-100, source, -100, destination, 1); // RENAME_NOREPLACE
        else if (OperatingSystem.IsMacOS()) result = renamex_np(source, destination, 4); // RENAME_EXCL
        else throw new PlatformNotSupportedException();
        if (result != 0) ThrowLastError();
        SyncParents(source, destination);
    }

    private static void SyncParents(string source, string destination)
    {
        var from = Path.GetDirectoryName(source)!;
        var to = Path.GetDirectoryName(destination)!;
        SyncDirectory(to);
        // An interrupted operation can be retried after an empty source directory was removed.
        while (!DirectoryPresent(from)) from = Path.GetDirectoryName(from)!;
        if (from != to) SyncDirectory(from);
    }

    private static void SyncDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        var fd = open(path, 0);
        if (fd == -1) ThrowLastError();
        try { if (fsync(fd) != 0) ThrowLastError(); }
        finally { close(fd); }
    }

    private static void ThrowLastError() => throw new IOException("无法持久化存档组文件操作。", new Win32Exception(Marshal.GetLastPInvokeError()));

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool MoveFileExW(string source, string destination, uint flags);
    [DllImport("libc", SetLastError = true)] private static extern int rename(string source, string destination);
    [DllImport("libc", SetLastError = true)] private static extern int renameat2(int fromFd, string source, int toFd, string destination, uint flags);
    [DllImport("libc", SetLastError = true)] private static extern int renamex_np(string source, string destination, uint flags);
    [DllImport("libc", SetLastError = true)] private static extern int open(string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int fsync(int fd);
    [DllImport("libc")] private static extern int close(int fd);
}
