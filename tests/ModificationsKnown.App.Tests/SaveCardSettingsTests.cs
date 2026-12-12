using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using ModificationsKnown.App.Services;
using ModificationsKnown.App.ViewModels;
using ModificationsKnown.App.Views;
using ModificationsKnown.Core.Settings;
using ModificationsKnown.Infrastructure.Windows;

namespace ModificationsKnown.App.Tests;

public sealed class SaveCardSettingsTests
{
    [AvaloniaFact]
    public async Task ArtworkRoleAndFontUseTheSettingsPagesSaveAndDiscardActions()
    {
        var settings = new FakeAppSettingsService();
        var shell = new FakeAppShell(settings);
        using var monitor = new GameProcessMonitor(shell.Game);
        var page = CreatePage(shell, monitor);
        var view = new SettingsView { DataContext = page };
        var window = HeadlessWindowHost.Show(view);
        try
        {
            var art = Assert.IsType<ComboBox>(view.FindControl<ComboBox>("SaveArtworkPicker"));
            var role = Assert.IsType<ComboBox>(view.FindControl<ComboBox>("SaveCharacterPicker"));
            var font = Assert.IsType<ComboBox>(view.FindControl<ComboBox>("SaveFontPicker"));
            Assert.Equal((0, 0, 0), (art.SelectedIndex, role.SelectedIndex, font.SelectedIndex));
            Assert.False(page.HasUnsavedChanges);
            role.SelectedIndex = 2;
            art.SelectedIndex = 1;
            font.SelectedIndex = 1;
            Assert.False(role.IsEffectivelyVisible);
            Assert.True(page.HasUnsavedChanges);
            Assert.Equal(new SaveCardPreferences(), settings.Current.SaveCardPreferences);
            await page.OnActivatedAsync();
            Assert.Equal((1, 2, 1), (art.SelectedIndex, role.SelectedIndex, font.SelectedIndex));
            page.DiscardChangesCommand.Execute(null);
            Assert.True(role.IsEffectivelyVisible);
            Assert.Equal((0, 0, 0), (art.SelectedIndex, role.SelectedIndex, font.SelectedIndex));
            Assert.Equal(0, settings.SaveCount);

            role.SelectedIndex = 3;
            art.SelectedIndex = 2;
            font.SelectedIndex = 1;
            settings.Current.CompactSaveList = true;
            await page.SaveCommand.ExecuteAsync(null);
            Assert.Equal(1, settings.SaveCount);
            Assert.Equal(0, shell.GameRefreshCount);
            Assert.True(settings.Current.CompactSaveList);
            Assert.Equal(new SaveCardPreferences(SaveCardArtwork.LayerIcon, SaveLayerFont.Interface, SaveCardCharacter.Dune),
                settings.Current.SaveCardPreferences);
            Assert.False(page.HasUnsavedChanges);
            role.SelectedIndex = 1;
            art.SelectedIndex = 0;
            font.SelectedIndex = 0;
            page.DiscardChangesCommand.Execute(null);
            Assert.Equal((2, 3, 1), (art.SelectedIndex, role.SelectedIndex, font.SelectedIndex));
        }
        finally { HeadlessWindowHost.Close(window); }
    }

    [AvaloniaFact]
    public async Task FailedSaveKeepsCommittedPreferencesAndTheDraftCanBeDiscarded()
    {
        var settings = new UnwritableSettings();
        var shell = new FakeAppShell(settings);
        using var monitor = new GameProcessMonitor(shell.Game);
        var page = CreatePage(shell, monitor);
        page.SaveArtwork = SaveCardArtwork.Screenshot;

        await page.SaveCommand.ExecuteAsync(null);

        Assert.Equal(StatusKind.Error, shell.LastStatusKind);
        Assert.Equal(SaveCardArtwork.CharacterLoading, settings.Current.SaveCardPreferences.Artwork);
        Assert.True(page.HasUnsavedChanges);
        page.DiscardChangesCommand.Execute(null);
        Assert.Equal(SaveCardArtwork.CharacterLoading, page.SaveArtwork);
        Assert.False(page.HasUnsavedChanges);
    }

    [AvaloniaFact]
    public async Task OnlyGamePathChangesAndExplicitDetectionRequestAScan()
    {
        var settings = new FakeAppSettingsService();
        var shell = new FakeAppShell(settings);
        using var monitor = new GameProcessMonitor(shell.Game);
        var page = CreatePage(shell, monitor);
        page.PreventMultipleInstances = !page.PreventMultipleInstances;
        await page.SaveCommand.ExecuteAsync(null);
        Assert.Equal(0, shell.GameRefreshCount);
        Assert.Equal(1, settings.SaveCount);
        page.GamePath = Path.GetTempPath();
        await page.SaveCommand.ExecuteAsync(null);
        Assert.Equal(1, shell.GameRefreshCount);
        page.GamePath = $"  {page.GamePath}  ";
        page.NexusDomain = "changed-domain";
        await page.SaveCommand.ExecuteAsync(null);
        Assert.Equal(1, shell.GameRefreshCount);
        await page.RediscoverInstancesCommand.ExecuteAsync(null);
        Assert.Equal(2, shell.GameRefreshCount);
    }

    [AvaloniaFact]
    public async Task ReactivationAndSelectionPreserveUnchangedVersionRowsAndAliasDrafts()
    {
        var settings = new FakeAppSettingsService();
        var shell = new FakeAppShell(settings);
        using var monitor = new GameProcessMonitor(shell.Game);
        var first = new ModificationsKnown.Core.Games.GameInstallation(ModificationsKnown.Core.Games.KnownGameProfiles.Full,
            Path.Combine(Path.GetTempPath(), "full"), null, false, false);
        var second = first with { GameDirectory = Path.Combine(Path.GetTempPath(), "other") };
        shell.Game.Installations.Add(first);
        shell.Game.Installations.Add(second);
        shell.Game.Selected = first;
        var page = CreatePage(shell, monitor);
        var row = page.GameVersions.Single(v => v.IsCurrent);
        row.Alias = "未保存的别名";
        await page.OnActivatedAsync();
        Assert.Contains(row, page.GameVersions);
        shell.Game.Selected = second;
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Same(row, page.GameVersions.Single(v => v.Path == first.GameDirectory));
        Assert.False(row.IsCurrent);
        Assert.Equal("未保存的别名", row.Alias);
        Assert.True(row.IsAliasDirty);
        Assert.Equal(second, page.GameVersions.Single(v => v.IsCurrent).Installation);
    }

    private static SettingsViewModel CreatePage(FakeAppShell shell, GameProcessMonitor monitor) =>
        new(shell, shell.Settings, null!, null!, new FakeFilePickerService(), new FakeAppLogger(),
            new NxmProtocolRegistrar(), null!, null!, null!, monitor);

    private sealed class UnwritableSettings : IAppSettingsService
    {
        public AppSettings Current { get; } = new();
        public event EventHandler? Changed { add { } remove { } }
        public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SaveAsync(CancellationToken cancellationToken = default) => Task.FromException(new IOException("read-only"));
    }
}
