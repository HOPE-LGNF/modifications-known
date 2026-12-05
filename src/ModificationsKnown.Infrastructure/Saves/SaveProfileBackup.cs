namespace ModificationsKnown.Infrastructure.Saves;

/// <summary>An explicit full backup is independent of the bounded details preview.</summary>
public static class SaveProfileBackup
{
    public static int Copy(string profile, string target)
    {
        profile = Path.GetFullPath(profile);
        target = Path.GetFullPath(target);
        var relativeTarget = Path.GetRelativePath(profile, target);
        if (!Path.IsPathRooted(relativeTarget) && relativeTarget != ".." && !relativeTarget.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new IOException("请选择存档目录以外的备份位置。");
        if (SaveProfileReader.HasLinkedAncestor(new DirectoryInfo(profile))) throw new IOException("存档目录经过链接。");
        CheckDestination(target);
        if (Path.Exists(target)) throw new IOException("目标备份名称已存在，请选择其他位置或稍后重试。");
        Directory.CreateDirectory(target);

        var copied = 0;
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        foreach (var file in Directory.EnumerateFiles(profile, "*", options))
        {
            if (string.Equals(Path.GetFileName(file), ".mk-save-profile", StringComparison.OrdinalIgnoreCase)) continue;
            if (SaveProfileReader.HasLinkedAncestor(new FileInfo(file))) throw new IOException("备份过程中检测到存档路径已变更为链接。");
            var destination = Path.Combine(target, Path.GetRelativePath(profile, file));
            CheckDestination(destination);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: false);
            copied++;
        }
        return copied;
    }

    private static void CheckDestination(string path)
    {
        // Check both an existing leaf (including a dangling link) and every existing parent before creating anything.
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("备份目标经过链接，请选择普通目录。");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
}
