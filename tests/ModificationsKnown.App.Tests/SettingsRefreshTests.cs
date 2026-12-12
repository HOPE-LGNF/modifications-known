using Avalonia.Headless.XUnit;
using ModificationsKnown.App.Services;
using ModificationsKnown.App.ViewModels;
using ModificationsKnown.Core.Games;
using ModificationsKnown.Infrastructure.Nexus;
using ModificationsKnown.Infrastructure.Windows;

namespace ModificationsKnown.App.Tests;

public sealed class SettingsRefreshTests
{
    [AvaloniaFact]
    public async Task TestingDraftCredentialsNeverPublishesThemToOtherPages()
    {
        var settings = new FakeAppSettingsService();
        var shell = new FakeAppShell(settings);
        using var monitor = new GameProcessMonitor(shell.Game);
        var network = new SettingsProbe();
        using var client = new NexusModsClient(() => settings.Current.NexusApiKey, httpClient: new HttpClient(network));
        var page = new SettingsViewModel(shell, settings, null!, client, new FakeFilePickerService(), new FakeAppLogger(),
            new NxmProtocolRegistrar(), null!, null!, null!, monitor);
        page.NexusDomain = "sample-game";
        page.NexusApiKey = "synthetic-only";
        await page.TestNexusCommand.ExecuteAsync(null);
        await page.CheckAccountCommand.ExecuteAsync(null);
        Assert.Equal(2, network.Requests);
        Assert.True(network.AllUseDraft);
        Assert.Contains("成功", page.ConnectionStatus);
        Assert.Equal("scavprototype", settings.Current.NexusGameDomain);
        Assert.Empty(settings.Current.NexusApiKey);
        Assert.True(page.HasUnsavedChanges);
        Assert.Equal(0, settings.SaveCount);
        page.DiscardChangesCommand.Execute(null);
        Assert.Equal("scavprototype", page.NexusDomain);
        Assert.Empty(page.NexusApiKey);
    }

    private sealed class SettingsProbe : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public bool AllUseDraft { get; private set; } = true;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            AllUseDraft &= request.Headers.TryGetValues("apikey", out var keys) && keys.Single() == "synthetic-only";
            if (request.Content is not null)
                AllUseDraft &= (await request.Content.ReadAsStringAsync(token)).Contains("sample-game");
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(request.Content is null ? "{}" : """{"data":{"mods":{"totalCount":0,"nodes":[]}}}""")
            };
        }
    }

    [Fact]
    public async Task UnchangedDetectionRetainsSelectionAndLoaderRefreshTouchesOnlyOneInstallation()
    {
        var root = Directory.CreateTempSubdirectory("mk-detect-scope-");
        try
        {
            var store = new GameInstanceStore(Path.Combine(root.FullName, "instances.json"));
            var game = new GameContext(store);
            var full = new GameInstallation(KnownGameProfiles.Full, root.CreateSubdirectory("one").FullName, null, false, false);
            var demo = new GameInstallation(KnownGameProfiles.Demo, root.CreateSubdirectory("two").FullName, null, false, false);
            var locator = new Locator([full, demo]);
            await game.InitializeAsync(locator);
            var original = game.Selected;
            var peer = game.Installations[1];
            var events = new List<GameInstallation?>();
            game.Changed += (_, _) => events.Add(game.Selected);
            var mutations = 0;
            game.Installations.CollectionChanged += (_, _) => mutations++;
            await game.RefreshAsync(locator);
            Assert.Equal(0, mutations);
            Assert.Same(original, game.Selected);
            Assert.Empty(events);
            Directory.CreateDirectory(full.PluginsDirectory);
            game.RefreshLoader(full.GameDirectory);
            Assert.True(game.Selected!.HasPluginsDirectory);
            Assert.True(game.Selected.HasBepInEx);
            Assert.Same(peer, game.Installations[1]);
            Assert.Same(game.Selected, Assert.Single(events));
            game.RefreshLoader(full.GameDirectory);
            Assert.Equal(1, mutations);
        }
        finally { root.Delete(true); }
    }

    private sealed class Locator(IReadOnlyList<GameInstallation> list) : IGameLocator
    {
        public Task<IReadOnlyList<GameInstallation>> DetectAsync(CancellationToken token = default) => Task.FromResult(list);
        public Task<GameInstallation?> InspectAsync(string path, CancellationToken token = default) => throw new NotSupportedException();
    }
}
