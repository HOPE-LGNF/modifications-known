using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ModificationsKnown.App.Presentation;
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
    public void TogetherFileListMasksPlayerDirectoriesOnlyInKnownSaveLayouts()
    {
        var files = new[] { "mp_save/NAME_Alice/save.sv", @"slot_1.mp\STEAM_123\save.sv",
            "mp_debug_save/map/NAME_Bob/save.sv", "mods/NAME_Alice/save.sv", "mp_save/NAME_notes.txt" }
            .Select(path => new { RelativePath = path }).ToArray();
        var groups = new[] { new { Name = "默认组", IsActive = true, Files = files } };
        var view = new SavesView { DataContext = new { Instances = new[] { new { Groups = groups } } } };
        var window = HeadlessWindowHost.Show(view);
        try
        {
            PrivacyDisplay.Current.HideUserName = true;
            Dispatcher.UIThread.RunJobs();
            var texts = view.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
            Assert.Contains("mp_save/NAME_***/save.sv", texts);
            Assert.Contains(@"slot_1.mp\STEAM_***\save.sv", texts);
            Assert.Contains("mp_debug_save/map/NAME_***/save.sv", texts);
            Assert.Contains("mods/NAME_Alice/save.sv", texts);
            Assert.Contains("mp_save/NAME_notes.txt", texts);
            Assert.Equal("mp_save/NAME_Alice/save.sv", files[0].RelativePath);
            PrivacyDisplay.Current.HideUserName = false;
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == files[0].RelativePath);
        }
        finally
        {
            PrivacyDisplay.Current.HideUserName = false;
            HeadlessWindowHost.Close(window);
        }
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
