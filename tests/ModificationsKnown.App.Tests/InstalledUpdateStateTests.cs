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

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Together_archived_nxm_install_offers_latest_after_refresh_and_cached_check(bool historical)
    {
        using var fixture = new Fixture();
        await fixture.InstallTogetherAsync(historical);
        await fixture.Page.OnActivatedAsync();
        await fixture.Page.CheckUpdatesCommand.ExecuteAsync(null);
        var row = Assert.Single(fixture.Page.Mods);
        Assert.True(row.HasUpdate, fixture.Page.UpdateSummary);
        Assert.Equal("v5.5.6", row.LatestVersionLabel);
        var diagnostic = Assert.Single(fixture.Log.Comparisons);
        Assert.Contains("installedFile=3685", diagnostic);
        Assert.Contains("installed=5.5.5 evidence=" + (historical ? "legacy-upload+plugin" : "nxm-upload"), diagnostic);
        Assert.Contains("candidate=5.5.6 decision=update", diagnostic);
        Assert.DoesNotContain(fixture.Game.GameDirectory, diagnostic);
        Assert.DoesNotContain("fixture", diagnostic);
        Assert.DoesNotContain("test-key", diagnostic);
        Assert.Contains("/v3/mod-files/67/versions", fixture.Network.Paths);
        Assert.Contains("/v3/mod-files/new-group/versions", fixture.Network.Paths);
        await fixture.Page.RefreshCommand.ExecuteAsync(null);
        Assert.True(Assert.Single(fixture.Page.Mods).HasUpdate);
        fixture.Network.Paths.Clear();
        await fixture.Page.CheckUpdatesCommand.ExecuteAsync(null);
        Assert.True(Assert.Single(fixture.Page.Mods).HasUpdate);
        Assert.Empty(fixture.Network.Paths);

        await fixture.UpdateTogetherAsync();
        await fixture.Page.RefreshCommand.ExecuteAsync(null);
        await fixture.Page.CheckUpdatesCommand.ExecuteAsync(null);
        Assert.False(Assert.Single(fixture.Page.Mods).HasUpdate);
        Assert.False(fixture.Page.HasUpdates);
    }

    [AvaloniaTheory]
    [InlineData("5.5.6", 3685, false)] // same-content reupload, older DLL remains
    [InlineData("5.5.5", 9000, true)] // payload belongs to another upload
    [InlineData("5.5.4", 3685, true)] // no plugin corroborates this historical version
    public async Task Historical_source_requires_exact_upload_and_plugin_evidence(string version, int responseId, bool unresolved)
    {
        using var fixture = new Fixture();
        fixture.Network.LegacyVersion = version;
        fixture.Network.LegacyResponseId = responseId;
        await fixture.InstallTogetherAsync(true);
        await fixture.Page.OnActivatedAsync();
        await fixture.Page.CheckUpdatesCommand.ExecuteAsync(null);
        Assert.False(Assert.Single(fixture.Page.Mods).HasUpdate);
        Assert.Equal(UpdateStatus.ForCheck(1, 0, unresolved ? 1 : 0).Message, fixture.Page.UpdateSummary);
    }

    [AvaloniaTheory]
    [InlineData("v3-file-group", "5.5.6", "3685")]
    [InlineData(null, "5.5.7", "3685")]
    [InlineData(null, "5.5.6", "67")]
    public async Task Explicit_v3_groups_higher_source_and_historical_group_ids_keep_the_recorded_release(
        string? kind, string version, string fileId)
    {
        using var fixture = new Fixture();
        await fixture.InstallTogetherAsync(true, kind, version, fileId);
        await fixture.Page.OnActivatedAsync();
        await fixture.Page.CheckUpdatesCommand.ExecuteAsync(null);
        Assert.False(Assert.Single(fixture.Page.Mods).HasUpdate);
        Assert.Equal(UpdateStatus.ForCheck(1, 0, 0).Message, fixture.Page.UpdateSummary);
        Assert.DoesNotContain(fixture.Network.Paths, path => path.EndsWith("/3685.json") || path.EndsWith("/67.json"));
    }

    [AvaloniaFact]
    public async Task Rate_limited_historical_upload_prompts_with_unknown_version_and_preserves_package_on_cancel()
    {
        using var fixture = new Fixture();
        await fixture.InstallTogetherAsync(true);
        fixture.Network.ThrottledPath = "/v1/games/scavprototype/mods/67/files/3685.json";
        await fixture.UpdateTogetherAsync(cancel: true);
        Assert.Contains(fixture.Network.ThrottledPath, fixture.Network.Paths);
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
        public ComparisonLogger Log { get; } = new();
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
            var logger = Log;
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

        public async Task InstallTogetherAsync(bool historical, string? kind = null, string version = "5.5.6", string fileId = "3685")
        {
            var archivePath = Path.Combine(_root, "Together.zip");
            var dll = await File.ReadAllBytesAsync(typeof(UpdatedPlugin).Assembly.Location);
            var metadata = Encoding.UTF8.GetBytes("\u0006test.a\u0008Together\u00055.5.6");
            var offset = dll.AsSpan().IndexOf(metadata);
            Assert.True(offset >= 0);
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                var helper = (byte[])dll.Clone();
                Encoding.UTF8.GetBytes("Helper77").CopyTo(helper, offset + 8);
                using (var dependency = archive.CreateEntry("BepInEx/plugins/Together/ADep.dll").Open())
                    dependency.Write(helper);
                dll[offset + metadata.Length - 1] = (byte)'5';
                using var plugin = archive.CreateEntry("BepInEx/plugins/Together/CasualtiesMP.dll").Open();
                plugin.Write(dll);
            }
            if (historical)
            {
                var result = await _installer.InstallArchiveAsync(Game, archivePath,
                    source: PackageSource.Nexus("Together", "scavprototype", "67", "36039070580803", fileId, version) with { FileIdKind = kind });
                Assert.True(result.AllSucceeded, result.Message);
                return;
            }
            await InstallNxmAsync(archivePath, "3685", "5.5.5");
        }

        public async Task UpdateTogetherAsync(bool cancel = false)
        {
            var archivePath = Path.Combine(_root, "Together-5.5.6.zip");
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
                archive.CreateEntryFromFile(typeof(UpdatedPlugin).Assembly.Location, "BepInEx/plugins/Together/CasualtiesMP.dll");
            await InstallNxmAsync(archivePath, "4000", "5.5.6", cancel);
        }

        private async Task InstallNxmAsync(string archivePath, string fileId, string expectedVersion, bool cancel = false)
        {
            var settings = new FakeAppSettingsService();
            settings.Current.NexusApiKey = "fixture";
            settings.Current.NexusGameDomain = "scavprototype";
            var shell = new FakeAppShell(settings);
            shell.Game.Selected = Game;
            var operations = new ModOperationService(new BepInExModManager(), _installer);
            var dialogs = new ConfirmDialogs { CancelUpdate = cancel };
            var discover = new DiscoverViewModel(shell, _nexus, settings, new FixtureDownloader(archivePath), operations,
                null!, _sources, null!, dialogs, Updates, new ModUpdateResolver(_nexus, operations), new FakeAppLogger(), Path.Combine(_root, "downloads"));
            await discover.HandleNxmLinkAsync($"nxm://scavprototype/mods/67/files/{fileId}");
            if (cancel)
            {
                Assert.Contains("版本未知", dialogs.UpdateMessage);
                Assert.Contains("已取消", discover.DownloadStatus);
                Assert.Equal("3685", Assert.Single(await operations.ScanAsync(Game)).Source?.FileId);
                Assert.True(File.Exists(Path.Combine(_root, "downloads", "nxm-67-4000.zip")));
                return;
            }
            Assert.True(discover.DownloadStatus == "安装完成。", shell.LastStatus ?? discover.DownloadStatus);
            Assert.DoesNotContain("但版本记录", shell.LastStatus);
            var sidecar = _sources.Get(_root, "Together");
            Assert.Equal(expectedVersion, sidecar?.Version);
            Assert.Equal(PackageSource.LegacyUpload, sidecar?.FileIdKind);
            var installed = Assert.Single(await operations.ScanAsync(Game));
            Assert.Equal(expectedVersion, installed.UpdateVersion);
            Assert.Equal(fileId, installed.Source?.FileId);
            Assert.Equal(installed.Source, sidecar!.ToPackageSource());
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

    [BepInPlugin("test.a", "Together", "5.5.6")]
    private sealed class UpdatedPlugin { }

    private sealed class ComparisonLogger : ModificationsKnown.Core.Diagnostics.IAppLogger
    {
        public List<string> Comparisons { get; } = [];
        public string LogDirectory => string.Empty;
        public void Debug(string message) { if (message.StartsWith("[UpdateCheck]")) Comparisons.Add(message); }
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message, Exception? exception = null) { }
        public Task<string> ReadRecentAsync(int maxCharacters = 60_000, CancellationToken cancellationToken = default) => Task.FromResult(string.Empty);
    }

    private sealed class FixtureDownloader(string archive) : ModificationsKnown.Core.Network.IFileDownloader
    {
        public Task<ModificationsKnown.Core.Common.OperationResult> DownloadAsync(string url, string destinationPath,
            IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            File.Copy(archive, destinationPath, overwrite: true);
            return Task.FromResult(ModificationsKnown.Core.Common.OperationResult.Ok());
        }
    }

    private sealed class NexusHandler : HttpMessageHandler
    {
        public string? PausePath { get; set; }
        public string? FailPath { get; set; }
        public string? ThrottledPath { get; set; }
        public System.Collections.Concurrent.ConcurrentQueue<string> Paths { get; } = new();
        public string Version { get; set; } = "5.5.6";
        public string LegacyVersion { get; set; } = "5.5.5";
        public int LegacyResponseId { get; set; } = 3685;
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
                "/v1/games/scavprototype/mods/67/files/4000.json" => """{"file_id":4000,"version":"5.5.6"}""",
                "/v1/games/scavprototype/mods/67/files/3685/download_link.json" or "/v1/games/scavprototype/mods/67/files/4000/download_link.json" => """[{"URI":"https://fixture.invalid/download.zip"}]""",
                "/v1/games/scavprototype/mods/67/files/3685.json" => System.Text.Json.JsonSerializer.Serialize(new { file_id = LegacyResponseId, version = LegacyVersion, mod_version = "5.5.6" }),
                "/v3/games/scavprototype/mods/67" => """{"data":{"id":"36039070580803","game_scoped_id":"67","name":"Together","version":"5.5.6"}}""",
                "/v3/mods/36039070580803/files" => """{"data":{"mod_files":[{"id":"67","name":"Archive"},{"id":"new-group","name":"Main"}]}}""",
                "/v3/mod-files/67/versions" => """{"data":{"versions":[{"id":"old","version":"5.5.5"}]}}""",
                "/v3/mod-files/new-group/versions" => """{"data":{"versions":[{"id":"new","name":"Together 5.5.6","version":""}]}}""",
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
        public bool CancelUpdate { get; init; }
        public string? UpdateMessage { get; private set; }
        public Task<UpdateModChoice?> ConfirmUpdateAsync(string title, string message, bool showBackupOption)
        {
            UpdateMessage = message;
            return Task.FromResult<UpdateModChoice?>(CancelUpdate ? null : new(false));
        }
        public Task AlertAsync(string title, string message, string closeText) => throw new NotSupportedException();
        public Task<string?> PromptAsync(string title, string message, string initialValue, string watermark) => throw new NotSupportedException();
        public Task<NexusMatch?> PickNexusMatchAsync(string gameDomain, string suggestedName) => throw new NotSupportedException();
        public Task<bool> PromptNxmAsync() => throw new NotSupportedException();
        public Task<bool> ConfirmBepInExUninstallAsync(GameInstallation installation) => throw new NotSupportedException();
        public Task<InstanceDeletionPlan?> PickInstanceDeletionAsync(GameInstallation installation, IReadOnlyList<InstanceSaveFile> saves,
            string profileDirectory, string suggestedTarget) => throw new NotSupportedException();
    }
}
