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
