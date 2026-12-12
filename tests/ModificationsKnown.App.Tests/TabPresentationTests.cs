using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using ModificationsKnown.Core.Nexus;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ModificationsKnown.App.Presentation;
using ModificationsKnown.App.ViewModels;
using ModificationsKnown.App.Views;
using Xunit.Abstractions;

namespace ModificationsKnown.App.Tests;

public sealed class TabPresentationTests(ITestOutputHelper output)
{
    private static ShellViewModel CreateShell(INexusModsClient? nexus = null) => new(
        new FakeAppSettingsService(), new FakeAppLogger(), null!, nexus!, null!, null!, null!,
        null!, null!, new FakeFilePickerService(), null!);

    [AvaloniaFact]
    public void TitleTabsReuseOneViewPerVisitedPage()
    {
        var shell = CreateShell();
        var window = new MainWindow { DataContext = shell };
        try
        {
            window.Show();
            var tabs = window.FindControl<ListBox>("TitleTabs")!;
            var views = new HashSet<UserControl>();
            for (var round = 0; round < 20; round++)
            {
                foreach (var key in new[] { "appearance", "settings" })
                {
                    tabs.SelectedItem = shell.NavigationItems.Single(item => item.Key == key);
                    Dispatcher.UIThread.RunJobs();
                    var view = window.GetVisualDescendants().OfType<UserControl>()
                        .Single(view => view is LauncherSkinView or SettingsView && ReferenceEquals(view.DataContext, shell.CurrentPage) && view.IsEffectivelyVisible);
                    Assert.True(view.Bounds.Height > 0);
                    views.Add(view);
                }
            }
            output.WriteLine($"40 selections: {views.Count} distinct laid-out page views");
            Assert.Equal(2, views.Count);
        }
        finally
        {
            shell.Shutdown();
            HeadlessWindowHost.Close(window);
        }
    }

    [AvaloniaFact]
    public void RapidNavigationDropsUnpresentedAndOutOfOrderSearches()
    {
        var nexus = new DelayedSearch();
        var shell = CreateShell(nexus);
        var window = new MainWindow { DataContext = shell };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var tabs = window.FindControl<ListBox>("TitleTabs")!;
            var discover = shell.NavigationItems.Single(item => item.Key == "discover");
            tabs.SelectedItem = discover;
            var page = Assert.IsType<DiscoverViewModel>(shell.CurrentPage);
            shell.NavigateTo("home");
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(nexus.Requests);

            nexus.IsPageArranged = () => window.GetVisualDescendants().OfType<DiscoverView>()
                .Any(view => view.IsArrangeValid && view.Bounds.Height > 0 && view.IsEffectivelyVisible);
            var tab = (ListBoxItem)tabs.ContainerFromItem(discover)!;
            var point = tab.TranslatePoint(new Point(tab.Bounds.Width / 2, tab.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            var first = Assert.Single(nexus.Requests);
            Assert.True(first.Arranged);
            shell.NavigateTo("installed");
            Assert.True(first.Token.IsCancellationRequested);
            tabs.SelectedItem = discover;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, nexus.Requests.Count);
            var latest = nexus.Requests[1];
            latest.Response.SetResult(new([], 1, 20, 42));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(42, page.TotalCount);
            var previousStatus = shell.StatusMessage;
            first.Response.SetException(new IOException("obsolete search"));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(previousStatus, shell.StatusMessage);
            Assert.Equal(42, page.TotalCount);
            Assert.Same(page, shell.CurrentPage);
        }
        finally
        {
            shell.Shutdown();
            HeadlessWindowHost.Close(window);
        }
    }

    [AvaloniaFact]
    public void KeyboardSwitchPreservesScrollAndHiddenPageReadsCurrentPrivacyImmediately()
    {
        var shell = CreateShell();
        var window = new MainWindow { DataContext = shell };
        try
        {
            window.Show();
            var host = window.FindControl<TabPageHost>("PageHost")!;
            host.EnableAnimations = false;
            shell.NavigateSettings("nxm");
            Dispatcher.UIThread.RunJobs();
            var settings = host.GetVisualDescendants().OfType<SettingsView>().Single();
            var scroll = settings.GetVisualDescendants().OfType<ScrollViewer>().First();
            var toggle = settings.GetVisualDescendants().OfType<ToggleSwitch>()
                .Single(s => Equals(s.Content, "界面隐藏本机用户名"));
            var home = host.GetVisualDescendants().OfType<HomeView>().Single();
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "test-game");
            var homeModel = (HomeViewModel)home.DataContext!;
            homeModel.GamePath = path;
            toggle.IsChecked = true;
            Assert.DoesNotContain(home.GetVisualDescendants().OfType<TextBlock>(), block => block.Text == path);
            Assert.Contains(home.GetVisualDescendants().OfType<TextBlock>(), block => block.Text == PrivacyDisplay.Current.Format(path));
            Assert.Equal(path, homeModel.GamePath);

            scroll.Offset = new Vector(0, 140);
            Dispatcher.UIThread.RunJobs();
            var offset = scroll.Offset;
            Assert.True(offset.Y > 0);
            var tabs = window.FindControl<ListBox>("TitleTabs")!;
            Assert.True(((ListBoxItem)tabs.ContainerFromItem(tabs.SelectedItem!)!).Focus());
            window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.None);
            Assert.Equal("appearance", shell.SelectedNavigation?.Key);
            window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("settings", shell.SelectedNavigation?.Key);
            Assert.True(tabs.IsKeyboardFocusWithin);
            Assert.Equal(offset, scroll.Offset);
            Assert.Null(host.Transitions);
            Assert.Equal(1, host.Opacity);
        }
        finally
        {
            PrivacyDisplay.Current.HideUserName = false;
            shell.Shutdown();
            HeadlessWindowHost.Close(window);
        }
    }

    [AvaloniaFact]
    public void ReactivationRestoresOffscreenFocusWithoutScrollingAndKeepsTabAndSettingsLinksWorking()
    {
        var shell = CreateShell();
        var window = new MainWindow { DataContext = shell };
        try
        {
            window.Show();
            shell.NavigateSettings("save-cards");
            Dispatcher.UIThread.RunJobs();
            var settings = window.GetVisualDescendants().OfType<SettingsView>().Single();
            var scroll = settings.GetVisualDescendants().OfType<ScrollViewer>().First();
            var artwork = settings.FindControl<ComboBox>("SaveArtworkPicker")!;
            Assert.True(scroll.Offset.Y > 0);
            Assert.True(artwork.Focus(NavigationMethod.Pointer));
            scroll.Offset = default;
            Dispatcher.UIThread.RunJobs();
            Assert.True(artwork.TranslatePoint(default, scroll)!.Value.Y > scroll.Viewport.Height);

            Reactivate(window);
            Assert.True(artwork.IsFocused);
            Assert.Equal(0, scroll.Offset.Y);

            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.True(settings.FindControl<ComboBox>("SaveCharacterPicker")!.IsFocused);
            Assert.True(scroll.Offset.Y > 0);
            scroll.Offset = default;
            shell.NavigateSettings("save-cards");
            Dispatcher.UIThread.RunJobs();
            Assert.True(scroll.Offset.Y > 0);
        }
        finally
        {
            shell.Shutdown();
            HeadlessWindowHost.Close(window);
        }
    }

    [AvaloniaFact]
    public void ReactivationKeepsTheReadingPositionAndTheClickedTextBoxReadyForInput()
    {
        var shell = CreateShell();
        var window = new MainWindow { DataContext = shell };
        try
        {
            window.Show();
            shell.NavigateTo("settings");
            Dispatcher.UIThread.RunJobs();
            var settings = window.GetVisualDescendants().OfType<SettingsView>().Single();
            var domain = settings.GetVisualDescendants().OfType<TextBox>().Single(box => box.Watermark == "scavprototype");
            var scroll = settings.GetVisualDescendants().OfType<ScrollViewer>().First();
            var point = domain.TranslatePoint(new Point(12, 12), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Assert.True(domain.IsFocused);
            window.KeyTextInput("x");
            Dispatcher.UIThread.RunJobs();
            var draft = domain.Text!;
            Assert.Contains("x", draft);
            scroll.ScrollToEnd();
            Dispatcher.UIThread.RunJobs();
            var before = scroll.Offset;
            Assert.True(domain.TranslatePoint(default, scroll)!.Value.Y < 0);

            Reactivate(window);
            Assert.Equal(before, scroll.Offset);
            Assert.True(domain.IsFocused);
            Assert.Equal(draft, domain.Text);
            window.KeyTextInput("y");
            Assert.Contains("y", domain.Text);
        }
        finally
        {
            shell.Shutdown();
            HeadlessWindowHost.Close(window);
        }
    }

    private static void Reactivate(Window window)
    {
        // Headless posts Deactivated on Hide, but needs an explicit loss of keyboard focus.
        window.Hide();
        Dispatcher.UIThread.RunJobs();
        window.FocusManager!.ClearFocus();
        Assert.Null(window.FocusManager.GetFocusedElement());
        window.Show();
        Dispatcher.UIThread.RunJobs();
        Assert.True(window.IsActive);
    }

    [AvaloniaFact]
    public async Task DiscoveryReusesEmptyResultsUntilSearchSettingsChangeOrTheUserRefreshes()
    {
        var nexus = new DelayedSearch();
        var shell = CreateShell(nexus);
        try
        {
            shell.NavigateTo("discover");
            var page = Assert.IsType<DiscoverViewModel>(shell.CurrentPage);
            async Task CompleteAsync(Task action, int expected)
            {
                Assert.Equal(expected, nexus.Requests.Count);
                nexus.Requests[^1].Response.TrySetResult(new([], 1, 24, 0));
                await action;
            }
            await CompleteAsync(page.OnActivatedAsync(), 1);
            shell.Settings.Current.PreventMultipleInstances = false;
            await shell.Settings.SaveAsync();
            await CompleteAsync(page.OnActivatedAsync(), 1);
            shell.Settings.Current.IncludeAdultMods = true;
            await CompleteAsync(page.OnActivatedAsync(), 2);
            shell.Settings.Current.NexusGameDomain = "other";
            await CompleteAsync(page.OnActivatedAsync(), 3);
            shell.Settings.Current.PageSize = 48;
            await CompleteAsync(page.OnActivatedAsync(), 4);
            await CompleteAsync(page.RefreshCommand.ExecuteAsync(null), 5);
        }
        finally { shell.Shutdown(); }
    }

    private sealed class DelayedSearch : INexusModsClient
    {
        internal record Request(CancellationToken Token, bool Arranged, TaskCompletionSource<NexusSearchResult> Response);
        public List<Request> Requests { get; } = [];
        public Func<bool> IsPageArranged { get; set; } = () => false;
        public Task<NexusSearchResult> SearchModsAsync(string domain, NexusSearchQuery query, CancellationToken token)
        {
            var request = new Request(token, IsPageArranged(), new());
            Requests.Add(request);
            return request.Response.Task; // A remote response may arrive even after cancellation.
        }
        public Task<NexusModDetails> GetModAsync(string domain, string id, CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<NexusModFile>> GetFilesAsync(string id, CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<NexusFileVersion>> GetFileVersionsAsync(string id, CancellationToken token) => throw new NotSupportedException();
        public Task<long?> GetLegacyFileIdAsync(string domain, string id, string name, string version, DateTimeOffset? time, CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<NexusDownloadLink>> GetDownloadLinksAsync(string domain, string id, CancellationToken token) => throw new NotSupportedException();
        public Task<NexusAccountStatus> GetAccountStatusAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<NexusDownloadLink>> GetNxmDownloadLinksAsync(string domain, long id, long file, string? key, long? expires, CancellationToken token) => throw new NotSupportedException();
    }

    [AvaloniaFact]
    public void OpenTextAndTooltipBindingsMaskBeforeSetterReturns()
    {
        var panel = new StackPanel();
        var sensitive = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        for (var index = 0; index < 240; index++)
        {
            var raw = Path.Combine(sensitive, "Game", $"mod-{index}");
            var block = new TextBlock { DataContext = new { Path = raw } };
            block.Bind(TextBlock.TextProperty, new PrivateTextExtension("Path").ProvideValue(null!));
            block.Bind(ToolTip.TipProperty, new PrivateTextExtension("Path").ProvideValue(null!));
            panel.Children.Add(block);
        }
        var window = HeadlessWindowHost.Show(panel);
        try
        {
            var elapsed = Stopwatch.StartNew();
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 20; i++)
            {
                PrivacyDisplay.Current.HideUserName = true;
                PrivacyDisplay.Current.HideUserName = false;
            }
            elapsed.Stop();
            allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
            output.WriteLine($"480 bindings, 20 hide/show cycles: {allocated:N0} UI-thread bytes; {elapsed.Elapsed.TotalMilliseconds:F1} ms");
            PrivacyDisplay.Current.HideUserName = true;
            foreach (var block in panel.Children.Cast<TextBlock>())
            {
                Assert.Contains("***", block.Text);
                Assert.Equal(block.Text, ToolTip.GetTip(block));
            }
        }
        finally
        {
            PrivacyDisplay.Current.HideUserName = false;
            HeadlessWindowHost.Close(window);
        }
    }
}
