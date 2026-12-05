using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ModificationsKnown.App.Services;
using ModificationsKnown.App.ViewModels;
using ModificationsKnown.App.Views;
using ModificationsKnown.Core.Games;
using ModificationsKnown.Infrastructure.Saves;

namespace ModificationsKnown.App.Tests;

public sealed class SaveGroupPageTests
{
    [AvaloniaFact]
    public async Task SwitchingGroupMovesOnlyThisInstancesSaveAndPinsItsActiveGroup()
    {
        var root = Directory.CreateTempSubdirectory("mk-save-page-");
        try
        {
            var full = Install(root, KnownGameProfiles.Full);
            var demo = Install(root, KnownGameProfiles.Demo);
            var fullSave = Path.Combine(full.GameDirectory, "save.sv");
            var demoSave = Path.Combine(demo.GameDirectory, "save.sv");
            var settings = Path.Combine(full.GameDirectory, "settings.unknown");
            File.WriteAllText(fullSave, "full");
            File.WriteAllText(demoSave, "demo");
            File.WriteAllText(settings, "shared");
            var groupStore = new SaveGroupStore();
            groupStore.Create(full.GameDirectory, "另一组");
            var shell = new FakeAppShell(new FakeAppSettingsService());
            shell.Game.Installations.Add(full);
            shell.Game.Installations.Add(demo);
            shell.Game.Selected = full;
            using var monitor = new GameProcessMonitor(shell.Game);
            var gate = new SaveOperationGate();
            var page = new SavesViewModel(shell, new LocalProfiles(), null!, new FakeFilePickerService(), new FakeAppLogger(), monitor, gate);
            await page.OnActivatedAsync();
            var first = page.Instances[0];
            Assert.Equal("save.sv", Assert.Single(first.Groups[0].Files).RelativePath);
            var other = first.Groups.Single(g => g.Name == "另一组");
            using (gate.TryEnter())
            {
                await other.SwitchCommand.ExecuteAsync(null);
                Assert.Equal(StatusKind.Warning, shell.LastStatusKind);
                Assert.True(File.Exists(fullSave));
            }
            await other.SwitchCommand.ExecuteAsync(null);
            Assert.Equal("另一组", page.Instances[0].Groups[0].Name);
            Assert.True(page.Instances[0].Groups[0].IsActive);
            Assert.False(File.Exists(fullSave));
            Assert.Equal("shared", File.ReadAllText(settings));
            Assert.Equal("demo", File.ReadAllText(demoSave));

            await first.Groups[0].SwitchCommand.ExecuteAsync(null);
            Assert.Equal(StatusKind.Warning, shell.LastStatusKind);
            Assert.False(File.Exists(fullSave));
            await page.Instances[0].Groups.Single(g => g.Name == "默认组").SwitchCommand.ExecuteAsync(null);
            Assert.Equal("full", File.ReadAllText(fullSave));
        }
        finally { root.Delete(true); }
    }

    [AvaloniaFact]
    public async Task BackupRejectsTheManagedRootGroupRepositoryAndPeerProfile()
    {
        var temp = Directory.CreateTempSubdirectory("mk-save-backup-page-");
        try
        {
            var root = temp.CreateSubdirectory("profiles");
            var isolation = new SaveIsolationService(profilesRoot: root.FullName, liveSaveDirectory: Path.Combine(temp.FullName, "live"));
            var full = Install(temp, KnownGameProfiles.Full);
            var demo = Install(temp, KnownGameProfiles.Demo);
            var profile = Directory.CreateDirectory(isolation.GetProfileDirectory(full));
            File.WriteAllText(Path.Combine(profile.FullName, "save.sv"), "fixture");
            var other = Directory.CreateDirectory(isolation.GetProfileDirectory(demo));
            var shell = new FakeAppShell(new FakeAppSettingsService());
            shell.Game.Installations.Add(full);
            shell.Game.Installations.Add(demo);
            using var monitor = new GameProcessMonitor(shell.Game);
            var picker = new FakeFilePickerService();
            var page = new SavesViewModel(shell, isolation, null!, picker, new FakeAppLogger(), monitor);
            await page.OnActivatedAsync();
            foreach (var folder in new[] { root.FullName, root.CreateSubdirectory(".mk-groups").FullName, other.FullName })
            {
                var before = Directory.GetFileSystemEntries(folder);
                picker.BackupFolder = folder;
                await page.Instances[0].BackupCommand.ExecuteAsync(null);
                Assert.Equal(StatusKind.Warning, shell.LastStatusKind);
                Assert.Equal(before, Directory.GetFileSystemEntries(folder));
            }
            picker.BackupFolder = temp.CreateSubdirectory("profiles-backup").FullName;
            await page.Instances[0].BackupCommand.ExecuteAsync(null);
            Assert.Equal(StatusKind.Success, shell.LastStatusKind);
            Assert.Equal("fixture", File.ReadAllText(Assert.Single(Directory.GetFiles(picker.BackupFolder, "save.sv", SearchOption.AllDirectories))));
        }
        finally { temp.Delete(true); }
    }

    [AvaloniaFact]
    public async Task ManualRefreshShowsProgressBeforeReadingAndReportsPartialFailure()
    {
        var shell = new FakeAppShell(new FakeAppSettingsService());
        using var monitor = new GameProcessMonitor(shell.Game);
        var game = new GameInstallation(KnownGameProfiles.Full, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), null, false, false);
        shell.Game.Installations.Add(game);
        using var release = new ManualResetEventSlim();
        var page = new SavesViewModel(shell, new LocalProfiles((_, _) =>
        {
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            throw new IOException("synthetic");
        }), null!, new FakeFilePickerService(), new FakeAppLogger(), monitor);
        var task = page.RefreshCommand.ExecuteAsync(null);
        try
        {
            Assert.True(page.IsRefreshing);
            Assert.Equal("正在刷新存档…", shell.LastStatus);
        }
        finally { release.Set(); }
        await task;
        Assert.False(page.IsRefreshing);
        Assert.Equal(StatusKind.Warning, shell.LastStatusKind);
        Assert.Contains("无法读取", Assert.Single(page.Instances).Notice);

        shell.SetStatus("来自其他页面");
        await page.OnActivatedAsync();
        Assert.Equal("来自其他页面", shell.LastStatus);
    }

    [AvaloniaFact]
    public async Task SelectingAnotherInstanceScrollsToItsCardWhileRefreshingPreservesTheOffset()
    {
        var root = Directory.CreateTempSubdirectory("mk-save-scroll-");
        try
        {
            var full = Install(root, KnownGameProfiles.Full);
            var demo = Install(root, KnownGameProfiles.Demo);
            for (var i = 1; i <= 12; i++) File.WriteAllText(Path.Combine(full.GameDirectory, $"slot_{i}.sv"), "slot");
            var shell = new FakeAppShell(new FakeAppSettingsService());
            shell.Game.Installations.Add(full);
            shell.Game.Installations.Add(demo);
            shell.Game.Selected = full;
            using var monitor = new GameProcessMonitor(shell.Game);
            var page = new SavesViewModel(shell, new LocalProfiles(), null!, new FakeFilePickerService(), new FakeAppLogger(), monitor);
            await page.OnActivatedAsync();
            var view = new SavesView { DataContext = page };
            var window = HeadlessWindowHost.Show(view, 850, 440);
            try
            {
                var scroll = view.FindControl<ScrollViewer>("InstancesScroll")!;
                Assert.Equal(12, view.GetVisualDescendants().OfType<Border>().Count(b => b.Classes.Contains("save-card")));
                scroll.Offset = new Vector(0, 180);
                Dispatcher.UIThread.RunJobs();
                Assert.True(scroll.Offset.Y > 0);
                await page.RefreshCommand.ExecuteAsync(null);
                Dispatcher.UIThread.RunJobs();
                Assert.True(scroll.Offset.Y > 0);
                shell.Game.Selected = demo;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(demo, page.Instances[0].Installation);
                Assert.Equal(0d, scroll.Offset.Y);
                Assert.Single(view.GetVisualDescendants().OfType<TextBlock>(), b => b.IsEffectivelyVisible && b.Text == "当前存档");
            }
            finally { HeadlessWindowHost.Close(window); }
        }
        finally { root.Delete(true); }
    }

    private static GameInstallation Install(DirectoryInfo root, GameProfile edition) =>
        new(edition, root.CreateSubdirectory(edition.Id).FullName, null, false, false);

    private sealed class LocalProfiles(Func<GameInstallation, CancellationToken, SaveProfileSnapshot>? read = null) : ISaveProfileSource
    {
        public string? ManagedProfilesRoot => null;
        public InstanceSaveProfile Read(GameInstallation game, CancellationToken token) =>
            new(game.GameDirectory, false, read is null ? SaveProfileReader.Read(game.GameDirectory, game, token) : read(game, token));
        public bool? IsLive(string profile) => false;
        public string GetProfileDirectory(GameInstallation installation) => installation.GameDirectory;
    }
}
