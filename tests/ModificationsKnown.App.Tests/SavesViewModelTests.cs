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
            var dialogs = new RetargetingDialog(() => source.Live = true);
            var page = new SavesViewModel(shell, source, dialogs, new FakeFilePickerService(), new FakeAppLogger(), monitor);
            await page.OnActivatedAsync();
            await Assert.Single(page.Instances).DeleteCommand.ExecuteAsync(null);
            Assert.True(dialogs.Confirmed);
            Assert.True(File.Exists(marker));
            Assert.Equal(StatusKind.Warning, shell.LastStatusKind);
        }
        finally { profile.Delete(recursive: true); }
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
    public async Task LinkedProfileParentPreventsDeletionBeforeConfirmation()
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
            var dialog = new RetargetingDialog(() => { });
            var page = new SavesViewModel(shell, source, dialog, new FakeFilePickerService(), new FakeAppLogger(), monitor);
            await page.OnActivatedAsync();
            await Assert.Single(page.Instances).DeleteCommand.ExecuteAsync(null);
            Assert.False(dialog.Confirmed);
            Assert.True(Directory.Exists(profile.FullName));
        }
        finally { root.Delete(recursive: true); }
    }

    private static GameInstallation Game(GameProfile edition) => new(edition, Path.Combine(Path.GetTempPath(), edition.Id), null, false, false);

    private sealed class Source(Func<GameInstallation, InstanceSaveProfile> read) : ISaveProfileSource
    {
        public bool Live { get; set; }
        public InstanceSaveProfile Read(GameInstallation game, CancellationToken token) => read(game);
        public bool? IsLive(string profile) => Live;
        public string GetProfileDirectory(GameInstallation installation) => read(installation).Path;
    }

    private sealed class RetargetingDialog(Action retarget) : IUserDialogService
    {
        public bool Confirmed { get; private set; }
        public Task<bool> ConfirmAsync(string title, string message, string confirmText = "确认", string cancelText = "取消")
        {
            Confirmed = true;
            retarget();
            return Task.FromResult(true);
        }
        public Task<bool> ConfirmDangerAsync(string title, string message, string confirmText = "确认", string cancelText = "取消", string? warning = null) => throw new NotSupportedException();
        public Task AlertAsync(string title, string message, string closeText = "知道了") => throw new NotSupportedException();
        public Task<string?> PromptAsync(string title, string message, string initialValue = "", string watermark = "名称") => throw new NotSupportedException();
        public Task<NexusMatch?> PickNexusMatchAsync(string gameDomain, string suggestedName) => throw new NotSupportedException();
        public Task<UpdateModChoice?> ConfirmUpdateAsync(string title, string message, bool showBackupOption = true) => throw new NotSupportedException();
        public Task<bool> PromptNxmAsync() => throw new NotSupportedException();
        public Task<bool> ConfirmBepInExUninstallAsync(GameInstallation installation) => throw new NotSupportedException();
        public Task<InstanceDeletionPlan?> PickInstanceDeletionAsync(GameInstallation installation, IReadOnlyList<InstanceSaveFile> saves, string profileDirectory, string suggestedTarget) => throw new NotSupportedException();
    }
}
