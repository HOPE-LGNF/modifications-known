using Avalonia.Headless.XUnit;
using ModificationsKnown.App.Services;
using ModificationsKnown.App.ViewModels;
using ModificationsKnown.Core.Games;
using ModificationsKnown.Core.Nexus;
using ModificationsKnown.Infrastructure.Saves;

namespace ModificationsKnown.App.Tests;

public sealed class SavesViewModelTests
{
    [AvaloniaFact]
    public async Task TopBarSelectionPinsDemoWhileTheFullGameKeepsTheLiveLink()
    {
        var shell = new FakeAppShell(new FakeAppSettingsService());
        using var monitor = new GameProcessMonitor(shell.Game);
        var full = Game(KnownGameProfiles.Full);
        var demo = Game(KnownGameProfiles.Demo);
        shell.Game.Installations.Add(full);
        shell.Game.Installations.Add(demo);
        shell.Game.Selected = demo;
        var source = new Source(game => new(game.GameDirectory, game == full, new("", [], "", false)));
        var page = new SavesViewModel(shell, source, null!, new FakeFilePickerService(), new FakeAppLogger(), monitor);

        await page.OnActivatedAsync();

        Assert.Equal(new[] { demo, full }, page.Instances.Select(row => row.Installation));
        Assert.True(page.Instances[0].IsCurrent);
        Assert.False(page.Instances[1].IsCurrent);
        Assert.False(page.Instances[0].IsLive);
        Assert.True(page.Instances[1].IsLive);
        Assert.Null(shell.LastStatus);
    }

    [AvaloniaFact]
    public async Task OlderScanFinishingLastCannotRestoreRemovedInstallation()
    {
        var shell = new FakeAppShell(new FakeAppSettingsService());
        using var monitor = new GameProcessMonitor(shell.Game);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new Source(game =>
        {
            if (game.Profile == KnownGameProfiles.Full)
            {
                entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            }
            return new(game.GameDirectory, false, new(game.Profile.EditionLabel, [], "", false));
        });
        var page = new SavesViewModel(shell, source, null!, new FakeFilePickerService(), new FakeAppLogger(), monitor);
        shell.Game.Installations.Add(Game(KnownGameProfiles.Full));
        var old = page.OnActivatedAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            shell.Game.Installations.Clear();
            shell.Game.Installations.Add(Game(KnownGameProfiles.Demo));
            await page.OnActivatedAsync();
        }
        finally
        {
            release.Set();
            await old;
        }
        Assert.Equal(KnownGameProfiles.Demo, Assert.Single(page.Instances).Installation.Profile);
    }

    [AvaloniaFact]
    public async Task LiveRetargetDuringConfirmationPreservesProfile()
    {
        var profile = Directory.CreateTempSubdirectory("mk-save-dialog-");
        try
        {
            var marker = Path.Combine(profile.FullName, "synthetic.txt");
            File.WriteAllText(marker, "fixture");
            var shell = new FakeAppShell(new FakeAppSettingsService());
            using var monitor = new GameProcessMonitor(shell.Game);
            var game = Game(KnownGameProfiles.Full);
            shell.Game.Installations.Add(game);
            var source = new Source(_ => new(profile.FullName, false, new("正式版", [], "", true)));
            var dialogs = new SavePageDialogs(() => source.Live = true);
            var page = new SavesViewModel(shell, source, dialogs, new FakeFilePickerService(), new FakeAppLogger(), monitor);
            await page.OnActivatedAsync();
            await Assert.Single(page.Instances).CreateCommand.ExecuteAsync(null);
            Assert.True(dialogs.Confirmed);
            Assert.True(File.Exists(marker));
            Assert.Equal(StatusKind.Warning, shell.LastStatusKind);
        }
        finally { profile.Delete(recursive: true); }
    }

    [AvaloniaFact]
    public async Task CreatingAnEmptyGroupKeepsTheCurrentGroupUntilExplicitSwitch()
    {
        var root = Directory.CreateTempSubdirectory("mk-save-create-");
        try
        {
            var profile = root.CreateSubdirectory("profile");
            var save = Path.Combine(profile.FullName, "save.sv");
            File.WriteAllText(save, "original");
            var shell = new FakeAppShell(new FakeAppSettingsService());
            using var monitor = new GameProcessMonitor(shell.Game);
            var game = Game(KnownGameProfiles.Full);
            shell.Game.Installations.Add(game);
            var source = new Source(_ => new(profile.FullName, false, SaveProfileReader.Read(profile.FullName, game)));
            var page = new SavesViewModel(shell, source, new SavePageDialogs(() => { }), new FakeFilePickerService(), new FakeAppLogger(), monitor);
            await page.OnActivatedAsync();
            await page.Instances[0].CreateCommand.ExecuteAsync(null);
            Assert.Equal(new[] { "默认组", "新组" }, page.Instances[0].Groups.Select(g => g.Name));
            Assert.True(page.Instances[0].Groups[0].IsActive);
            Assert.Equal("新组", page.Instances[0].SelectedSaveGroup?.Name);
            await page.Instances[0].PreviewTask;
            Assert.True(page.Instances[0].SelectedSaveGroup!.IsEmpty);
            await page.RefreshCommand.ExecuteAsync(null);
            Assert.Equal("已刷新，所选组共 0 个存档文件。", shell.LastStatus);
            var archive = SaveGroupStore.GetArchiveDirectory(profile.FullName, page.Instances[0].SelectedSaveGroup!.Id);
            File.WriteAllText(archive, "unreadable archive directory fixture");
            await page.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(StatusKind.Warning, shell.LastStatusKind);
            Assert.Contains("无法读取", page.Instances[0].SelectedSaveGroup?.Notice);
            Assert.Equal("original", File.ReadAllText(save));
        }
        finally { root.Delete(true); }
    }

    [AvaloniaFact]
    public async Task RenamingAndRemovingThePreviewGroupPreservesItsSnapshotForRecovery()
    {
        var root = Directory.CreateTempSubdirectory("mk-archive-group-");
        try
        {
            var profile = root.CreateSubdirectory("profile").FullName;
            var store = new SaveGroupStore();
            var id = store.Create(profile, "旧组").Groups[^1].Id;
            store.Switch(profile, id);
            File.WriteAllText(Path.Combine(profile, "slot_3.sv"), "historical");
            store.Switch(profile, "default");
            File.WriteAllText(Path.Combine(profile, "save.sv"), "active");
            var shell = new FakeAppShell(new FakeAppSettingsService());
            using var monitor = new GameProcessMonitor(shell.Game);
            var game = Game(KnownGameProfiles.Full);
            shell.Game.Installations.Add(game);
            var source = new Source(_ => new(profile, false, SaveProfileReader.Read(profile, game)));
            var dialogs = new SavePageDialogs();
            var backup = root.CreateSubdirectory("backup");
            var picker = new FakeFilePickerService { BackupFolder = backup.FullName };
            var page = new SavesViewModel(shell, source, dialogs, picker, new FakeAppLogger(), monitor);
            SaveInstanceItem Row() => Assert.Single(page.Instances);
            await page.OnActivatedAsync();
            Assert.False(Row().RenameSaveGroupCommand.CanExecute(null));
            Assert.False(Row().DeleteSaveGroupCommand.CanExecute(null));
            Row().SelectedSaveGroup = Row().Groups.Single(g => g.Id == id);
            await Row().PreviewTask;
            Assert.Equal("slot_3.sv", Assert.Single(Row().SelectedSaveGroup!.Files).RelativePath);
            await Row().RenameSaveGroupCommand.ExecuteAsync(null);
            Assert.Equal("新组", Row().SelectedSaveGroup?.Name);
            dialogs.Confirm = false;
            await Row().OpenCommand.ExecuteAsync(null);
            Assert.Contains("正在使用「默认组」", dialogs.Message);
            await Row().BackupCommand.ExecuteAsync(null);
            Assert.Contains("正在使用的「默认组」", dialogs.Message);
            await Row().DeleteSaveGroupCommand.ExecuteAsync(null);
            Assert.Equal(2, store.List(profile).Groups.Count);
            dialogs.Confirm = true;
            await Row().BackupCommand.ExecuteAsync(null);
            var copied = Assert.Single(backup.EnumerateFiles("*", SearchOption.AllDirectories));
            Assert.Equal("save.sv", copied.Name);
            Assert.Equal("active", File.ReadAllText(copied.FullName));
            await Row().DeleteSaveGroupCommand.ExecuteAsync(null);
            Assert.True(Row().HasArchivedGroups);
            Assert.Equal("默认组 · 使用中", Row().SelectedSaveGroup?.DisplayName);
            await Row().RestoreArchivedGroupCommand.ExecuteAsync(null);
            await Row().PreviewTask;
            Assert.False(Row().HasArchivedGroups);
            Assert.Equal(id, Row().SelectedSaveGroup?.Id);
            Assert.Equal("slot_3.sv", Assert.Single(Row().SelectedSaveGroup!.Files).RelativePath);
            Assert.Equal("active", File.ReadAllText(Path.Combine(profile, "save.sv")));
        }
        finally { root.Delete(true); }
    }

    [AvaloniaFact]
    public async Task OneUnreadableInstanceLeavesTheNextAvailable()
    {
        var shell = new FakeAppShell(new FakeAppSettingsService());
        using var monitor = new GameProcessMonitor(shell.Game);
        shell.Game.Installations.Add(Game(KnownGameProfiles.Full));
        shell.Game.Installations.Add(Game(KnownGameProfiles.Demo));
        var source = new Source(game => game.Profile == KnownGameProfiles.Full ? throw new IOException("synthetic")
            : new(game.GameDirectory, false, new("试玩版", [], "", false)));
        var page = new SavesViewModel(shell, source, null!, new FakeFilePickerService(), new FakeAppLogger(), monitor);
        await page.OnActivatedAsync();
        Assert.Equal(2, page.Instances.Count);
        Assert.Contains("无法读取", page.Instances[0].Notice);
        Assert.Empty(page.Instances[1].Notice);
    }

    [AvaloniaFact]
    public async Task RunningExecutableBlocksAGroupSwitchEvenBeforeTheMonitorPolls()
    {
        var root = Directory.CreateTempSubdirectory("mk-running-group-");
        try
        {
            var profile = root.CreateSubdirectory("profile").FullName;
            var store = new SaveGroupStore();
            store.Create(profile, "另一组");
            var shell = new FakeAppShell(new FakeAppSettingsService());
            using var monitor = new GameProcessMonitor(shell.Game);
            var process = Environment.ProcessPath!;
            shell.Game.Installations.Add(new(KnownGameProfiles.Full, Path.GetDirectoryName(process)!, process, false, false));
            var source = new Source(_ => new(profile, false, new("正式版", [], "", true)));
            var page = new SavesViewModel(shell, source, null!, new FakeFilePickerService(), new FakeAppLogger(), monitor);
            await page.OnActivatedAsync();
            Assert.False(page.Instances[0].IsRunning);
            page.Instances[0].SelectedSaveGroup = page.Instances[0].Groups.Single(g => g.Name == "另一组");
            await page.Instances[0].UseSelectedSaveGroupCommand.ExecuteAsync(null);
            Assert.Contains("游戏正在运行", shell.LastStatus);
            Assert.Equal("default", store.List(profile).ActiveId);
        }
        finally { root.Delete(true); }
    }

    [AvaloniaFact]
    public async Task LinkedProfileParentPreventsCreationBeforePrompt()
    {
        if (OperatingSystem.IsWindows()) return; // Creating symlinks may need developer mode or elevation.
        var root = Directory.CreateTempSubdirectory("mk-linked-profile-");
        try
        {
            var real = root.CreateSubdirectory("real");
            var profile = real.CreateSubdirectory("profile");
            var link = Path.Combine(root.FullName, "alias");
            Directory.CreateSymbolicLink(link, real.FullName);
            var alias = Path.Combine(link, "profile");
            var shell = new FakeAppShell(new FakeAppSettingsService());
            using var monitor = new GameProcessMonitor(shell.Game);
            shell.Game.Installations.Add(Game(KnownGameProfiles.Demo));
            var source = new Source(_ => new(alias, false, new("试玩版", [], "", true)));
            var dialog = new SavePageDialogs(() => { });
            var page = new SavesViewModel(shell, source, dialog, new FakeFilePickerService(), new FakeAppLogger(), monitor);
            await page.OnActivatedAsync();
            await Assert.Single(page.Instances).CreateCommand.ExecuteAsync(null);
            Assert.False(dialog.Confirmed);
            Assert.True(Directory.Exists(profile.FullName));
        }
        finally { root.Delete(recursive: true); }
    }

    private static GameInstallation Game(GameProfile edition) =>
        new(edition, Path.Combine(Path.GetTempPath(), "mk-save-game-" + Guid.NewGuid().ToString("N"), edition.Id), null, false, false);

    private sealed class Source(Func<GameInstallation, InstanceSaveProfile> read) : ISaveProfileSource
    {
        public string? ManagedProfilesRoot => null;
        public bool Live { get; set; }
        public InstanceSaveProfile Read(GameInstallation game, CancellationToken token) => read(game);
        public bool? IsLive(string profile) => Live;
        public string GetProfileDirectory(GameInstallation installation) => read(installation).Path;
    }
}

internal sealed class SavePageDialogs(Action? retarget = null) : IUserDialogService
{
    public bool Confirmed { get; private set; }
    public bool Confirm { get; set; } = true;
    public string Message { get; private set; } = string.Empty;
    public Task<bool> ConfirmAsync(string title, string message, string confirmText = "确认", string cancelText = "取消", bool preferCancel = false)
    {
        Message = message;
        return Task.FromResult(Confirm);
    }
    public Task<bool> ConfirmDangerAsync(string title, string message, string confirmText = "确认", string cancelText = "取消", string? warning = null) => ConfirmAsync(title, message, confirmText, cancelText);
    public Task AlertAsync(string title, string message, string closeText = "知道了") => throw new NotSupportedException();
    public Task<string?> PromptAsync(string title, string message, string initialValue = "", string watermark = "名称")
    {
        Confirmed = true;
        Message = message;
        retarget?.Invoke();
        return Task.FromResult<string?>("新组");
    }
    public Task<NexusMatch?> PickNexusMatchAsync(string gameDomain, string suggestedName) => throw new NotSupportedException();
    public Task<UpdateModChoice?> ConfirmUpdateAsync(string title, string message, bool showBackupOption = true) => throw new NotSupportedException();
    public Task<bool> PromptNxmAsync() => throw new NotSupportedException();
    public Task<bool> ConfirmBepInExUninstallAsync(GameInstallation installation) => throw new NotSupportedException();
    public Task<InstanceDeletionPlan?> PickInstanceDeletionAsync(GameInstallation installation, IReadOnlyList<InstanceSaveFile> saves, string profileDirectory, string suggestedTarget) => throw new NotSupportedException();
}
