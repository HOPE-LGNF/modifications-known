using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ModificationsKnown.App.Services;
using ModificationsKnown.App.ViewModels;
using ModificationsKnown.App.Views;
using ModificationsKnown.Core.Games;
using ModificationsKnown.Infrastructure.Windows;

namespace ModificationsKnown.App.Tests;

public sealed class SettingsNavigationTests
{
    [AvaloniaFact]
    public void LinksStayInPlaceAndFocusTheRequestedSectionEvenWhenOffsetsCoincide()
    {
        using var page = new SettingsPage();
        var nav = page.View.FindControl<StackPanel>("SectionNav")!;
        var behavior = page.View.FindControl<Border>("BehaviorSection")!;
        page.Window.Height = page.Scroll.Extent.Height - behavior.Bounds.Y + 80;
        Dispatcher.UIThread.RunJobs();
        Assert.True(behavior.Bounds.Y > page.Scroll.ScrollBarMaximum.Y);
        var origin = nav.TranslatePoint(default, page.Window);
        page.AssertActive("Versions");
        foreach (var name in new[] { "Nexus", "Versions", "Nxm", "SaveCards", "Behavior", "Updates", "Behavior" })
        {
            var section = page.View.FindControl<Border>(name + "Section")!;
            page.Click(page.View.FindControl<Button>("Nav" + name)!);
            Assert.Equal(origin, nav.TranslatePoint(default, page.Window));
            Assert.True(section.IsFocused);
            var top = section.TranslatePoint(default, page.Scroll)!.Value.Y;
            Assert.InRange(top, -1, page.Scroll.Viewport.Height - 1);
            if (top > 1) Assert.Equal(page.Scroll.ScrollBarMaximum.Y, page.Scroll.Offset.Y, 1);
            page.AssertActive(name);
        }

        var offset = page.Scroll.Offset;
        page.Click(page.View.FindControl<ToggleSwitch>("PreventMultipleInstancesSwitch")!);
        Assert.True(page.Model.HasUnsavedChanges);
        Assert.Equal(offset, page.Scroll.Offset);
        page.AssertActive("Behavior");
        page.Scroll.ScrollToEnd();
        Dispatcher.UIThread.RunJobs();
        page.AssertActive("Updates");
    }

    [AvaloniaFact]
    public void ManualScrollingFollowsTheSectionNearTheTopAndSelectsUpdatesAtTheEnd()
    {
        using var page = new SettingsPage();
        var nexus = page.View.FindControl<Border>("NexusSection")!;
        var top = nexus.TranslatePoint(default, page.Scroll)!.Value.Y;
        page.Scroll.Offset = new Vector(0, top - 40);
        Dispatcher.UIThread.RunJobs();
        page.AssertActive("Versions");
        page.Scroll.Offset = new Vector(0, top - 24);
        Dispatcher.UIThread.RunJobs();
        page.AssertActive("Nexus");
        page.Scroll.ScrollToEnd();
        Dispatcher.UIThread.RunJobs();
        page.AssertActive("Updates");
    }

    [AvaloniaFact]
    public void NarrowPageReclaimsTheNavigationColumnAndKeepsEditorsUsable()
    {
        using var page = new SettingsPage();
        var nav = page.View.FindControl<StackPanel>("SectionNav")!;
        page.Window.Width = 972;
        Dispatcher.UIThread.RunJobs();
        Assert.False(nav.IsEffectivelyVisible);
        Assert.InRange(page.Scroll.Bounds.X, 0, 1);
        page.Model.RequestFocus("save-cards");
        Dispatcher.UIThread.RunJobs();
        var picker = page.View.FindControl<ComboBox>("SaveArtworkPicker")!;
        page.Click(picker);
        Assert.True(picker.IsDropDownOpen);
        picker.IsDropDownOpen = false;
        page.Window.Width = 1100;
        Dispatcher.UIThread.RunJobs();
        Assert.True(nav.IsEffectivelyVisible);
        page.AssertActive("SaveCards");
    }

    [AvaloniaFact]
    public void FollowingLinksKeepsTheAliasDraftUntilEscapeOrEnter()
    {
        using var page = new SettingsPage();
        var alias = page.View.GetVisualDescendants().OfType<TextBox>().Single(box => box.DataContext is GameVersionRow);
        var original = alias.Text;
        page.Click(alias);
        page.Window.KeyTextInput("x");
        var draft = alias.Text;
        Assert.NotEqual(original, draft);
        page.Click(page.View.FindControl<Button>("NavUpdates")!);
        page.Click(page.View.FindControl<Button>("NavVersions")!);
        Assert.Equal(draft, alias.Text);
        page.Click(alias);
        page.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        page.Window.KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Assert.Equal(original, alias.Text);
        alias.SelectAll();
        page.Window.KeyTextInput("New alias");
        page.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        page.Window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("New alias", Assert.Single(page.Model.GameVersions).Installation.Alias);
    }

    [AvaloniaFact]
    public void ResetReturnsFocusToTheDomainWithoutMovingTheReader()
    {
        using var page = new SettingsPage();
        page.Click(page.View.FindControl<Button>("NavNexus")!);
        var input = page.View.FindControl<TextBox>("NexusDomainInput")!;
        page.Click(input);
        page.Window.KeyTextInput("x");
        Dispatcher.UIThread.RunJobs();
        Assert.True(page.Model.HasUnsavedChanges);
        var offset = page.Scroll.Offset;
        page.Click(page.View.FindControl<Button>("ResetDomainButton")!);
        Assert.True(input.IsFocused);
        Assert.Equal("scavprototype", input.Text);
        Assert.Equal(offset, page.Scroll.Offset);
        page.AssertActive("Nexus");
    }

    [AvaloniaFact]
    public void DirectRequestsRevealTheRequestedSectionOrCurrentVersionWithoutStealingFocus()
    {
        using var page = new SettingsPage();
        var input = page.View.FindControl<TextBox>("NexusDomainInput")!;
        Assert.True(input.Focus());
        foreach (var (request, name) in new[] { ("nxm", "Nxm"), ("save-cards", "SaveCards"), ("bepinex", "Versions") })
        {
            page.Model.RequestFocus(request);
            Dispatcher.UIThread.RunJobs();
            page.AssertActive(name);
            Assert.True(input.IsFocused);
        }
        var more = page.View.GetVisualDescendants().OfType<Button>()
            .Single(button => button.DataContext is GameVersionRow { IsHighlighted: true } && button.IsEffectivelyVisible);
        Assert.InRange(more.TranslatePoint(default, page.Scroll)!.Value.Y, 0, page.Scroll.Viewport.Height - more.Bounds.Height);
    }

    private sealed class SettingsPage : IDisposable
    {
        private readonly GameProcessMonitor _monitor;
        public SettingsViewModel Model { get; }
        public SettingsView View { get; }
        public Window Window { get; }
        public ScrollViewer Scroll => View.FindControl<ScrollViewer>("SettingsScroll")!;

        public SettingsPage()
        {
            var shell = new FakeAppShell(new FakeAppSettingsService());
            var game = new GameInstallation(KnownGameProfiles.Full, Path.Combine(Path.GetTempPath(), "full"), null, false, false);
            shell.Game.Installations.Add(game);
            shell.Game.Selected = game;
            _monitor = new GameProcessMonitor(shell.Game);
            Model = new SettingsViewModel(shell, shell.Settings, null!, null!, new FakeFilePickerService(), new FakeAppLogger(),
                new NxmProtocolRegistrar(), null!, null!, null!, _monitor);
            View = new SettingsView { DataContext = Model };
            Window = HeadlessWindowHost.Show(View);
        }

        public void AssertActive(string name)
        {
            var nav = View.FindControl<StackPanel>("SectionNav")!;
            var active = Assert.Single(nav.Children.OfType<Button>(), button => button.Classes.Contains("active"));
            Assert.Equal("Nav" + name, active.Name);
        }

        public void Click(Control control)
        {
            var center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), Window)!.Value;
            Window.MouseDown(center, MouseButton.Left);
            Window.MouseUp(center, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }

        public void Dispose()
        {
            HeadlessWindowHost.Close(Window);
            _monitor.Dispose();
        }
    }
}
