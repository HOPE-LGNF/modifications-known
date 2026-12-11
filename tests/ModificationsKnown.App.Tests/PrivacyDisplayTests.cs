using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ModificationsKnown.App.Presentation;
using ModificationsKnown.App.Services;
using ModificationsKnown.Infrastructure.Saves;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Controls.Primitives;
using ModificationsKnown.App.Views;

namespace ModificationsKnown.App.Tests;

public sealed class PrivacyDisplayTests
{
    private static string LocalPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Game");

    [AvaloniaFact]
    public void OpenHomeAndModalUpdateWithoutChangingModelOrTooltipSource()
    {
        var model = new { GamePath = LocalPath, HasGame = true };
        var home = new HomeView { DataContext = model };
        var window = HeadlessWindowHost.Show(home);
        var dialog = new ConfirmDialog("NXM", $"handler=\"{LocalPath}\"", "OK", "", false);
        var message = dialog.FindControl<TextBlock>("MessageText")!;
        try
        {
            dialog.Show(window);
            Dispatcher.UIThread.RunJobs();
            var display = home.GetVisualDescendants().OfType<TextBlock>().Single(block => block.Text == LocalPath);
            foreach (var hide in new[] { true, false })
            {
                PrivacyDisplay.Current.HideUserName = hide;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(hide, display.Text!.Contains("***"));
                Assert.Equal(display.Text, ToolTip.GetTip(display));
                Assert.Equal(hide, message.Text!.Contains("***"));
                Assert.Equal(LocalPath, model.GamePath);
            }
        }
        finally
        {
            PrivacyDisplay.Current.HideUserName = false;
            HeadlessWindowHost.Close(dialog);
            HeadlessWindowHost.Close(window);
        }
    }

    [AvaloniaFact]
    public async Task DiscoverSelectionContainsFormattedPathAndPreservesThirdPartyAuthor()
    {
        var description = $"By {Environment.UserName}. Install in {LocalPath}";
        var view = new DiscoverView { DataContext = new
        {
            HasSelection = true,
            SelectedCard = new { Author = Environment.UserName },
            Details = new { DescriptionText = description }
        } };
        var window = HeadlessWindowHost.Show(view);
        try
        {
            PrivacyDisplay.Current.HideUserName = true;
            Dispatcher.UIThread.RunJobs();
            var selectable = view.FindControl<SelectableTextBlock>("DescriptionText")!;
            selectable.SelectionStart = 0;
            selectable.SelectionEnd = selectable.Text!.Length;
            Assert.StartsWith($"By {Environment.UserName}.", selectable.SelectedText);
            Assert.DoesNotContain(LocalPath, selectable.SelectedText);
            Assert.Contains("***", selectable.SelectedText);
            selectable.Copy();
            Assert.Equal(selectable.SelectedText, await window.Clipboard!.TryGetTextAsync());
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == Environment.UserName);
        }
        finally
        {
            PrivacyDisplay.Current.HideUserName = false;
            HeadlessWindowHost.Close(window);
        }
    }

    [AvaloniaFact]
    public async Task TogetherFileListMasksPlayerDirectoriesOnlyInKnownSaveLayouts()
    {
        var files = new[] { "mp_save/NAME_Alice/save.sv", @"slot_1.mp\STEAM_123\save.sv", @"slot_1.mp\save.sv",
            "mp_debug_save/map/NAME_Bob/save.sv", "mods/NAME_Alice/save.sv", "mp_save/NAME_notes.txt" }
            .Select(path => new SaveProfileFile(path, 5, DateTime.Today)).ToArray();
        var profile = Directory.CreateTempSubdirectory("mk-privacy-card-");
        var shell = new FakeAppShell(new FakeAppSettingsService());
        using var monitor = new GameProcessMonitor(shell.Game);
        var view = new SavesView { DataContext = await SaveCardsViewTests.OpenPage(shell, monitor, profile, files) };
        var window = HeadlessWindowHost.Show(view);
        try
        {
            PrivacyDisplay.Current.HideUserName = true;
            Dispatcher.UIThread.RunJobs();
            var header = Assert.Single(view.GetVisualDescendants().OfType<ToggleButton>(),
                item => item.Name == "PlayerToggle" && item.IsEffectivelyVisible);
            Assert.Equal("玩家存档（1）", Avalonia.Automation.AutomationProperties.GetName(header));
            Assert.False(header.IsChecked);
            Assert.InRange(header.Bounds.Height, 1, 34);
            Assert.Equal((byte)0, Assert.IsAssignableFrom<ISolidColorBrush>(header.Background).Color.A);
            Assert.True(header.Focus());
            window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.True(header.IsChecked);
            Assert.Equal("▾", Assert.Single(header.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Classes.Contains("player-chevron")).Text);
            var visible = view.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).ToArray();
            var texts = visible.Select(t => t.Text).ToArray();
            Assert.Contains("mp_save/NAME_***/save.sv", texts);
            var player = Assert.Single(visible, text => text.Text == @"slot_1.mp\STEAM_***\save.sv");
            Assert.Equal(player.Text, ToolTip.GetTip(player));
            Assert.Contains("mp_debug_save/map/NAME_***/save.sv", texts);
            Assert.Contains("mods/NAME_Alice/save.sv", texts);
            Assert.Contains("mp_save/NAME_notes.txt", texts);
            Assert.Equal("mp_save/NAME_Alice/save.sv", files[0].RelativePath);
            PrivacyDisplay.Current.HideUserName = false;
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == files[0].RelativePath);
            Assert.Equal(files[1].RelativePath, player.Text);
            Assert.Equal(player.Text, ToolTip.GetTip(player));
            window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.False(header.IsChecked);
            Assert.Equal("▸", Assert.Single(header.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Classes.Contains("player-chevron")).Text);
            var playerRows = header.GetVisualAncestors().OfType<SaveLayerCard>().First()
                .FindControl<ItemsControl>("PlayerRows")!;
            Assert.False(playerRows.IsEffectivelyVisible);
            Assert.Null(playerRows.ItemsSource);
        }
        finally
        {
            PrivacyDisplay.Current.HideUserName = false;
            HeadlessWindowHost.Close(window);
            profile.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task PreviewAndActiveGroupNamesKeepTheUserMaskWhenTheSuffixAppears()
    {
        var profile = Directory.CreateTempSubdirectory("mk-private-group-");
        try
        {
            var store = new SaveGroupStore();
            store.Create(profile.FullName, Environment.UserName);
            var shell = new FakeAppShell(new FakeAppSettingsService());
            using var monitor = new GameProcessMonitor(shell.Game);
            var page = await SaveCardsViewTests.OpenPage(shell, monitor, profile);
            var view = new SavesView { DataContext = page };
            var window = HeadlessWindowHost.Show(view);
            try
            {
                PrivacyDisplay.Current.HideUserName = true;
                ComboBox Picker() => Assert.Single(view.GetVisualDescendants().OfType<ComboBox>());
                IEnumerable<TextBlock> NameParts() => Picker().GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible);
                Picker().SelectedIndex = 1;
                await page.Instances[0].PreviewTask;
                Dispatcher.UIThread.RunJobs();
                Assert.Contains(NameParts(), text => text.Text == "***" && Equals(ToolTip.GetTip(text), "***"));
                Assert.DoesNotContain(NameParts(), text => text.Text == " · 使用中");
                await page.Instances[0].UseSelectedSaveGroupCommand.ExecuteAsync(null);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(Environment.UserName, page.Instances[0].ActiveGroup!.Name);
                Assert.Contains(NameParts(), text => text.Text == " · 使用中");
                Assert.Contains(NameParts(), text => text.Text == "***" && Equals(ToolTip.GetTip(text), "***"));
                PrivacyDisplay.Current.HideUserName = false;
                Dispatcher.UIThread.RunJobs();
                Assert.Contains(NameParts(), text => text.Text == Environment.UserName && Equals(ToolTip.GetTip(text), Environment.UserName));
            }
            finally
            {
                PrivacyDisplay.Current.HideUserName = false;
                HeadlessWindowHost.Close(window);
            }
        }
        finally { profile.Delete(true); }
    }

    [AvaloniaFact]
    public void PastingCopiedMaskIntoEmptyDestinationCannotProceedToDeletion()
    {
        var dialog = new DeleteInstanceDialog();
        try
        {
            dialog.Show();
            PrivacyDisplay.Current.HideUserName = true;
            Dispatcher.UIThread.RunJobs();
            var target = dialog.FindControl<PrivateTextBox>("TargetBox")!;
            Assert.True(string.IsNullOrEmpty(target.RawText));
            target.Text = PrivacyDisplay.Current.Format(LocalPath);
            var next = dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "下一步"));
            next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(dialog.FindControl<TextBlock>("StepOneError")!.IsVisible);
            Assert.False(dialog.FindControl<StackPanel>("StepTwoPanel")!.IsVisible);
        }
        finally
        {
            PrivacyDisplay.Current.HideUserName = false;
            HeadlessWindowHost.Close(dialog);
        }
    }

    [AvaloniaFact]
    public void EditingMaskedPathKeepsTheOriginalDirectoryAndCopiesOnlyTheDisplayValue()
    {
        var editor = new PrivateTextBox { RawText = LocalPath };
        var window = HeadlessWindowHost.Show(editor);
        try
        {
            PrivacyDisplay.Current.HideUserName = true;
            Dispatcher.UIThread.RunJobs();
            editor.SelectAll();
            Assert.Contains("***", editor.SelectedText);
            Assert.Equal(editor.Text, editor.SelectedText);
            Assert.Equal(LocalPath, editor.RawText);
            editor.Text += "2";
            Assert.Equal(LocalPath + "2", editor.RawText);
            PrivacyDisplay.Current.HideUserName = false;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(LocalPath + "2", editor.Text);
        }
        finally
        {
            PrivacyDisplay.Current.HideUserName = false;
            HeadlessWindowHost.Close(window);
        }
    }
}
