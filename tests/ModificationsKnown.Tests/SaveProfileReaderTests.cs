using System.IO.Compression;
using System.Text;
using ModificationsKnown.Core.Games;
using ModificationsKnown.Infrastructure.Saves;

namespace ModificationsKnown.Tests;

public class SaveProfileReaderTests
{
    private const string DemoBody = "\"body\":{},\"limbs\":[],\"items\":[],\"biome\":2,\"runTime\":3750,\"cId\":71";
    private const string DemoBuild = "dac1387eaaf845ebbb103e9c36d54bb5";

    [Theory]
    [InlineData(DemoBuild, false, "", "Experiment（推断")]
    [InlineData("unknown-build", false, "", "角色未知")]
    [InlineData(DemoBuild, true, "", "角色未知")]
    [InlineData(DemoBuild, false, ",\"character\":83", "角色未知")]
    [InlineData(DemoBuild, false, ",\"character\":null", "角色未知")]
    [InlineData(DemoBuild, false, ",\"customSpecies\":1", "角色未知")]
    public void DemoInferenceRequiresVerifiedUnextendedSingleCharacterSave(string build, bool loader, string extra, string character)
    {
        using var temp = new TempDirectory();
        var profile = temp.CreateDirectory("profile");
        var game = Game(temp, KnownGameProfiles.Demo, build, loader);
        Gzip(profile, "save.sv", "{" + DemoBody + extra + "}");
        var file = Assert.Single(SaveProfileReader.Read(profile, game).Files);
        Assert.Contains(character, file.Detail);
        Assert.Contains("续玩层级 3", file.Detail);
        Assert.Contains("1:02:30", file.Detail);
    }

    [Fact]
    public void QolMetadataWinsPerFieldAndBrokenFilesStayVisible()
    {
        using var temp = new TempDirectory();
        var profile = temp.CreateDirectory("profile");
        var game = Game(temp, KnownGameProfiles.Full);
        Gzip(profile, "slot_1.sv", "{" + DemoBody + ",\"character\":1}");
        File.WriteAllText(Path.Combine(profile, "slot_1.sv.meta"), """{"BiomeIndex":7,"IGTSeconds":12,"SeedValue":17}""");
        File.WriteAllText(Path.Combine(profile, "qol_slots.json"), """{"Slots":[1,3],"Names":{"1":"Custom"}}""");
        File.WriteAllText(Path.Combine(profile, "slot_2.sv.meta"), """{"Timestamp":"\uDEAD"}""");
        Gzip(profile, "slot_2.sv", "{" + DemoBody + ",\"character\":2}");
        File.WriteAllText(Path.Combine(profile, "slot_3.sv"), "broken");
        File.WriteAllText(Path.Combine(profile, "slot_3.sv.meta"), """{"BiomeIndex":3}""");
        File.WriteAllText(Path.Combine(profile, "other.save"), "{\"character\":1}");
        var files = SaveProfileReader.Read(profile, game).Files;
        var slot = files.Single(f => f.RelativePath == "slot_1.sv");
        Assert.Contains("QoL", slot.Format);
        Assert.Contains("8", slot.Detail);
        Assert.Contains("0:00:12", slot.Detail);
        Assert.Contains("17", slot.Detail);
        Assert.Contains("Milky", slot.Detail);
        Assert.Contains("Dune", files.Single(f => f.RelativePath == "slot_2.sv").Detail);
        var damaged = files.Single(f => f.RelativePath == "slot_3.sv");
        Assert.Contains("4", damaged.Detail);
        Assert.Contains("无法解读", damaged.Detail);
        Assert.Contains("无法解读", files.Single(f => f.RelativePath == "other.save").Detail);
    }

    [Fact]
    public void TogetherWorldPlayerRulesAndQolBundlesHaveDistinctRoles()
    {
        using var temp = new TempDirectory();
        var game = Game(temp, KnownGameProfiles.Full);
        var profile = temp.CreateDirectory("profile");
        foreach (var name in new[] { "mp_save", "slot_5.mp" })
        {
            var session = temp.CreateDirectory("profile", name);
            File.WriteAllText(Path.Combine(session, "mp_rules.json"), """{"MPVERSION":"5.5.6","GAMEVERSION":"1.0.2","LEVEL":true,"PLRPOS":{"STEAM_private":{}},"PLRCHARS":{"STEAM_private":1}}""");
            Gzip(session, "save.sv", "{" + DemoBody + "}");
            Gzip(temp.CreateDirectory("profile", name, "STEAM_private"), "save.sv", "{" + DemoBody + ",\"character\":1}");
            File.WriteAllText(Path.Combine(session, "world_tiles.bin"), "tiles");
        }
        File.WriteAllText(Path.Combine(profile, "slot_6.client.json"), """{"items":[{},{}]}""");
        Gzip(temp.CreateDirectory("profile", "co-op"), "save.sv", "{" + DemoBody + "}");
        var files = SaveProfileReader.Read(profile, game).Files;
        foreach (var name in new[] { "mp_save", "slot_5.mp" })
        {
            var header = files.Single(f => f.RelativePath == Path.Combine(name, "mp_rules.json"));
            Assert.Contains("5.5.6", header.Detail);
            Assert.Contains("玩家 1", header.Detail);
            Assert.DoesNotContain("private", header.Detail);
            Assert.Contains("世界", files.Single(f => f.RelativePath == Path.Combine(name, "save.sv")).Format);
            Assert.Contains("Milky", files.Single(f => f.RelativePath == Path.Combine(name, "STEAM_private", "save.sv")).Detail);
            Assert.Contains("Together", files.Single(f => f.RelativePath == Path.Combine(name, "world_tiles.bin")).Format);
        }
        Assert.Contains("物品 2", files.Single(f => f.RelativePath == "slot_6.client.json").Detail);
        Assert.Contains("无法解读", files.Single(f => f.RelativePath == Path.Combine("co-op", "save.sv")).Detail);
    }

    [Fact]
    public void OversizedJsonAndDirectoryLinksLeaveOtherEntriesReadable()
    {
        using var temp = new TempDirectory();
        var profile = temp.CreateDirectory("profile");
        var game = Game(temp, KnownGameProfiles.Full);
        Gzip(profile, "save.sv", "{" + DemoBody + ",\"character\":0}");
        Gzip(profile, "slot_1.sv", "{\"padding\":\"" + new string('a', 9 * 1024 * 1024) + "\"}");
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(Path.Combine(profile, "back"), profile);
            File.CreateSymbolicLink(Path.Combine(profile, "slot_2.sv"), Path.Combine(profile, "save.sv"));
        }
        var result = SaveProfileReader.Read(profile, game);
        Assert.Equal(2, result.Files.Count);
        Assert.Contains("Experiment", result.Files.Single(f => f.RelativePath == "save.sv").Detail);
        Assert.Contains("上限", result.Files.Single(f => f.RelativePath == "slot_1.sv").Detail);
        Assert.Throws<OperationCanceledException>(() => SaveProfileReader.Read(profile, game, new CancellationToken(true)));
    }

    [Fact]
    public void InventorySignalsPartialListingsForWideAndDeepTrees()
    {
        using var temp = new TempDirectory();
        var game = Game(temp, KnownGameProfiles.Full);
        var wide = temp.CreateDirectory("wide");
        for (var i = 0; i < 1025; i++) File.WriteAllText(Path.Combine(wide, $"file{i}.log"), "");
        var result = SaveProfileReader.Read(wide, game);
        Assert.Equal(1024, result.Files.Count);
        Assert.Contains("上限", result.Notice);
        var backup = Path.Combine(temp.Path, "backup");
        Assert.Equal(1025, SaveProfileBackup.Copy(wide, backup));
        Assert.Equal(1025, Directory.EnumerateFiles(backup).Count());

        var deep = temp.CreateDirectory("deep");
        var child = deep;
        for (var i = 0; i < 10; i++) child = Directory.CreateDirectory(Path.Combine(child, "child")).FullName;
        Gzip(child, "save.sv", "{" + DemoBody + "}");
        var depthResult = SaveProfileReader.Read(deep, game);
        Assert.Empty(depthResult.Files);
        Assert.Contains("深度上限", depthResult.Notice);
    }

    [Fact]
    public void BackupRejectsTargetInsideProfileOrPointingBackThroughLinks()
    {
        using var temp = new TempDirectory();
        var profile = temp.CreateDirectory("profile");
        Assert.Throws<IOException>(() => SaveProfileBackup.Copy(profile, Path.Combine(profile, "nested")));
        if (OperatingSystem.IsWindows()) return;
        var link = Path.Combine(temp.Path, "live");
        Directory.CreateSymbolicLink(link, profile);
        Assert.Throws<IOException>(() => SaveProfileBackup.Copy(profile, link));
        Assert.Throws<IOException>(() => SaveProfileBackup.Copy(profile, Path.Combine(link, "nested")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(profile));
    }

    [Fact]
    public void IsolatedClientSnapshotDisablesStockDemoInference()
    {
        using var temp = new TempDirectory();
        var game = Game(temp, KnownGameProfiles.Demo, DemoBuild);
        var profile = temp.CreateDirectory("profile");
        Gzip(profile, "save.sv", "{" + DemoBody + "}");
        File.WriteAllText(Path.Combine(profile, "slot_6.client.json"), "{}");
        Assert.Contains("角色未知", SaveProfileReader.Read(profile, game).Files.Single(f => f.RelativePath == "save.sv").Detail);
    }

    [Fact]
    public void TruncatedGzipWithCompleteJsonIsStillReportedAsUnreadable()
    {
        using var temp = new TempDirectory();
        var game = Game(temp, KnownGameProfiles.Full);
        var profile = temp.CreateDirectory("profile");
        Gzip(profile, "save.sv", "{" + DemoBody + "}");
        using (var file = File.OpenWrite(Path.Combine(profile, "save.sv"))) file.SetLength(file.Length - 8);
        Assert.Contains("无法解读", Assert.Single(SaveProfileReader.Read(profile, game).Files).Detail);
    }

    private static GameInstallation Game(TempDirectory temp, GameProfile edition, string build = "unknown", bool loader = false)
    {
        var game = temp.CreateDirectory("game");
        temp.CreateFile(Path.Combine("game", edition.DataDirectoryName, "boot.config"), "build-guid=" + build + "\n");
        return new GameInstallation(edition, game, null, loader, loader);
    }

    private static void Gzip(string dir, string name, string json)
    {
        using var file = File.Create(Path.Combine(dir, name));
        using var gzip = new GZipStream(file, CompressionLevel.Fastest);
        gzip.Write(Encoding.UTF8.GetBytes(json));
    }
}
