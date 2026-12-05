using System.Text.Json;
using System.Text.Json.Serialization;

namespace ModificationsKnown.Infrastructure.Saves;

public sealed record SaveGroup(string Id, string Name);
public sealed record SaveGroupSnapshot(string ActiveId, IReadOnlyList<SaveGroup> Groups);
public sealed class SaveGroupRecoveryRequiredException() : IOException("上一次存档组切换尚未完成，请恢复后继续。");

public interface ISaveGroupStore
{
    SaveGroupSnapshot List(string profile, CancellationToken token = default);
    SaveGroupSnapshot Create(string profile, string name, CancellationToken token = default);
    SaveGroupSnapshot Switch(string profile, string id, CancellationToken token = default);
    SaveGroupSnapshot Switch(string profile, string id, string expectedActiveId, CancellationToken token = default);
    SaveGroupSnapshot Recover(string profile, CancellationToken token = default);
}

/// <summary>The profile is the game's working directory. Only classified files cross its boundary.</summary>
public sealed class SaveGroupStore : ISaveGroupStore
{
    public const string DefaultId = "default";
    private sealed record Journal(string TargetId, [property: JsonRequired] bool Installing, SaveGroupFiles.Entry[] Outgoing, SaveGroupFiles.Entry[] Incoming);
    private sealed record Catalog(int Version, string ActiveId, SaveGroup[] Groups, [property: JsonRequired] Journal? Pending)
    {
        [JsonIgnore]
        public SaveGroupSnapshot Snapshot => new(ActiveId, Array.AsReadOnly(Groups));
    }

    private static string Normalize(string profile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profile);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profile));
        var name = Path.GetFileName(full);
        if (name.Length == 0 || name.StartsWith('.') || name.EndsWith(' ') || name.EndsWith('.') ||
            name.IndexOfAny([':', '\\', '/', '<', '>', '"', '|', '?', '*']) >= 0 ||
            full.Split(Path.DirectorySeparatorChar).Contains(".mk-groups", StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("实例存档目录无效。", nameof(profile));
        return full;
    }

    public static string GetStorageDirectory(string profile)
    {
        profile = Normalize(profile);
        return Path.Combine(Path.GetDirectoryName(profile)!, ".mk-groups", Path.GetFileName(profile));
    }

    // Keep this inode outside both directories so a recoverable instance removal can hold the same lock.
    public static IDisposable AcquireOperationLock(string profile)
    {
        var storage = GetStorageDirectory(profile);
        var locks = Path.Combine(Path.GetDirectoryName(storage)!, ".locks");
        SaveGroupFiles.EnsureDirectory(locks);
        var file = Path.Combine(locks, Path.GetFileName(storage) + ".lock");
        SaveGroupFiles.FilePresent(file);
        return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public SaveGroupSnapshot List(string profile, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var catalog = Read(profile);
        if (catalog.Pending is not null) throw new SaveGroupRecoveryRequiredException();
        return catalog.Snapshot;
    }

    public SaveGroupSnapshot Recover(string profile, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var current = Read(profile);
        if (current.Pending is null) return current.Snapshot;
        using var held = AcquireOperationLock(profile);
        return Complete(Normalize(profile), Read(profile)).Snapshot;
    }

    public SaveGroupSnapshot Create(string profile, string name, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        profile = Normalize(profile);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        name = name.Trim();
        if (!ValidName(name)) throw new ArgumentException("请输入 1 至 80 个字符的组名。", nameof(name));
        using var held = AcquireOperationLock(profile);
        var catalog = Complete(profile, Read(profile));
        if (catalog.Groups.Any(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("该实例已有同名存档组。", nameof(name));
        var group = new SaveGroup(Guid.NewGuid().ToString("N"), name);
        catalog = catalog with { Groups = [.. catalog.Groups, group] };
        Write(profile, catalog);
        return catalog.Snapshot;
    }

    public SaveGroupSnapshot Switch(string profile, string id, CancellationToken token = default) =>
        SwitchCore(profile, id, null, token);

    public SaveGroupSnapshot Switch(string profile, string id, string expectedActiveId, CancellationToken token = default) =>
        SwitchCore(profile, id, expectedActiveId, token);

    private static SaveGroupSnapshot SwitchCore(string profile, string id, string? expected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        profile = Normalize(profile);
        using var held = AcquireOperationLock(profile);
        var catalog = Complete(profile, Read(profile));
        if (expected is not null && catalog.ActiveId != expected) throw new IOException("当前存档组已改变，请刷新后重试。");
        if (!catalog.Groups.Any(g => g.Id == id)) throw new ArgumentException("存档组不存在。", nameof(id));
        if (id == catalog.ActiveId) return catalog.Snapshot;

        var storage = GetStorageDirectory(profile);
        var archive = Path.Combine(storage, catalog.ActiveId);
        var target = Path.Combine(storage, id);
        if (SaveGroupFiles.Inventory(archive, true, token).Length != 0) throw new IOException("当前组的归档目录非空，已保留原件。");
        var outgoing = SaveGroupFiles.Inventory(profile, false, token);
        var incoming = SaveGroupFiles.Inventory(target, true, token);
        ValidateEntries(outgoing);
        ValidateEntries(incoming);
        var leaving = outgoing.Select(e => e.Path).ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var entry in outgoing)
            if (SaveGroupFiles.FilePresent(Path.Combine(archive, entry.Path))) throw new IOException("归档目标已存在，已保留原件。");
        foreach (var entry in incoming)
            if (SaveGroupFiles.FilePresent(Path.Combine(profile, entry.Path)) && !leaving.Contains(entry.Path))
                throw new IOException("目标文件已存在，已保留原件。");

        token.ThrowIfCancellationRequested();
        // After this commit the intent survives cancellation or a process exit. Finish or replay it.
        catalog = catalog with { Pending = new(id, false, outgoing, incoming) };
        Write(profile, catalog);
        return Complete(profile, catalog).Snapshot;
    }

    private static Catalog Complete(string profile, Catalog catalog)
    {
        if (catalog.Pending is not { } plan) return catalog;
        var storage = GetStorageDirectory(profile);
        if (!plan.Installing)
        {
            foreach (var entry in plan.Outgoing) SaveGroupFiles.Transfer(entry, profile, Path.Combine(storage, catalog.ActiveId));
            // Persist the phase before reusing any outgoing path for the incoming group's file.
            catalog = catalog with { Pending = plan with { Installing = true } };
            Write(profile, catalog);
        }
        SaveGroupFiles.RemoveEmptySaveDirectories(profile, plan.Outgoing);
        foreach (var entry in plan.Incoming) SaveGroupFiles.Transfer(entry, Path.Combine(storage, plan.TargetId), profile);
        catalog = catalog with { ActiveId = plan.TargetId, Pending = null };
        Write(profile, catalog);
        return catalog;
    }

    private static Catalog Read(string profile)
    {
        profile = Normalize(profile);
        SaveGroupPath.DirectoryPresent(profile);
        var storage = GetStorageDirectory(profile);
        var file = Path.Combine(storage, "catalog.json");
        if (!SaveGroupFiles.FilePresent(file))
        {
            if (!SaveGroupPath.DirectoryPresent(storage) || Directory.EnumerateFileSystemEntries(storage).All(IsPendingWrite))
                return new(1, DefaultId, [new(DefaultId, "默认组")], null);
            // A writer may just have committed its first catalog while a read-only browser was enumerating.
            if (!SaveGroupFiles.FilePresent(file)) throw new IOException("存档组索引缺失，已保留现有仓库。");
        }
        Catalog? catalog;
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            catalog = JsonSerializer.Deserialize<Catalog>(stream);
        }
        catch (JsonException ex) { throw new InvalidDataException("无法读取存档组索引。", ex); }
        if (catalog is not { Version: 1, Groups.Length: > 0 } ||
            catalog.Groups.Any(g => g is null || !ValidId(g.Id) || !ValidName(g.Name)) ||
            !catalog.Groups.Any(g => g.Id == DefaultId) || !catalog.Groups.Any(g => g.Id == catalog.ActiveId) ||
            catalog.Groups.Select(g => g.Id).Distinct().Count() != catalog.Groups.Length ||
            catalog.Groups.Select(g => g.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != catalog.Groups.Length)
            throw new InvalidDataException("存档组索引无效。");
        if (catalog.Pending is { } plan)
        {
            if (plan.TargetId == catalog.ActiveId || !catalog.Groups.Any(g => g.Id == plan.TargetId))
                throw new InvalidDataException("存档组事务无效。");
            ValidateEntries(plan.Outgoing);
            ValidateEntries(plan.Incoming);
        }
        return catalog;
    }

    private static bool IsPendingWrite(string path) => Path.GetExtension(path) == ".tmp" &&
        Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _);
    private static bool ValidId(string id) => id == DefaultId || Guid.TryParseExact(id, "N", out var guid) && guid.ToString("N") == id;
    private static bool ValidName(string name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 80 && name == name.Trim() && !name.Any(char.IsControl);

    private static void ValidateEntries(SaveGroupFiles.Entry[]? entries)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (entries is null || entries.Any(e => e is null || !SaveGroupFiles.ValidPath(e.Path) || !paths.Add(e.Path) ||
            e.Sha256 is not { Length: 64 } || !e.Sha256.All(char.IsAsciiHexDigit))) throw new InvalidDataException("存档组事务文件清单无效。");
    }

    private static void Write(string profile, Catalog catalog)
    {
        var storage = GetStorageDirectory(profile);
        SaveGroupFiles.EnsureDirectory(storage);
        var file = Path.Combine(storage, "catalog.json");
        SaveGroupFiles.FilePresent(file);
        var staging = Path.Combine(storage, Guid.NewGuid().ToString("N") + ".tmp");
        using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, catalog);
            stream.Flush(flushToDisk: true);
        }
        SaveGroupFiles.Rename(staging, file, replace: true);
    }
}
