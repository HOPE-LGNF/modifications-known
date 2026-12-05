using ModificationsKnown.App.Services;
using ModificationsKnown.Core.Games;
using ModificationsKnown.Infrastructure.Saves;

namespace ModificationsKnown.App.Tests;

public sealed class SaveLaunchIntegrationTests
{
    [Fact]
    public void GateExcludesASecondOperationUntilTheOwningLeaseIsReleased()
    {
        var gate = new SaveOperationGate();
        var first = gate.TryEnter();
        Assert.NotNull(first);
        Assert.Null(gate.TryEnter());
        first.Dispose();
        using var second = gate.TryEnter();
        Assert.NotNull(second);
        first.Dispose();
        Assert.Null(gate.TryEnter());
    }

    [Fact]
    public async Task WindowsLaunchAndGroupSelectionKeepTwoEditionsSettingsSeparate()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("mk-junction-fixture-");
        var live = Path.Combine(root.FullName, "simulated-local-low", "game");
        var service = new SaveIsolationService(profilesRoot: Path.Combine(root.FullName, "profiles"), liveSaveDirectory: live);
        var full = new GameInstallation(KnownGameProfiles.Full, Path.Combine(root.FullName, "full"), null, false, false);
        var demo = new GameInstallation(KnownGameProfiles.Demo, Path.Combine(root.FullName, "demo"), null, false, false);
        var store = new SaveGroupStore();
        try
        {
            var fullProfile = service.GetProfileDirectory(full);
            var demoProfile = service.GetProfileDirectory(demo);
            foreach (var (profile, label) in new[] { (fullProfile, "Full"), (demoProfile, "Demo") })
            {
                Directory.CreateDirectory(profile);
                File.WriteAllText(Path.Combine(profile, "save.sv"), label + " A");
                File.WriteAllText(Path.Combine(profile, "mp_settings.json"), label + " settings");
            }
            var prepared = await service.PrepareAsync(full);
            Assert.True(prepared.Success, prepared.Message);
            Assert.True(new SaveProfileSource(service).IsLive(fullProfile));
            var groupId = store.Create(fullProfile, "B").Groups.Last().Id;
            store.Switch(fullProfile, groupId);
            Assert.False(File.Exists(Path.Combine(live, "save.sv")));
            Assert.Equal("Full settings", File.ReadAllText(Path.Combine(live, "mp_settings.json")));
            File.WriteAllText(Path.Combine(live, "mp_settings.json"), "changed in B");
            File.WriteAllText(Path.Combine(live, "save.sv"), "Full B");
            store.Switch(fullProfile, "default", groupId);
            Assert.Equal("Full A", File.ReadAllText(Path.Combine(live, "save.sv")));
            Assert.Equal("changed in B", File.ReadAllText(Path.Combine(live, "mp_settings.json")));
            Assert.False((await service.PrepareAsync(demo, alreadyRunning: true)).Success);
            Assert.Equal("Full A", File.ReadAllText(Path.Combine(live, "save.sv")));
            Assert.True((await service.PrepareAsync(demo)).Success);
            Assert.Equal("Demo A", File.ReadAllText(Path.Combine(live, "save.sv")));
            Assert.Equal("Demo settings", File.ReadAllText(Path.Combine(live, "mp_settings.json")));
            Assert.True((await service.PrepareAsync(full)).Success);
            new SaveGroupStore().Switch(fullProfile, groupId);
            Assert.Equal("Full B", File.ReadAllText(Path.Combine(live, "save.sv")));
            Assert.Equal("changed in B", File.ReadAllText(Path.Combine(live, "mp_settings.json")));
        }
        finally
        {
            if (Directory.Exists(live) && File.GetAttributes(live).HasFlag(FileAttributes.ReparsePoint))
                Directory.Delete(live, recursive: false);
            root.Delete(recursive: true);
        }
    }
}
