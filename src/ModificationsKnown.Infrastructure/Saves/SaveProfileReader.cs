using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using ModificationsKnown.Core.Games;

namespace ModificationsKnown.Infrastructure.Saves;

public enum SaveLayerMeaning { Current, Resume }
public sealed record SaveLayer(int Number, SaveLayerMeaning Meaning)
{
    public string Label => Meaning == SaveLayerMeaning.Current ? "当前层级" : "续玩层级";
}

public sealed record SaveCardFact(string Label, string Value);

public sealed record SaveProfileFile(string RelativePath, long Length, DateTime Modified, string Format = "", string Detail = "")
{
    public SaveLayer? Layer { get; init; }
    public string? Character { get; init; }
    public IReadOnlyList<SaveCardFact> Facts { get; init; } = [];
}
public sealed record SaveProfileSnapshot(string Edition, IReadOnlyList<SaveProfileFile> Files, string Notice, bool Exists);

/// <summary>Read-only inventory of one installation's managed profile. No path in a save or sidecar is opened.</summary>
public static class SaveProfileReader
{
    private const int MaxEntries = 1024;

    public static SaveProfileSnapshot Read(string profile, GameInstallation game, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var build = SaveBuild.Detect(game);
        var files = new List<SaveProfileFile>();
        var notices = new HashSet<string>();
        var root = new DirectoryInfo(profile);
        if (!root.Exists) return new(build.Label, files, "", false);
        try
        {
            if (HasLinkedAncestor(root)) return new(build.Label, files, "存档目录经过链接，已跳过读取。", true);
        }
        catch (Exception e) when (IsReadError(e)) { return new(build.Label, files, "无法检查存档目录。", true); }

        // Breadth first so that root slots and their sidecars precede deep secondary files.
        var directories = new Queue<DirectoryInfo>();
        directories.Enqueue(root);
        var visited = 0;
        while (directories.TryDequeue(out var next) && visited <= MaxEntries)
        {
            try
            {
                if (HasLinkedAncestor(next)) { notices.Add("已跳过链接。"); continue; }
                foreach (var item in next.EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    if (++visited > MaxEntries) { notices.Add("已达扫描条目上限，仅列出部分文件。"); break; }
                    try
                    {
                        if (item.Attributes.HasFlag(FileAttributes.ReparsePoint)) { notices.Add("已跳过链接。"); continue; }
                        var relative = Path.GetRelativePath(root.FullName, item.FullName);
                        if (item is DirectoryInfo dir && SaveFileClassifier.IsGroupDirectory(relative)) directories.Enqueue(dir);
                        else if (item is FileInfo f && SaveFileClassifier.IsGroupOwned(relative))
                            files.Add(new(relative, f.Length, f.LastWriteTime));
                    }
                    catch (Exception e) when (IsReadError(e)) { notices.Add("部分文件无法读取。"); }
                }
            }
            catch (Exception e) when (IsReadError(e)) { notices.Add("部分目录无法读取。"); }
        }

        var formats = new SaveFormats(root.FullName, build, files, token);
        var result = files.Select(f => (File: f, Kind: SaveFileClassifier.Classify(f.RelativePath)))
            .Where(row => SaveFileClassifier.IsVisible(row.Kind))
            .OrderBy(row => row.Kind switch { SaveFileKind.Slot => 0, SaveFileKind.Current => 1, _ => 2 })
            .ThenBy(row => row.File.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Select(row => formats.Describe(row.File, row.Kind)).ToList();
        return new(build.Label, result, string.Join(" ", notices), true);
    }

    public static bool HasLinkedAncestor(FileSystemInfo item)
    {
        for (FileSystemInfo? current = item; current is not null;)
        {
            if (current.Attributes.HasFlag(FileAttributes.ReparsePoint)) return true;
            current = current is DirectoryInfo d ? d.Parent : ((FileInfo)current).Directory;
        }
        return false;
    }

    internal static bool IsReadError(Exception e) => e is IOException or UnauthorizedAccessException or System.Security.SecurityException;
}

internal sealed record SaveBuild(string Label, bool IsSingleCharacterDemo)
{
    public static SaveBuild Detect(GameInstallation installation)
    {
        // SteamGameLocator / GameContext own edition discovery. Both editions' EXE ProductVersion is the Unity engine.
        // Unity boot.config build-guid paired with PlayerSettings bundleVersion in the checked globalgamemanagers.
        var edition = installation.Profile.Edition;
        string? version = null;
        try
        {
            var path = Path.Combine(installation.GameDirectory, installation.Profile.DataDirectoryName, "boot.config");
            var info = new FileInfo(path);
            if (info.Exists && info.Length is > 0 and <= 8192 && !SaveProfileReader.HasLinkedAncestor(info))
            {
                using var stream = info.OpenRead();
                var bytes = new byte[8193];
                var count = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
                if (count < bytes.Length)
                {
                    foreach (var line in System.Text.Encoding.UTF8.GetString(bytes, 0, count).Split('\n'))
                    {
                        version = (edition, line.Trim()) switch
                        {
                            (GameEdition.Demo, "build-guid=dac1387eaaf845ebbb103e9c36d54bb5") => "7.0.1",
                            (GameEdition.Full, "build-guid=2df16ed8e9534c11a3170c8e0eaeed6d") => "1.0.2",
                            _ => null
                        };
                        if (version is not null) break;
                    }
                }
            }
        }
        catch (Exception e) when (SaveProfileReader.IsReadError(e)) { }
        return new($"{installation.Profile.EditionLabel} · {version ?? "构建版本未知"}", version == "7.0.1");
    }
}

/// <summary>Charge actual compressed and expanded bytes against one shared budget per refresh of a profile.</summary>
internal sealed class SaveJsonBudget(string root, CancellationToken token)
{
    private const int MaxInput = 4 * 1024 * 1024;
    private const int MaxExpanded = 8 * 1024 * 1024;
    private int _remaining = 64 * 1024 * 1024;

    public JsonDocument Open(SaveProfileFile file, bool gzip)
    {
        token.ThrowIfCancellationRequested();
        var info = new FileInfo(Path.Combine(root, file.RelativePath));
        if (SaveProfileReader.HasLinkedAncestor(info)) throw new IOException();
        var inputLimit = gzip ? MaxInput : 512 * 1024;
        if (info.Length > inputLimit || info.Length > _remaining) throw new SaveLimitException();
        using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = stream.Length;
        if (length > inputLimit || length > _remaining) throw new SaveLimitException();
        _remaining -= (int)length;
        var bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new IOException();
        if (gzip)
        {
            if (bytes.Length < 18 || bytes[0] != 0x1f || bytes[1] != 0x8b) throw new InvalidDataException();
            using var compressed = new MemoryStream(bytes, writable: false);
            using var decoder = new GZipStream(compressed, CompressionMode.Decompress);
            using var expanded = new MemoryStream();
            var buffer = new byte[32 * 1024];
            int count;
            while ((count = decoder.Read(buffer)) > 0)
            {
                token.ThrowIfCancellationRequested();
                if (expanded.Length + count > MaxExpanded || count > _remaining) throw new SaveLimitException();
                _remaining -= count;
                expanded.Write(buffer, 0, count);
            }
            // A truncated gzip can yield complete JSON before GZipStream encounters its missing footer.
            if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(bytes.Length - 4)) != expanded.Length)
                throw new InvalidDataException();
            return Parse(expanded.GetBuffer().AsMemory(0, (int)expanded.Length));
        }
        return Parse(bytes);
    }

    private static JsonDocument Parse(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Span.StartsWith(System.Text.Encoding.UTF8.Preamble)) bytes = bytes[3..];
        return JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 64 });
    }
}

internal sealed class SaveLimitException : IOException { }
