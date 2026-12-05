using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModificationsKnown.Infrastructure.Saves;

namespace ModificationsKnown.Tests;

public class SaveGroupStoreTests
{
    [Fact]
    public void LegacyProfileAndMissingProfileStayUntouchedUntilFirstWrite()
    {
        using var temp = new TempDirectory();
        var store = new SaveGroupStore();
        var profile = Path.Combine(temp.Path, "full");
        Assert.Equal("default", store.List(profile).ActiveId);
        Assert.Equal("default", store.Recover(profile).ActiveId);
        Assert.Empty(Directory.EnumerateFileSystemEntries(temp.Path));
        temp.CreateFile("full/save.sv", "old");
        Assert.Equal("默认组", Assert.Single(store.List(profile).Groups).Name);
        Assert.False(Directory.Exists(Path.Combine(temp.Path, ".mk-groups")));
    }

    [Fact]
    public void SwitchPreservesSharedFilesAndOtherInstanceThroughRoundTrip()
    {
        using var temp = new TempDirectory();
        var profile = temp.CreateDirectory("full");
        var demo = temp.CreateFile("demo/save.sv", "demo");
        var shared = new[] { "config.json", "Player.log", "future.json", ".mk-save-profile", "mp_rules.json", "mp_rule_presets.json", "mp_save/future.json" };
        foreach (var path in shared) temp.CreateFile("full/" + path, path);
        var owned = new[] { "save.sv", "slot_2.sv", "slot_2.sv.meta", "qol_slots.json", "slot_2.client.json",
            "mp_save/save.sv", "mp_save/mp_rules.json", "mp_save/STEAM_17/save.sv" };
        foreach (var path in owned) temp.CreateFile("full/" + path, "original:" + path);
        var store = new SaveGroupStore();
        var created = store.Create(profile, "第二组");
        var id = created.Groups.Single(g => g.Name == "第二组").Id;
        Assert.Equal("default", created.ActiveId);
        Assert.Equal(id, store.Switch(profile, id, "default").ActiveId);
        Assert.All(owned, path => Assert.False(File.Exists(Path.Combine(profile, path))));
        Assert.All(shared, path => Assert.Equal(path, File.ReadAllText(Path.Combine(profile, path))));
        Assert.False(Directory.Exists(Path.Combine(profile, "mp_save", "STEAM_17")));
        temp.CreateFile("full/save.sv", "second");
        temp.CreateFile("full/config.json", "updated");
        Assert.Equal("default", new SaveGroupStore().Switch(profile, "default").ActiveId);
        Assert.All(owned, path => Assert.Equal("original:" + path, File.ReadAllText(Path.Combine(profile, path))));
        Assert.All(shared, path => Assert.Equal(path == "config.json" ? "updated" : path, File.ReadAllText(Path.Combine(profile, path))));
        Assert.Equal("demo", File.ReadAllText(demo));
        Assert.Equal("default", store.List(Path.GetDirectoryName(demo)!).ActiveId);
        Assert.Throws<IOException>(() => store.Switch(profile, id, id));
        store.Switch(profile, id);
        Assert.Equal("second", File.ReadAllText(Path.Combine(profile, "save.sv")));
    }

    [Theory]
    [InlineData(false, false)] // first rename completed, still archiving
    [InlineData(true, false)] // archived, same live name now available
    [InlineData(true, true)]  // incoming file installed, final catalog still pending
    public void RestartReplaysCommittedIntentAcrossEitherRename(bool installing, bool installed)
    {
        using var temp = new TempDirectory();
        var profile = temp.CreateDirectory("full");
        var store = new SaveGroupStore();
        var target = store.Create(profile, "Second").Groups[^1].Id;
        var storage = SaveGroupStore.GetStorageDirectory(profile);
        WriteArchiveFile(storage, "default", "save.sv", "old");
        if (installed) temp.CreateFile("full/save.sv", "new");
        else WriteArchiveFile(storage, target, "save.sv", "new");
        SeedPending(storage, target, installing, "save.sv");
        Assert.Throws<SaveGroupRecoveryRequiredException>(() => store.List(profile));
        Assert.Equal(installed, File.Exists(Path.Combine(profile, "save.sv")));
        Assert.Equal(target, store.Recover(profile).ActiveId);
        Assert.Equal("new", File.ReadAllText(Path.Combine(profile, "save.sv")));
        Assert.Equal(target, store.Recover(profile).ActiveId);
        store.Switch(profile, "default");
        Assert.Equal("old", File.ReadAllText(Path.Combine(profile, "save.sv")));
    }

    [Fact]
    public void RecoveryKeepsBothFilesOnCollisionAndResumesAfterUserResolvesIt()
    {
        using var temp = new TempDirectory();
        var profile = temp.CreateDirectory("full");
        var store = new SaveGroupStore();
        var target = store.Create(profile, "Second").Groups[^1].Id;
        var storage = SaveGroupStore.GetStorageDirectory(profile);
        WriteArchiveFile(storage, "default", "save.sv", "old");
        WriteArchiveFile(storage, target, "save.sv", "new");
        var collision = temp.CreateFile("full/save.sv", "unexpected");
        SeedPending(storage, target, true, "save.sv");
        Assert.Throws<IOException>(() => store.Recover(profile));
        Assert.Equal("unexpected", File.ReadAllText(collision));
        Assert.Equal("new", File.ReadAllText(Path.Combine(storage, target, "save.sv")));
        File.Move(collision, Path.Combine(profile, "recovered.txt"));
        Assert.Equal(target, store.Recover(profile).ActiveId);
        Assert.Equal("new", File.ReadAllText(collision));
    }

    [Fact]
    public void ConflictingArchiveBlocksBeforeJournalOrFileMovement()
    {
        using var temp = new TempDirectory();
        var profile = temp.CreateDirectory("full");
        var store = new SaveGroupStore();
        var target = store.Create(profile, "Second").Groups[^1].Id;
        var source = temp.CreateFile("full/save.sv", "live");
        var storage = SaveGroupStore.GetStorageDirectory(profile);
        WriteArchiveFile(storage, "default", "slot_4.sv", "conflict");
        Assert.Throws<IOException>(() => store.Switch(profile, target));
        Assert.Equal("default", store.List(profile).ActiveId);
        Assert.Equal("live", File.ReadAllText(source));
        Assert.Equal("conflict", File.ReadAllText(Path.Combine(storage, "default", "slot_4.sv")));
    }

    [Fact]
    public void LockRejectsOtherWritersAndCleanCatalogCanBeReadWithoutIt()
    {
        using var temp = new TempDirectory();
        var profile = temp.CreateDirectory("full");
        var store = new SaveGroupStore();
        var created = store.Create(profile, "Second");
        using (SaveGroupStore.AcquireOperationLock(profile))
        {
            Assert.Throws<IOException>(() => new SaveGroupStore().Create(profile, "Third"));
            Assert.Throws<IOException>(() => new SaveGroupStore().Switch(profile, created.Groups[^1].Id));
            Assert.Equal("default", store.Recover(profile).ActiveId);
        }
        Assert.Throws<ArgumentException>(() => store.Create(profile, " second "));
        Assert.Equal(3, store.Create(profile, "Third").Groups.Count);
    }

    [Theory]
    [InlineData("../outside.sv")]
    [InlineData("some/../../outside.sv")]
    [InlineData("config.json")]
    public void AlteredJournalCannotTakeFilesOutsideItsAllowlist(string relative)
    {
        using var temp = new TempDirectory();
        var profile = temp.CreateDirectory("full");
        var store = new SaveGroupStore();
        var target = store.Create(profile, "Second").Groups[^1].Id;
        var outside = temp.CreateFile("outside.sv", "old");
        var shared = temp.CreateFile("full/config.json", "old");
        SeedPending(SaveGroupStore.GetStorageDirectory(profile), target, false, relative);
        Assert.Throws<InvalidDataException>(() => store.Recover(profile));
        Assert.Equal("old", File.ReadAllText(outside));
        Assert.Equal("old", File.ReadAllText(shared));
    }

    [Fact]
    public void LinkedFilesAndArchiveParentsAreNeverFollowed()
    {
        if (OperatingSystem.IsWindows()) return; // Developer Mode is not a test prerequisite.
        using var temp = new TempDirectory();
        var profile = temp.CreateDirectory("full");
        var store = new SaveGroupStore();
        var target = store.Create(profile, "Second").Groups[^1].Id;
        var external = temp.CreateFile("external/slot_2.sv", "original");
        File.CreateSymbolicLink(Path.Combine(profile, "save.sv"), external);
        Assert.Throws<IOException>(() => store.Switch(profile, target));
        Assert.Equal("default", store.List(profile).ActiveId);
        Directory.CreateSymbolicLink(Path.Combine(SaveGroupStore.GetStorageDirectory(profile), target), Path.GetDirectoryName(external)!);
        File.Move(Path.Combine(profile, "save.sv"), Path.Combine(profile, "elsewhere.link"));
        Assert.Throws<IOException>(() => store.Switch(profile, target));
        Assert.Equal("original", File.ReadAllText(external));
    }

    private static void SeedPending(string storage, string target, bool installing, string path)
    {
        // Construct the persisted state of a process killed between an atomic rename and its next catalog write.
        var file = Path.Combine(storage, "catalog.json");
        var catalog = JsonNode.Parse(File.ReadAllText(file))!;
        object Entry(string bytes) => new { Path = path, Sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(bytes))) };
        catalog["Pending"] = JsonSerializer.SerializeToNode(new
        {
            TargetId = target, Installing = installing, Outgoing = new[] { Entry("old") }, Incoming = new[] { Entry("new") }
        });
        File.WriteAllText(file, catalog.ToJsonString());
    }

    private static void WriteArchiveFile(string storage, string id, string path, string content)
    {
        var parent = Path.Combine(storage, id);
        Directory.CreateDirectory(parent);
        File.WriteAllText(Path.Combine(parent, path), content);
    }
}
