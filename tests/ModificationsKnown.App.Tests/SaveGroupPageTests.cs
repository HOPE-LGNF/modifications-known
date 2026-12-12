using System.Collections.Concurrent;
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
            var (shell, full, demo) = InstallBoth(root);
            var fullSave = Path.Combine(full.GameDirectory, "save.sv");
            var demoSave = Path.Combine(demo.GameDirectory, "save.sv");
            var settings = Path.Combine(full.GameDirectory, "settings.unknown");
            File.WriteAllText(fullSave, "full");
            File.WriteAllText(demoSave, "demo");
            File.WriteAllText(settings, "shared");
            var groupStore = new SaveGroupStore();
            groupStore.Create(full.GameDirectory, "另一组");
            shell.Game.Selected = full;
            using var monitor = new GameProcessMonitor(shell.Game);
            var gate = new SaveOperationGate();
            var source = new CountingProfiles();
            var page = new SavesViewModel(shell, source, null!, new FakeFilePickerService(), new FakeAppLogger(), monitor, gate);
            await page.OnActivatedAsync();
            var first = page.Instances[0];
            var peer = page.Instances[1];
            source.Reads.Clear();
            Assert.Equal("save.sv", Assert.Single(first.Groups[0].Files).RelativePath);
            var other = first.Groups.Single(g => g.Name == "另一组");
            first.SelectedSaveGroup = other;
            await first.PreviewTask;
            Assert.True(other.IsEmpty);
            first.SelectedSaveGroup = first.ActiveGroup;
            first.SelectedSaveGroup = other;
            await first.PreviewTask;
            Assert.Equal((full, other.Id), Assert.Single(source.Reads));
            source.Reads.Clear();
            Assert.Equal("default", groupStore.List(full.GameDirectory).ActiveId);
            using (gate.TryEnter())
            {
                await first.UseSelectedSaveGroupCommand.ExecuteAsync(null);
                Assert.Equal(StatusKind.Warning, shell.LastStatusKind);
                Assert.True(File.Exists(fullSave));
            }
            await first.UseSelectedSaveGroupCommand.ExecuteAsync(null);
            Assert.Equal((full, (string?)null), Assert.Single(source.Reads));
            Assert.Same(peer, page.Instances[1]);
            Assert.Equal("另一组", page.Instances[0].Groups[0].Name);
            Assert.True(page.Instances[0].Groups[0].IsActive);
            Assert.False(File.Exists(fullSave));
            Assert.Equal("shared", File.ReadAllText(settings));
            Assert.Equal("demo", File.ReadAllText(demoSave));

            await first.UseSelectedSaveGroupCommand.ExecuteAsync(null);
            Assert.Equal(StatusKind.Warning, shell.LastStatusKind);
            Assert.False(File.Exists(fullSave));
            var row = page.Instances[0];
            row.SelectedSaveGroup = row.Groups.Single(g => g.Name == "默认组");
            await row.PreviewTask;
            Assert.Equal("save.sv", Assert.Single(row.SelectedSaveGroup.Files).RelativePath);
            Assert.False(File.Exists(fullSave));
            await row.UseSelectedSaveGroupCommand.ExecuteAsync(null);
            Assert.Equal("full", File.ReadAllText(fullSave));
        }
        finally { root.Delete(true); }
    }

    [AvaloniaFact]
    public async Task CatalogEditsReuseLoadedFilesAndOnlyReadTheRestoredArchive()
    {
        var root = Directory.CreateTempSubdirectory("mk-catalog-scope-");
        try
        {
            var (shell, full, demo) = InstallBoth(root);
            File.WriteAllText(Path.Combine(full.GameDirectory, "save.sv"), "active");
            var store = new SaveGroupStore();
            var id = store.Create(full.GameDirectory, "旧组").Groups[^1].Id;
            var archive = Directory.CreateDirectory(SaveGroupStore.GetArchiveDirectory(full.GameDirectory, id));
            File.WriteAllText(Path.Combine(archive.FullName, "slot_1.sv"), "archived");
            using var monitor = new GameProcessMonitor(shell.Game);
            var picker = new FakeFilePickerService { BackupFolder = root.CreateSubdirectory("backup").FullName };
            var source = new CountingProfiles();
            var page = new SavesViewModel(shell, source, new SavePageDialogs(), picker, new FakeAppLogger(), monitor);
            await page.OnActivatedAsync();
            SaveInstanceItem Row() => page.Instances[0];
            var peer = page.Instances[1];
            Row().SelectedSaveGroup = Row().Groups.Single(g => g.Id == id);
            await Row().PreviewTask;
            var original = Row();
            source.Reads.Clear();

            await Row().BackupCommand.ExecuteAsync(null);
            Assert.Equal(StatusKind.Success, shell.LastStatusKind);
            Assert.Empty(source.Reads);
            Assert.Same(original, Row());
            await Row().RenameSaveGroupCommand.ExecuteAsync(null);
            await Row().PreviewTask;
            Assert.Equal("新组", Row().SelectedSaveGroup!.Name);
            Assert.Equal("slot_1.sv", Assert.Single(Row().SelectedSaveGroup!.Files).RelativePath);
            await original.DeleteSaveGroupCommand.ExecuteAsync(null);
            Assert.Equal(StatusKind.Warning, shell.LastStatusKind);
            await Row().DeleteSaveGroupCommand.ExecuteAsync(null);
            Assert.True(Row().HasArchivedGroups);
            Assert.Same(Row().ActiveGroup, Row().SelectedSaveGroup);
            Assert.Equal("save.sv", Assert.Single(Row().ActiveGroup!.Files).RelativePath);
            Assert.Empty(source.Reads);
            Assert.Same(peer, page.Instances[1]);

            File.WriteAllText(Path.Combine(archive.FullName, "slot_2.sv"), "external");
            await Row().RestoreArchivedGroupCommand.ExecuteAsync(null);
            await Row().PreviewTask;
            Assert.Equal((full, id), Assert.Single(source.Reads));
            Assert.Equal(2, Row().SelectedSaveGroup!.FileCount);
            source.Reads.Clear();
            await Row().DeleteSaveGroupCommand.ExecuteAsync(null);
            await Row().CreateCommand.ExecuteAsync(null);
            await Row().PreviewTask;
            Assert.True(Row().SelectedSaveGroup!.IsEmpty);
            Assert.False(Row().SelectedSaveGroup!.IsActive);
            Assert.Empty(source.Reads);
            Assert.Same(peer, page.Instances[1]);
        }
        finally { root.Delete(true); }
    }

    [AvaloniaFact]
    public async Task ManualRefreshAndReactivationReadAllProfilesAndTheSelectedArchive()
    {
        var root = Directory.CreateTempSubdirectory("mk-full-refresh-");
        try
        {
            var (shell, full, demo) = InstallBoth(root);
            var id = new SaveGroupStore().Create(full.GameDirectory, "预览").Groups[^1].Id;
            var archive = Directory.CreateDirectory(SaveGroupStore.GetArchiveDirectory(full.GameDirectory, id));
            using var monitor = new GameProcessMonitor(shell.Game);
            var source = new CountingProfiles();
            var page = new SavesViewModel(shell, source, null!, new FakeFilePickerService(), new FakeAppLogger(), monitor);
            await page.OnActivatedAsync();
            page.Instances[0].SelectedSaveGroup = page.Instances[0].Groups.Single(g => g.Id == id);
            await page.Instances[0].PreviewTask;
            for (var slot = 1; slot <= 2; slot++)
            {
                source.Reads.Clear();
                File.WriteAllText(Path.Combine(archive.FullName, $"slot_{slot}.sv"), "external");
                File.WriteAllText(Path.Combine(demo.GameDirectory, $"slot_{slot}.sv"), "external");
                if (slot == 1) await page.RefreshCommand.ExecuteAsync(null);
                else await page.OnActivatedAsync();
                await page.Instances[0].PreviewTask;
                Assert.Equal([(full, null), (demo, null), (full, id)], source.Reads.ToArray());
                Assert.Equal(slot, page.Instances[0].SelectedSaveGroup!.FileCount);
                Assert.Equal(slot, page.Instances[1].ActiveGroup!.FileCount);
            }
        }
        finally { root.Delete(true); }
    }

    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task RejectedWriteAfterSilentLinkChangeUpdatesBothInstances(int target)
    {
        var root = Directory.CreateTempSubdirectory("mk-save-retarget-");
        try
        {
            var (shell, full, demo) = InstallBoth(root);
            using var monitor = new GameProcessMonitor(shell.Game);
            var source = new CountingProfiles { LivePath = full.GameDirectory };
            var page = new SavesViewModel(shell, source, new SavePageDialogs(), new FakeFilePickerService(), new FakeAppLogger(), monitor);
            await page.OnActivatedAsync();
            Assert.Equal(full, Assert.Single(page.Instances, row => row.IsLive).Installation);

            // Launch preparation can move the junction even when the game never starts.
            source.LivePath = demo.GameDirectory;
            await page.Instances[target].CreateCommand.ExecuteAsync(null);
            Assert.Equal(StatusKind.Warning, shell.LastStatusKind);
            Assert.Contains("链接状态已变更", shell.LastStatus);
            Assert.All(page.Instances, row => Assert.Single(new SaveGroupStore().List(row.ProfilePath).Groups));
            Assert.Equal(demo, Assert.Single(page.Instances, row => row.IsLive).Installation);
        }
        finally { root.Delete(true); }
    }

    [AvaloniaFact]
    public async Task LeavingThePageDuringAPromptPreventsTheStaleWrite()
    {
        var root = Directory.CreateTempSubdirectory("mk-save-prompt-");
        try
        {
            var (shell, full, _) = InstallBoth(root);
            using var monitor = new GameProcessMonitor(shell.Game);
            using var activation = new CancellationTokenSource();
            var dialogs = new SavePageDialogs(activation.Cancel);
            var page = new SavesViewModel(shell, new LocalProfiles(), dialogs, new FakeFilePickerService(), new FakeAppLogger(), monitor);
            await page.OnActivatedAsync(activation.Token);
            await page.Instances[0].CreateCommand.ExecuteAsync(null);
            Assert.True(dialogs.Confirmed);
            Assert.Single(new SaveGroupStore().List(full.GameDirectory).Groups);
            Assert.Null(shell.LastStatus);
        }
        finally { root.Delete(true); }
    }

    [AvaloniaFact]
    public async Task ManualRefreshDuringSwitchWaitsForTheWriteAndHonorsTheLatestSelection()
    {
        var root = Directory.CreateTempSubdirectory("mk-save-write-refresh-");
        try
        {
            var (shell, full, demo) = InstallBoth(root);
            var id = new SaveGroupStore().Create(full.GameDirectory, "目标组").Groups[^1].Id;
            shell.Game.Selected = full;
            using var monitor = new GameProcessMonitor(shell.Game);
            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new CountingProfiles(() =>
            {
                entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            });
            var page = new SavesViewModel(shell, source, null!, new FakeFilePickerService(), new FakeAppLogger(), monitor);
            await page.OnActivatedAsync();
            var row = page.Instances[0];
            row.SelectedSaveGroup = row.Groups.Single(g => g.Id == id);
            await row.PreviewTask;
            source.Reads.Clear();
            var switching = row.UseSelectedSaveGroupCommand.ExecuteAsync(null);
            Task refresh;
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                refresh = page.RefreshCommand.ExecuteAsync(null);
                shell.Game.Selected = demo;
                File.WriteAllText(Path.Combine(demo.GameDirectory, "save.sv"), "external");
            }
            finally { release.Set(); await switching; }
            await refresh;
            Assert.Equal([(full, null), (demo, null)], source.Reads.ToArray());
            Assert.True(page.Instances[0].IsCurrent);
            Assert.Equal(demo, page.Instances[0].Installation);
            Assert.Equal(1, page.Instances[0].ActiveGroup!.FileCount);
            Assert.Equal(id, page.Instances[1].ActiveId);
            Assert.Equal("已刷新，所选组共 1 个存档文件。", shell.LastStatus);
        }
        finally { root.Delete(true); }
    }

    [AvaloniaFact]
    public async Task ProcessExitReadsTheLatestFilesOfTheRunningInstance()
    {
        var root = Directory.CreateTempSubdirectory("mk-save-exit-");
        try
        {
            var (shell, full, demo) = InstallBoth(root);
            // Give the monitor its own mapping so it can observe an exit without starting or stopping a game.
            var tracked = new FakeAppShell(new FakeAppSettingsService()).Game;
            tracked.Installations.Add(full with { ExecutablePath = Environment.ProcessPath });
            using var monitor = new GameProcessMonitor(tracked);
            Assert.True(await monitor.WaitForRunningAsync(full, TimeSpan.FromSeconds(5)));
            var source = new CountingProfiles();
            var page = new SavesViewModel(shell, source, null!, new FakeFilePickerService(), new FakeAppLogger(), monitor);
            await page.OnActivatedAsync();
            Assert.True(page.AnyRunning);
            var peer = page.Instances[1];
            source.Reads.Clear();
            File.WriteAllText(Path.Combine(full.GameDirectory, "save.sv"), "game exit");
            var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            page.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(page.IsRefreshing) && !page.IsRefreshing) refreshed.TrySetResult();
            };
            tracked.Installations.Clear();
            using var stopPolling = new CancellationTokenSource();
            monitor.Changed += (_, _) => stopPolling.Cancel();
            await monitor.WaitForRunningAsync(full, TimeSpan.FromSeconds(5), stopPolling.Token);
            await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(page.AnyRunning);
            Assert.False(page.Instances[0].IsRunning);
            Assert.Equal("save.sv", Assert.Single(page.Instances[0].ActiveGroup!.Files).RelativePath);
            Assert.Equal((full, (string?)null), Assert.Single(source.Reads));
            Assert.Same(peer, page.Instances[1]);
        }
        finally { root.Delete(true); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateArchiveReadCannotChangeTheNewPreviewOrTheActiveFiles(bool switchWhileReading)
    {
        var root = Directory.CreateTempSubdirectory("mk-preview-race-");
        try
        {
            var game = Install(root, KnownGameProfiles.Full);
            var profile = game.GameDirectory;
            var store = new SaveGroupStore();
            var slow = store.Create(profile, "慢组").Groups[^1].Id;
            var fast = store.Create(profile, "快组").Groups[^1].Id;
            store.Switch(profile, slow);
            File.WriteAllText(Path.Combine(profile, "slot_1.sv"), "slow");
            store.Switch(profile, fast);
            File.WriteAllText(Path.Combine(profile, "slot_2.sv"), "fast");
            store.Switch(profile, "default");
            File.WriteAllText(Path.Combine(profile, "save.sv"), "active");
            var catalog = Path.Combine(SaveGroupStore.GetStorageDirectory(profile), "catalog.json");
            var originalCatalog = File.ReadAllBytes(catalog);
            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new DelayedArchiveProfiles(slow, entered, release);
            var shell = new FakeAppShell(new FakeAppSettingsService());
            shell.Game.Installations.Add(game);
            using var monitor = new GameProcessMonitor(shell.Game);
            var page = new SavesViewModel(shell, source, new SavePageDialogs(), new FakeFilePickerService(), new FakeAppLogger(), monitor);
            await page.OnActivatedAsync();
            var row = Assert.Single(page.Instances);
            row.SelectedSaveGroup = row.Groups.Single(g => g.Id == slow);
            var firstRead = row.PreviewTask;
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if (switchWhileReading) await row.UseSelectedSaveGroupCommand.ExecuteAsync(null);
                else
                {
                    row.SelectedSaveGroup = row.Groups.Single(g => g.Id == fast);
                    await row.PreviewTask;
                }
            }
            finally { release.Set(); await firstRead; }
            if (switchWhileReading)
            {
                var updated = Assert.Single(page.Instances);
                Assert.Equal(slow, updated.ActiveId);
                Assert.Same(updated.ActiveGroup, updated.SelectedSaveGroup);
                Assert.Equal("slot_1.sv", Assert.Single(updated.SelectedSaveGroup!.Files).RelativePath);
                Assert.Equal("slow", File.ReadAllText(Path.Combine(profile, "slot_1.sv")));
                Assert.True(row.SelectedSaveGroup!.IsLoading);
                return;
            }
            Assert.Equal(fast, row.SelectedSaveGroup!.Id);
            Assert.Equal("slot_2.sv", Assert.Single(row.SelectedSaveGroup.Files).RelativePath);
            Assert.Equal(originalCatalog, File.ReadAllBytes(catalog));
            Assert.Equal("active", File.ReadAllText(Path.Combine(profile, "save.sv")));
            Assert.Equal("slow", File.ReadAllText(Path.Combine(SaveGroupStore.GetArchiveDirectory(profile, slow), "slot_1.sv")));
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
            var page = new SavesViewModel(shell, isolation, new SavePageDialogs(), picker, new FakeAppLogger(), monitor);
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
                Assert.Equal(12, view.GetVisualDescendants().OfType<SaveLayerCard>().Count());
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

    private static (FakeAppShell Shell, GameInstallation Full, GameInstallation Demo) InstallBoth(DirectoryInfo root)
    {
        var full = Install(root, KnownGameProfiles.Full);
        var demo = Install(root, KnownGameProfiles.Demo);
        var shell = new FakeAppShell(new FakeAppSettingsService());
        shell.Game.Installations.Add(full);
        shell.Game.Installations.Add(demo);
        return (shell, full, demo);
    }

    private static GameInstallation Install(DirectoryInfo root, GameProfile edition) =>
        new(edition, root.CreateSubdirectory(edition.Id).FullName, null, false, false);

    private sealed class DelayedArchiveProfiles(string slowId, TaskCompletionSource entered, ManualResetEventSlim release) : LocalProfiles, ISaveProfileSource
    {
        public SaveProfileSnapshot ReadArchive(GameInstallation game, string profile, string id, CancellationToken token)
        {
            if (id == slowId)
            {
                entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            }
            return SaveProfileReader.Read(SaveGroupStore.GetArchiveDirectory(profile, id), game);
        }
    }

    private sealed class CountingProfiles(Action? checkingLive = null) : ISaveProfileSource
    {
        public ConcurrentQueue<(GameInstallation Installation, string? Archive)> Reads { get; } = new();
        public string? ManagedProfilesRoot => null;
        public string GetProfileDirectory(GameInstallation installation) => installation.GameDirectory;
        public string? LivePath { get; set; }
        public bool? IsLive(string profile)
        {
            checkingLive?.Invoke();
            return profile == LivePath;
        }

        public InstanceSaveProfile Read(GameInstallation game, CancellationToken token)
        {
            Reads.Enqueue((game, null));
            return new(game.GameDirectory, game.GameDirectory == LivePath, SaveProfileReader.Read(game.GameDirectory, game, token));
        }

        public SaveProfileSnapshot ReadArchive(GameInstallation game, string profile, string id, CancellationToken token)
        {
            Reads.Enqueue((game, id));
            return SaveProfileReader.Read(SaveGroupStore.GetArchiveDirectory(profile, id), game, token);
        }
    }

    private class LocalProfiles(Func<GameInstallation, CancellationToken, SaveProfileSnapshot>? read = null) : ISaveProfileSource
    {
        public string? ManagedProfilesRoot => null;
        public InstanceSaveProfile Read(GameInstallation game, CancellationToken token) =>
            new(game.GameDirectory, false, read is null ? SaveProfileReader.Read(game.GameDirectory, game, token) : read(game, token));
        public bool? IsLive(string profile) => false;
        public string GetProfileDirectory(GameInstallation installation) => installation.GameDirectory;
    }
}
