using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using ModificationsKnown.App.Services;
using ModificationsKnown.App.ViewModels;
using ModificationsKnown.Core.Common;
using ModificationsKnown.Core.Games;
using ModificationsKnown.Core.Mods;
using ModificationsKnown.Infrastructure.Nexus;
using ModificationsKnown.Infrastructure.Windows;

namespace ModificationsKnown.App.Tests;

public sealed class HomeRefreshTests
{
    [AvaloniaFact]
    public async Task Ordinary_activity_only_changes_recent_entries_even_while_hidden()
    {
        using var fixture = new Fixture();
        using var activation = new CancellationTokenSource();
        var home = fixture.Home;
        await home.OnActivatedAsync(activation.Token);
        var firstStep = home.Checklist[0];
        fixture.Activity.Add("success", "已保存组");
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("已保存组", Assert.Single(home.RecentActivity).Title);
        Assert.Same(firstStep, home.Checklist[0]);
        activation.Cancel();
        fixture.Activity.Add("warning", "存档操作提示");
        Dispatcher.UIThread.RunJobs();
        Assert.True(home.RecentActivity[0].IsWarning);
        Assert.Same(firstStep, home.Checklist[0]);
        Assert.Single(fixture.Mods.Scans);
        Assert.Equal(0, fixture.Account.Requests);
    }

    [AvaloniaFact]
    public async Task Selection_and_mod_changes_scan_only_the_presented_installation_and_refresh_rechecks_external_changes()
    {
        using var fixture = new Fixture();
        var home = fixture.Home;
        var shell = fixture.Shell;
        var second = fixture.Game with { GameDirectory = Path.Combine(fixture.Root, "second") };
        shell.Game.Selected = second;
        using var activation = new CancellationTokenSource();
        await home.OnActivatedAsync(activation.Token);
        Assert.Equal(second, Assert.Single(fixture.Mods.Scans));
        Assert.False(home.Checklist[4].IsDone);
        fixture.Mods.Result = [Package];
        shell.NotifyModsChanged(["A"]);
        Dispatcher.UIThread.RunJobs();
        Assert.True(home.Checklist[4].IsDone);
        Assert.Equal("1", home.EnabledCountLabel);
        activation.Cancel();
        shell.Game.Selected = fixture.Game;
        shell.NotifyModsChanged(["B"]);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, fixture.Mods.Scans.Count);
        fixture.Mods.Result = [];
        await home.OnActivatedAsync();
        Assert.Equal(fixture.Game.GameDirectory, home.GamePath);
        Assert.False(home.Checklist[4].IsDone);
        fixture.Mods.Result = [Package];
        await home.RefreshGameCommand.ExecuteAsync(null);
        Assert.True(home.Checklist[4].IsDone);
        fixture.Mods.Result = [];
        await home.RefreshCommand.ExecuteAsync(null);
        Assert.Equal("0", home.ModCountLabel);
        Assert.Equal([second, second, fixture.Game, fixture.Game, fixture.Game], fixture.Mods.Scans);
    }

    [AvaloniaFact]
    public async Task Shell_shares_the_installed_pages_empty_result_with_the_hidden_overview()
    {
        var mods = new CountingMods { Result = [Package] };
        var shell = new ShellViewModel(new FakeAppSettingsService(), new FakeAppLogger(), null!, null!, mods,
            null!, null!, null!, null!, new FakeFilePickerService(), null!);
        try
        {
            var home = Assert.IsType<HomeViewModel>(shell.CurrentPage);
            var game = new GameInstallation(KnownGameProfiles.Full, Path.Combine(Path.GetTempPath(), "mk-home-test"), null, true, true);
            shell.Game.Selected = game;
            using var activation = new CancellationTokenSource();
            await home.OnActivatedAsync(activation.Token);
            Assert.True(home.Checklist[4].IsDone);
            activation.Cancel();
            shell.NavigateTo("installed");
            shell.Game.Selected = game with { HasPluginsDirectory = false };
            await Assert.IsType<InstalledViewModel>(shell.CurrentPage).OnActivatedAsync();
            Assert.Equal("0", home.ModCountLabel);
            Assert.False(home.Checklist[4].IsDone);
            Assert.Single(mods.Scans);
        }
        finally
        {
            shell.Shutdown();
        }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Late_manual_scan_cannot_replace_a_newer_home_scan(bool homeFinishesFirst)
    {
        using var fixture = new Fixture();
        var shell = new ShellViewModel(new FakeAppSettingsService(), new FakeAppLogger(), null!, null!, fixture.Mods,
            null!, null!, null!, null!, new FakeFilePickerService(), null!, new ModGroupStore(Path.Combine(fixture.Root, "groups.json")));
        try
        {
            var home = Assert.IsType<HomeViewModel>(shell.CurrentPage);
            shell.Game.Selected = fixture.Game;
            shell.NavigateTo("installed");
            var installed = Assert.IsType<InstalledViewModel>(shell.CurrentPage);
            var previous = new TaskCompletionSource<IReadOnlyList<InstalledMod>>();
            fixture.Mods.Pending = previous.Task;
            var manual = installed.RefreshCommand.ExecuteAsync(null);
            shell.NavigateTo("home");
            var current = new TaskCompletionSource<IReadOnlyList<InstalledMod>>();
            fixture.Mods.Pending = current.Task;
            var activation = home.OnActivatedAsync();
            if (homeFinishesFirst)
            {
                current.SetResult([Package]);
                await activation;
            }
            previous.SetResult([]);
            await manual;
            if (!homeFinishesFirst)
            {
                Assert.True(home.IsBusy);
                current.SetResult([Package]);
                await activation;
            }
            Assert.Equal("1", home.ModCountLabel);
            Assert.True(home.Checklist[4].IsDone);

            // A post-write scan started after the home scan must still update the visible count.
            fixture.Mods.Pending = null;
            await installed.RefreshCommand.ExecuteAsync(null);
            Assert.Equal("0", home.ModCountLabel);
            Assert.False(home.Checklist[4].IsDone);
            Assert.Equal(3, fixture.Mods.Scans.Count);
        }
        finally
        {
            shell.Shutdown();
        }
    }

    [AvaloniaFact]
    public async Task Finishing_a_launch_rechecks_isolation_even_without_a_successful_launch_timestamp()
    {
        var mods = new CountingMods();
        var shell = new ShellViewModel(new FakeAppSettingsService(), new FakeAppLogger(), null!, null!, mods,
            null!, null!, null!, null!, new FakeFilePickerService(), null!);
        try
        {
            var home = Assert.IsType<HomeViewModel>(shell.CurrentPage);
            shell.Game.Selected = new(KnownGameProfiles.Full, Path.Combine(Path.GetTempPath(), "mk-launch-test"), null, true, true);
            await home.OnActivatedAsync();
            var isolation = home.SaveIsolationLabel;
            shell.IsLaunching = true;
            home.SaveIsolationLabel = "启动前的旧状态";
            shell.IsLaunching = false;
            Assert.Equal(isolation, home.SaveIsolationLabel);
            Assert.Equal("尚未通过 MK 启动", home.LastLaunchLabel);
            Assert.Single(mods.Scans);
        }
        finally
        {
            shell.Shutdown();
        }
    }

    [AvaloniaFact]
    public async Task Account_and_launch_settings_update_independently_of_mod_scans()
    {
        using var fixture = new Fixture();
        var home = fixture.Home;
        var settings = fixture.Shell.Settings;
        settings.Current.NexusApiKey = "first";
        using var activation = new CancellationTokenSource();
        await home.OnActivatedAsync(activation.Token);
        Assert.Equal("Premium", home.NexusAccountLabel);
        settings.Current.LastLaunchAt = DateTimeOffset.Now;
        await settings.SaveAsync();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("刚刚启动", home.LastLaunchLabel);
        Assert.Equal(1, fixture.Account.Requests);
        settings.Current.NexusApiKey = "second";
        await settings.SaveAsync();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("免费账号", home.NexusAccountLabel);
        Assert.Equal(home.NexusAccountDetail, home.Checklist[2].Detail);
        Assert.Equal(2, fixture.Account.Requests);
        Assert.Single(fixture.Mods.Scans);
        activation.Cancel();
        settings.Current.NexusGameDomain = "other";
        await settings.SaveAsync();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, fixture.Account.Requests);
        await home.OnActivatedAsync();
        Assert.Equal(3, fixture.Account.Requests);
        settings.Current.NexusApiKey = "";
        await settings.SaveAsync();
        Dispatcher.UIThread.RunJobs();
        Assert.False(home.Checklist[2].IsDone);
        Assert.Equal("未配置", home.NexusAccountLabel);
        Assert.Equal(2, fixture.Mods.Scans.Count);
    }

    [AvaloniaFact]
    public async Task Renaming_a_version_preserves_pending_counts_but_losing_plugins_clears_them()
    {
        using var fixture = new Fixture();
        var previous = new TaskCompletionSource<IReadOnlyList<InstalledMod>>();
        fixture.Mods.Pending = previous.Task;
        var activation = fixture.Home.OnActivatedAsync();
        fixture.Shell.Game.Selected = fixture.Game with { Alias = "测试版本" };
        Assert.Equal("测试版本", fixture.Home.Checklist[0].Detail);
        previous.SetResult([Package]);
        await activation;
        Assert.True(fixture.Home.Checklist[4].IsDone);
        fixture.Shell.Game.Selected = fixture.Game with { HasBepInEx = false, HasPluginsDirectory = false };
        Assert.False(fixture.Home.Checklist[1].IsDone);
        Assert.False(fixture.Home.Checklist[4].IsDone);
        Assert.Single(fixture.Mods.Scans);
    }

    [AvaloniaFact]
    public async Task Stale_scan_cannot_overwrite_new_selection_or_its_checklist()
    {
        using var fixture = new Fixture();
        var previous = new TaskCompletionSource<IReadOnlyList<InstalledMod>>();
        fixture.Mods.Pending = previous.Task;
        var activation = fixture.Home.OnActivatedAsync();
        fixture.Mods.Pending = null;
        fixture.Shell.Game.Selected = fixture.Game with { GameDirectory = Path.Combine(fixture.Root, "second") };
        previous.SetResult([Package]);
        await activation;
        Assert.Equal("0", fixture.Home.ModCountLabel);
        Assert.False(fixture.Home.Checklist[4].IsDone);
        Assert.False(fixture.Home.IsBusy);
        Assert.Equal(2, fixture.Mods.Scans.Count);
    }

    private static readonly InstalledMod Package = new()
    {
        PackageId = "A", DirectoryPath = "A", Plugins = [new("A.dll", "A.dll", null, "A", null, true, [])]
    };

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("mk-home-").FullName;
        public FakeAppShell Shell { get; } = new(new FakeAppSettingsService());
        public ActivityLogService Activity { get; }
        public GameInstallation Game { get; }
        public HomeViewModel Home { get; }
        public CountingMods Mods { get; } = new();
        public AccountHandler Account { get; } = new();
        private readonly NexusModsClient _nexus;
        private readonly GameProcessMonitor _monitor;

        public Fixture()
        {
            Game = new(KnownGameProfiles.Full, Root, null, true, true);
            Shell.Game.Selected = Game;
            _monitor = new GameProcessMonitor(Shell.Game);
            _nexus = new NexusModsClient(() => Shell.Settings.Current.NexusApiKey, httpClient: new HttpClient(Account));
            Activity = new(Path.Combine(Root, "activity.json"));
            Home = new(Shell, null!, Mods, null!, Shell.Settings, _nexus, Activity, new SaveIsolationService(profilesRoot: Root),
                _monitor, new NxmProtocolRegistrar(), null!);
        }

        public void Dispose()
        {
            _monitor.Dispose();
            _nexus.Dispose();
            Directory.Delete(Root, recursive: true);
        }
    }

    private sealed class AccountHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            var premium = request.Headers.GetValues("apikey").Single() == "first";
            return Task.FromResult(new HttpResponseMessage
            {
                Content = new StringContent(premium ? "{\"is_premium\":true}" : "{\"is_premium\":false}")
            });
        }
    }

    private sealed class CountingMods : IModManager
    {
        public List<GameInstallation> Scans { get; } = [];
        public IReadOnlyList<InstalledMod> Result { get; set; } = [];
        public Task<IReadOnlyList<InstalledMod>>? Pending { get; set; }

        public Task<IReadOnlyList<InstalledMod>> ScanAsync(GameInstallation game, CancellationToken token)
        {
            Scans.Add(game);
            return Pending ?? Task.FromResult(Result);
        }

        public Task<OperationResult> AdoptAsync(GameInstallation game, InstalledMod mod, PackageSource? source, CancellationToken token) => throw new NotSupportedException();
        public Task<OperationResult> DeleteWholePackageAsync(GameInstallation game, InstalledMod mod, CancellationToken token) => throw new NotSupportedException();
        public Task<OperationResult> SetEnabledAsync(GameInstallation game, InstalledMod mod, bool enabled, CancellationToken token) => throw new NotSupportedException();
        public Task<OperationResult> UninstallManagedAsync(GameInstallation game, InstalledMod mod, CancellationToken token) => throw new NotSupportedException();
    }
}
