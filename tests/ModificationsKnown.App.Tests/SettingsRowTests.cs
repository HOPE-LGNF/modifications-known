using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ModificationsKnown.App.Presentation;
using ModificationsKnown.App.Services;
using ModificationsKnown.App.ViewModels;
using ModificationsKnown.App.Views;
using ModificationsKnown.Infrastructure.Windows;

namespace ModificationsKnown.App.Tests;

public class SettingsRowTests
{
    [AvaloniaTheory]
    [InlineData(PhysicalKey.Enter, true)]
    [InlineData(PhysicalKey.Escape, true)]
    [InlineData(PhysicalKey.Space, false)]
    public void DisableWarningHighlightsKeepingProtectionAndOnlyTurnsOffOnExplicitChoice(PhysicalKey key, bool expected)
    {
        var settings = new FakeAppSettingsService();
        var shell = new FakeAppShell(settings);
        using var monitor = new GameProcessMonitor(shell.Game);
        var owner = HeadlessWindowHost.Show(new Border());
        try
        {
            var dialogs = new UserDialogService(() => owner, null!);
            var model = new SettingsViewModel(shell, settings, null!, null!, new FakeFilePickerService(), new FakeAppLogger(),
                new NxmProtocolRegistrar(), dialogs, null!, null!, monitor);
            model.ConfirmBeforeDelete = false;
            Dispatcher.UIThread.RunJobs();
            var dialog = Assert.Single(owner.OwnedWindows.OfType<ConfirmDialog>());
            var keep = dialog.FindControl<Button>("CancelButton")!;
            var disable = dialog.FindControl<Button>("ConfirmButton")!;
            Assert.Equal("保持开启", keep.Content);
            Assert.Equal("仍然关闭", disable.Content);
            Assert.Contains("Primary", keep.Classes);
            Assert.DoesNotContain("Primary", disable.Classes);
            Assert.Same(keep, dialog.FocusManager!.GetFocusedElement());
            if (!expected) Assert.True(disable.Focus());
            dialog.KeyPressQwerty(key, RawInputModifiers.None);
            if (dialog.IsVisible) dialog.KeyReleaseQwerty(key, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.False(dialog.IsVisible);
            Assert.Equal(expected, model.ConfirmBeforeDelete);
            Assert.Equal(!expected, model.HasUnsavedChanges);
            Assert.True(settings.Current.ConfirmBeforeDelete);
            Assert.Equal(0, settings.SaveCount);
        }
        finally { HeadlessWindowHost.Close(owner); }
    }

    [AvaloniaFact]
    public async Task WholeRowAndKeyboardChangeDraftWithAccessibleTextAndKeepTheDeletionWarning()
    {
        var settings = new FakeAppSettingsService();
        var shell = new FakeAppShell(settings);
        var dialogs = new SavePageDialogs { Confirm = false };
        using var monitor = new GameProcessMonitor(shell.Game);
        var model = new SettingsViewModel(shell, settings, null!, null!, new FakeFilePickerService(), new FakeAppLogger(),
            new NxmProtocolRegistrar(), dialogs, null!, null!, monitor);
        var view = new SettingsView { DataContext = model };
        var window = HeadlessWindowHost.Show(view, 1180, 650);
        try
        {
            var toggles = view.GetVisualDescendants().OfType<ToggleSwitch>().ToArray();
            Assert.Equal(5, toggles.Length);
            foreach (var toggle in toggles)
            {
                Assert.Equal(toggle.Content, AutomationProperties.GetName(toggle));
                Assert.Equal(toggle.Tag, AutomationProperties.GetHelpText(toggle));
                Assert.Null(toggle.OnContent);
                Assert.Null(toggle.OffContent);
                var elements = toggle.GetVisualDescendants().OfType<TextBlock>();
                var title = Assert.Single(elements, item => item.Text == (string)toggle.Content!);
                var description = Assert.Single(elements, item => item.Text == (string)toggle.Tag!);
                Assert.True(description.Bounds.Top >= title.Bounds.Bottom);
                Assert.True(toggle.Bounds.Width > 500);
            }
            void Click(Control control, double left)
            {
                var at = control.TranslatePoint(new Point(left, control.Bounds.Height / 2), window)!.Value;
                window.MouseDown(at, MouseButton.Left);
                window.MouseUp(at, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
            }
            model.RequestFocus("nxm");
            Dispatcher.UIThread.RunJobs();
            Click(view.FindControl<Button>("NavNexus")!, 30);
            var adult = view.FindControl<ToggleSwitch>("IncludeAdultModsSwitch")!;
            Click(adult, 48);
            Assert.True(model.IncludeAdultMods);
            Assert.False(settings.Current.IncludeAdultMods);
            Assert.True(adult.Focus());
            window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.False(model.IncludeAdultMods);
            var number = view.FindControl<NumericUpDown>("ModsPerPage")!;
            var buttons = number.GetVisualDescendants().OfType<RepeatButton>().ToArray();
            var up = Assert.Single(buttons, b => b.Name == "PART_IncreaseButton");
            var down = Assert.Single(buttons, b => b.Name == "PART_DecreaseButton");
            Assert.True(up.TranslatePoint(default, number)!.Value.Y < down.TranslatePoint(default, number)!.Value.Y);
            Click(up, 14);
            Assert.Equal(25, model.PageSize);
            Click(down, 14);
            Assert.Equal(24, model.PageSize);
            Click(view.FindControl<Button>("NavBehavior")!, 26);
            var warning = view.FindControl<ToggleSwitch>("ConfirmBeforeDeleteSwitch")!;
            Click(warning, 10);
            Assert.Contains("误删", dialogs.Message);
            Assert.True(model.ConfirmBeforeDelete);
            Assert.True(warning.IsChecked);
            Click(view.FindControl<ToggleSwitch>("AnonymizeConsoleSwitch")!, 25);
            Assert.True(PrivacyDisplay.Current.AnonymizeConsole);
            Assert.False(model.HideUserName);
            await model.SaveCommand.ExecuteAsync(null);
            Assert.True(settings.Current.AnonymizeConsole);
            Assert.Equal(1, settings.SaveCount);
            Assert.Equal(0, shell.GameRefreshCount);
        }
        finally
        {
            PrivacyDisplay.Current.AnonymizeConsole = false;
            HeadlessWindowHost.Close(window);
        }
    }
}
