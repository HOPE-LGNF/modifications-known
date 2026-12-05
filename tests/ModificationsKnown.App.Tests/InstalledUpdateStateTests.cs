using System.IO.Compression;
using System.Net;
using System.Text;
using Avalonia.Headless.XUnit;
using ModificationsKnown.App.Services;
using ModificationsKnown.App.ViewModels;
using ModificationsKnown.Core.Games;
using ModificationsKnown.Core.Mods;
using ModificationsKnown.Infrastructure.BepInEx;
using ModificationsKnown.Infrastructure.Installation;
using ModificationsKnown.Infrastructure.Nexus;
using ModificationsKnown.Infrastructure.Storage;

namespace ModificationsKnown.App.Tests;

public sealed class InstalledUpdateStateTests
{
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Removing_and_reinstalling_A_preserves_only_Bs_update(bool deleteDirectory)
    {
        using var fixture = new Fixture();
        await fixture.InstallOriginalsAndCheckAsync();
        var remove = deleteDirectory ? fixture.A.DeleteWholeCommand : fixture.A.UninstallCommand;
        await remove.ExecuteAsync(null);
        Assert.DoesNotContain(fixture.Page.Mods, item => item.Mod.PackageId == "A");
        await fixture.Page.InstallArchivesAsync([fixture.NewArchive]);
        Assert.Equal("5.5.6", fixture.A.Mod.UpdateVersion);
        fixture.AssertOnlyBHasUpdate();
    }

    [AvaloniaFact]
    public async Task Loose_dll_with_the_same_id_does_not_clear_a_packages_update()
    {
        using var fixture = new Fixture();
        await fixture.InstallOriginalsAndCheckAsync();
        await File.WriteAllTextAsync(Path.Combine(fixture.Game.PluginsDirectory, "B.dll"), "loose");
        await fixture.Page.RefreshCommand.ExecuteAsync(null);
        await fixture.Page.CheckUpdatesCommand.ExecuteAsync(null);
        await fixture.Page.RefreshCommand.ExecuteAsync(null);

        var rows = fixture.Page.Mods.Where(item => item.Mod.PackageId == "B").ToArray();
        Assert.Equal(2, rows.Length);
        Assert.True(Assert.Single(rows, item => item.CanDeleteWhole).HasUpdate);
        Assert.False(Assert.Single(rows, item => !item.CanDeleteWhole).HasUpdate);
    }

    [AvaloniaFact]
    public async Task Local_replacement_keeps_the_Nexus_mod_and_uses_the_new_archives_version()
    {
        using var fixture = new Fixture();
        await fixture.InstallOriginalsAndCheckAsync();
        await fixture.Page.InstallArchivesAsync([fixture.NewArchive]);

        Assert.Equal("5.5.6", fixture.A.Mod.UpdateVersion);
        Assert.Equal("A", fixture.A.Mod.Source?.ModUid);
        Assert.Null(fixture.A.Mod.Source?.FileId);
        fixture.AssertOnlyBHasUpdate();
        await fixture.Page.CheckUpdatesCommand.ExecuteAsync(null);
        fixture.AssertOnlyBHasUpdate();
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rescan_during_a_check_discards_stale_file_and_account_results(bool pauseAccount)
    {
        using var fixture = new Fixture();
        await fixture.InstallOriginalsAndCheckAsync();
        fixture.Clock.Advance(TimeSpan.FromHours(1));
        fixture.Network.PausePath = pauseAccount ? "/v1/users/validate.json" : "/v3/mods/A/files";
        var check = fixture.Page.CheckUpdatesCommand.ExecuteAsync(null);
        await fixture.Network.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            // External replacement: no local install or ModsChanged notification invalidates the page.
            var result = await fixture.Updates.InstallReplacingAsync(fixture.Game, fixture.A.Mod,
                fixture.NewArchive, PackageSource.Nexus("A", "test", "1", "A", "new", "5.5.6"), false);
            Assert.True(result.Success, result.Message);
            await fixture.Page.RefreshCommand.ExecuteAsync(null);
        }
        finally
        {
            fixture.Network.Release.TrySetResult();
            await check;
        }

        fixture.AssertOnlyBHasUpdate();
        Assert.DoesNotContain("2 个可更新", fixture.Page.UpdateSummary);
        await fixture.Page.RefreshCommand.ExecuteAsync(null);
        fixture.AssertOnlyBHasUpdate();
    }

    [AvaloniaFact]
    public async Task Failed_lookup_keeps_the_old_badge_without_counting_it_as_a_new_finding()
    {
        using var fixture = new Fixture();
        await fixture.InstallOriginalsAndCheckAsync();
        fixture.Clock.Advance(TimeSpan.FromHours(1));
        fixture.Network.FailPath = "/v3/mods/A/files";
        fixture.Network.Version = "5.5.5";
        await fixture.Page.CheckUpdatesCommand.ExecuteAsync(null);

        var message = UpdateStatus.ForCheck(2, 0, 1).Message;
        Assert.True(fixture.A.HasUpdate);
        Assert.Equal(message, fixture.Page.UpdateSummary);
        await fixture.Page.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(message, fixture.Page.UpdateSummary);
    }

    [AvaloniaFact]
    public async Task Repeated_check_with_fresh_successes_sends_no_network_request()
    {
        using var fixture = new Fixture();
        await fixture.InstallOriginalsAndCheckAsync();
        fixture.Network.Paths.Clear();
        await fixture.Page.CheckUpdatesCommand.ExecuteAsync(null);
        Assert.Empty(fixture.Network.Paths);
        Assert.True(fixture.A.HasUpdate);
        Assert.True(fixture.Page.CanOneClickUpdate);
    }

    [AvaloniaTheory]
    [InlineData("/v3/mods/A/files")]
    [InlineData("/v1/users/validate.json")]
    public async Task Rate_limited_check_keeps_badges_and_suppresses_follow_up_requests(string throttledPath)
    {
        using var fixture = new Fixture();
        await fixture.InstallOriginalsAndCheckAsync();
        fixture.Clock.Advance(TimeSpan.FromHours(1));
        fixture.Network.ThrottledPath = throttledPath;
        fixture.Network.Paths.Clear();
        await fixture.Page.CheckUpdatesCommand.ExecuteAsync(null);
        Assert.True(fixture.A.HasUpdate);
        Assert.True(fixture.Page.CanOneClickUpdate);
        Assert.Contains("请求受限", fixture.Page.UpdateSummary);
        if (throttledPath != "/v1/users/validate.json")
            Assert.DoesNotContain("/v1/users/validate.json", fixture.Network.Paths);
        fixture.Network.Paths.Clear();
        fixture.Clock.Advance(TimeSpan.FromSeconds(59));
        await fixture.Page.CheckUpdatesCommand.ExecuteAsync(null);
        Assert.Empty(fixture.Network.Paths);
        Assert.True(fixture.A.HasUpdate);
        Assert.Contains("请求受限", fixture.Page.UpdateSummary);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "mk-update-state-" + Guid.NewGuid().ToString("N"));
        private readonly ArchiveModInstaller _installer = new();
        private readonly NexusModsClient _nexus;
        private readonly GameProcessMonitor _monitor;
        private readonly JsonInstalledSourceStore _sources;
        public GameInstallation Game { get; }
        public PackageUpdateService Updates { get; }
        public InstalledUpdateBatchTests.Clock Clock { get; } = new();
        public NexusHandler Network { get; } = new();
        public InstalledViewModel Page { get; }
        public string NewArchive { get; }
        public InstalledModItemViewModel A => Page.Mods.Single(item => item.Mod.PackageId == "A");
        private InstalledModItemViewModel B => Page.Mods.Single(item => item.Mod.PackageId == "B");

        public Fixture()
        {
            Game = new GameInstallation(KnownGameProfiles.Full, _root, null, true, true);
            Directory.CreateDirectory(Game.PluginsDirectory);
            var settings = new FakeAppSettingsService();
            var shell = new FakeAppShell(settings);
            shell.Game.Selected = Game;
            var logger = new FakeAppLogger();
            _monitor = new GameProcessMonitor(shell.Game);
            _sources = new JsonInstalledSourceStore(path: Path.Combine(_root, "sources.json"));
            _nexus = new NexusModsClient(() => "test-key", logger, new HttpClient(Network), Clock);
            var operations = new ModOperationService(new BepInExModManager(), _installer);
            Updates = new PackageUpdateService(operations);
            Page = new InstalledViewModel(shell, operations, new ConfirmDialogs(), settings,
                new NexusMatchService(_nexus, settings, logger), _sources, new FakeFilePickerService(),
                new NexusManualMatchStore(), new ModGroupStore(Path.Combine(_root, "groups.json")),
                _nexus, null!, _monitor, null!, Updates, new ModUpdateResolver(_nexus, operations), null!, logger, Clock);
            NewArchive = Path.Combine(_root, "new.zip");
            using var archive = ZipFile.Open(NewArchive, ZipArchiveMode.Create);
            archive.CreateEntryFromFile(typeof(UpdatedPlugin).Assembly.Location, "BepInEx/plugins/A/A.dll");
        }

        public async Task InstallOriginalsAndCheckAsync()
        {
            foreach (var (name, id) in new[] { ("A", "1"), ("B", "2") })
            {
                var archivePath = Path.Combine(_root, name + ".zip");
                using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
                using (var writer = new StreamWriter(archive.CreateEntry($"BepInEx/plugins/{name}/{name}.dll").Open()))
                    writer.Write("old content");
                var result = await _installer.InstallArchiveAsync(Game, archivePath,
                    source: PackageSource.Nexus(name, "test", id, name, "old", "5.5.5"));
                Assert.True(result.AllSucceeded, result.Message);
                await _sources.RecordAsync([new InstalledSource(_root, name, name, "test", id, name,
                    "5.5.5", "old", DateTimeOffset.UtcNow)]);
            }
            await Page.OnActivatedAsync();
            await Page.CheckUpdatesCommand.ExecuteAsync(null);
            Assert.True(A.HasUpdate);
            Assert.True(B.HasUpdate);
            Assert.True(Page.CanOneClickUpdate);
        }

        public void AssertOnlyBHasUpdate()
        {
            Assert.False(A.HasUpdate);
            Assert.Empty(A.LatestVersionLabel);
            Assert.True(B.HasUpdate);
            Assert.Equal("v5.5.6", B.LatestVersionLabel);
            Assert.True(Page.HasUpdates);
            Assert.True(Page.CanOneClickUpdate);
        }

        public void Dispose()
        {
            _nexus.Dispose();
            _monitor.Dispose();
            Directory.Delete(_root, true);
        }
    }

    // The real archive inspector and scanner both read this fixture's BepInEx metadata.
    [AttributeUsage(AttributeTargets.Class)]
    private sealed class BepInPluginAttribute(string guid, string name, string version) : Attribute
    {
        public string Version { get; } = version;
        public string Name { get; } = name;
        public string Guid { get; } = guid;
    }

    [BepInPlugin("test.a", "A", "5.5.6")]
    private sealed class UpdatedPlugin { }

    private sealed class NexusHandler : HttpMessageHandler
    {
        public string? PausePath { get; set; }
        public string? FailPath { get; set; }
        public string? ThrottledPath { get; set; }
        public System.Collections.Concurrent.ConcurrentQueue<string> Paths { get; } = new();
        public string Version { get; set; } = "5.5.6";
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            Paths.Enqueue(path);
            if (path == ThrottledPath) return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            if (path == PausePath)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(token);
            }
            if (path == FailPath) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            var body = path switch
            {
                "/v3/mods/A/files" or "/v3/mods/B/files" => """{"data":{"mod_files":[{"id":"file","name":"Main"}]}}""",
                "/v3/mod-files/file/versions" => System.Text.Json.JsonSerializer.Serialize(new { data = new { versions = new[] { new { id = "version", version = Version } } } }),
                "/v1/users/validate.json" => """{"is_premium":true}""",
                _ => "{}"
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class ConfirmDialogs : IUserDialogService
    {
        public Task<bool> ConfirmAsync(string title, string message, string confirmText, string cancelText) => Task.FromResult(true);
        public Task<bool> ConfirmDangerAsync(string title, string message, string confirmText, string cancelText, string? warning) => Task.FromResult(true);
        public Task<UpdateModChoice?> ConfirmUpdateAsync(string title, string message, bool showBackupOption) => Task.FromResult<UpdateModChoice?>(new(false));
        public Task AlertAsync(string title, string message, string closeText) => throw new NotSupportedException();
        public Task<string?> PromptAsync(string title, string message, string initialValue, string watermark) => throw new NotSupportedException();
        public Task<NexusMatch?> PickNexusMatchAsync(string gameDomain, string suggestedName) => throw new NotSupportedException();
        public Task<bool> PromptNxmAsync() => throw new NotSupportedException();
        public Task<bool> ConfirmBepInExUninstallAsync(GameInstallation installation) => throw new NotSupportedException();
        public Task<InstanceDeletionPlan?> PickInstanceDeletionAsync(GameInstallation installation, IReadOnlyList<InstanceSaveFile> saves,
            string profileDirectory, string suggestedTarget) => throw new NotSupportedException();
    }
}
