using System.IO.Compression;
using ModificationsKnown.Core.Games;
using ModificationsKnown.Core.Mods;
using ModificationsKnown.Infrastructure.BepInEx;
using ModificationsKnown.Infrastructure.Installation;

namespace ModificationsKnown.Tests;

public sealed class PackageUpdateServiceTests
{
    private static GameInstallation Installation(string root) =>
        new(KnownGameProfiles.Full, root, null, HasBepInEx: true, HasPluginsDirectory: true);

    private static string Zip(TempDirectory temp, string name, params (string Path, string Content)[] files)
    {
        var archivePath = Path.Combine(temp.Path, name);
        using var stream = File.Create(archivePath);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var (path, content) in files)
        {
            using var writer = new StreamWriter(archive.CreateEntry(path).Open());
            writer.Write(content);
        }

        return archivePath;
    }

    private static async Task<(PackageUpdateService Service, InstalledMod Target, GameInstallation Game)> SetupAsync(
        TempDirectory temp)
    {
        Directory.CreateDirectory(Path.Combine(temp.Path, "BepInEx", "plugins"));
        Directory.CreateDirectory(Path.Combine(temp.Path, "BepInEx", "patchers"));
        var old = Zip(temp, "old.zip", ("BepInEx/plugins/Together/Together.dll", "old"));
        var installer = new ArchiveModInstaller();
        var game = Installation(temp.Path);
        var oldResult = await installer.InstallArchiveAsync(
            game, old, source: PackageSource.Nexus("Together", "scavprototype", "67", "uid", "f1", "1.0"));
        Assert.True(oldResult.AllSucceeded, oldResult.Message);

        var manager = new BepInExModManager();
        var operations = new ModOperationService(manager, installer);
        var target = Assert.Single(await manager.ScanAsync(game), mod => mod.PackageId == "Together");
        return (new PackageUpdateService(operations), target, game);
    }

    [Fact]
    public async Task ReplacesPackageAndAuxiliaryFilesTogether()
    {
        using var temp = new TempDirectory();
        var (service, target, game) = await SetupAsync(temp);
        var archive = Zip(
            temp,
            "new.zip",
            ("BepInEx/plugins/Together/Together.dll", "new"),
            ("BepInEx/plugins/CUCoreLib.dll", "core"),
            ("BepInEx/patchers/CT_AutoUpdateApplier.dll", "patcher"));

        var result = await service.InstallReplacingAsync(
            game, target, archive,
            PackageSource.Nexus("Together", "scavprototype", "67", "uid", "f2", "1.1"),
            keepBackup: false);

        Assert.True(result.Success, result.Message);
        Assert.Equal("new", File.ReadAllText(Path.Combine(temp.Path, "BepInEx", "plugins", "Together", "Together.dll")));
        Assert.True(File.Exists(Path.Combine(temp.Path, "BepInEx", "plugins", "CUCoreLib.dll")));
        Assert.True(File.Exists(Path.Combine(temp.Path, "BepInEx", "patchers", "CT_AutoUpdateApplier.dll")));
        Assert.False(Directory.Exists(target.DirectoryPath + ".mk-old-" + "*"));
    }

    [Fact]
    public async Task RestoresOldPackageWhenArchiveHasNoTargetPackage()
    {
        using var temp = new TempDirectory();
        var (service, target, game) = await SetupAsync(temp);
        var archive = Zip(temp, "wrong.zip", ("BepInEx/plugins/Other/Other.dll", "other"));

        var result = await service.InstallReplacingAsync(
            game, target, archive, PackageSource.Local, keepBackup: false);

        Assert.False(result.Success);
        Assert.Equal("old", File.ReadAllText(Path.Combine(temp.Path, "BepInEx", "plugins", "Together", "Together.dll")));
        Assert.True(Directory.Exists(Path.Combine(temp.Path, "BepInEx", "plugins", "Together")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Disabled_dll_conflict_leaves_old_package_and_auxiliary_files_untouched(bool existingPatcher)
    {
        using var temp = new TempDirectory();
        var (service, target, game) = await SetupAsync(temp);
        var manager = new BepInExModManager();
        Assert.True((await manager.SetEnabledAsync(game, target, false)).Success);
        var disabled = Assert.Single(await manager.ScanAsync(game));
        var patcher = Path.Combine(game.BepInExDirectory, "patchers", "X.dll");
        var loose = Path.Combine(game.PluginsDirectory, "Core.dll");
        var existing = existingPatcher ? patcher : loose;
        var absent = existingPatcher ? loose : patcher;
        File.WriteAllText(existing, "original");
        var archive = Zip(temp, "conflict.zip",
            ("BepInEx/plugins/Together/Together.dll", "new"),
            ("BepInEx/plugins/Together/Together.dll.disabled", "conflicting"),
            ("BepInEx/plugins/Core.dll", "new core"),
            ("BepInEx/patchers/X.dll", "new patcher"));

        var result = await service.InstallReplacingAsync(game, disabled, archive, target.Source!, false);

        Assert.False(result.Success);
        Assert.Equal("original", File.ReadAllText(existing));
        Assert.False(File.Exists(absent));
        var restored = Assert.Single(await manager.ScanAsync(game), mod => mod.PackageId == target.PackageId);
        Assert.False(restored.IsEnabled);
        Assert.Equal(target.Manifest!.LocalId, restored.Manifest!.LocalId);
        Assert.Equal("old", File.ReadAllText(Assert.Single(restored.Plugins).FilePath));
        Assert.Empty(Directory.EnumerateDirectories(game.PluginsDirectory, "*.mk-old-*"));
        Assert.Contains("冲突", result.Message);
    }

    [Fact]
    public async Task Same_version_with_changed_files_still_warns_for_disabled_package()
    {
        using var temp = new TempDirectory();
        var (service, target, game) = await SetupAsync(temp);
        var manager = new BepInExModManager();
        Assert.True((await manager.SetEnabledAsync(game, target, false)).Success);
        var disabled = Assert.Single(await manager.ScanAsync(game));
        var archive = Zip(temp, "same-version.zip", ("BepInEx/plugins/Together/Together.dll", "new"));
        var result = await service.InstallReplacingAsync(game, disabled, archive, target.Source!, false);

        Assert.True(result.Success, result.Message);
        Assert.True(result.Warning);
        Assert.Contains("版本记录仍为 1.0", result.Message);
        var updated = Assert.Single(await manager.ScanAsync(game));
        Assert.False(updated.IsEnabled);
        Assert.Empty(updated.MissingFiles);
        Assert.Equal("new", File.ReadAllText(Assert.Single(updated.Plugins).FilePath));
    }

    [Fact]
    public async Task Stale_managed_row_cannot_replace_a_new_installation_at_the_same_path()
    {
        using var temp = new TempDirectory();
        var (service, target, game) = await SetupAsync(temp);
        var first = Zip(temp, "first.zip", ("BepInEx/plugins/Together/Together.dll", "first"));
        var second = Zip(temp, "second.zip", ("BepInEx/plugins/Together/Together.dll", "second"),
            ("BepInEx/patchers/X.dll", "patcher"));
        Assert.True((await service.InstallReplacingAsync(game, target, first, target.Source!, false)).Success);
        var current = Assert.Single(await new BepInExModManager().ScanAsync(game));
        Assert.NotEqual(target.Manifest!.LocalId, current.Manifest!.LocalId);

        var result = await service.InstallReplacingAsync(game, target, second, target.Source!, false);

        Assert.False(result.Success);
        Assert.Equal("first", File.ReadAllText(Assert.Single(current.Plugins).FilePath));
        Assert.False(File.Exists(Path.Combine(game.BepInExDirectory, "patchers", "X.dll")));
        Assert.Empty(Directory.EnumerateDirectories(game.PluginsDirectory, "*.mk-old-*"));
    }

    [Fact]
    public async Task Rejects_a_package_from_another_installation_before_staging()
    {
        using var temp = new TempDirectory();
        using var other = new TempDirectory();
        var (service, target, _) = await SetupAsync(temp);
        var game = Installation(other.Path);
        Directory.CreateDirectory(game.PluginsDirectory);
        var archive = Zip(temp, "new.zip", ("BepInEx/plugins/Together/Together.dll", "new"));
        var result = await service.InstallReplacingAsync(game, target, archive, target.Source!, false);

        Assert.False(result.Success);
        Assert.Empty(Directory.GetFileSystemEntries(game.PluginsDirectory));
        Assert.Equal("old", File.ReadAllText(Assert.Single(target.Plugins).FilePath));
    }

    private sealed class FailingCompletion : IProgress<double>
    {
        public void Report(double value)
        {
            if (value == 1) throw new InvalidOperationException("Completion observer failed");
        }
    }

    [Fact]
    public async Task Completion_notification_cannot_undo_only_the_committed_package()
    {
        using var temp = new TempDirectory();
        var (service, target, game) = await SetupAsync(temp);
        var archive = Zip(temp, "new.zip", ("BepInEx/plugins/Together/Together.dll", "updated"),
            ("BepInEx/patchers/X.dll", "patcher"));
        var result = await service.InstallReplacingAsync(game, target, archive, target.Source!, false, new FailingCompletion());

        Assert.True(result.Success, result.Message);
        Assert.Equal("updated", File.ReadAllText(Assert.Single(target.Plugins).FilePath));
        Assert.Equal("patcher", File.ReadAllText(Path.Combine(game.BepInExDirectory, "patchers", "X.dll")));
    }

    [Fact]
    public async Task SameContentStillRecordsNewSourceVersion()
    {
        using var temp = new TempDirectory();
        var (service, target, game) = await SetupAsync(temp);
        var archive = Zip(temp, "same.zip", ("BepInEx/plugins/Together/Together.dll", "old"));

        var result = await service.InstallReplacingAsync(
            game,
            target,
            archive,
            PackageSource.Nexus("Together", "scavprototype", "67", "uid", "f3", "1.1"),
            keepBackup: false);

        Assert.True(result.Success, result.Message);
        Assert.False(result.Warning, result.Message);
        var refreshed = await new BepInExModManager().ScanAsync(game);
        var updated = Assert.Single(refreshed, mod => mod.PackageId == "Together");
        Assert.Equal("1.1", updated.UpdateVersion);
    }
}
