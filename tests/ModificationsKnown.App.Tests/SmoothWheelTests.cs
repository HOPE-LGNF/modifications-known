using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ModificationsKnown.App.Views;
using Xunit.Abstractions;

namespace ModificationsKnown.App.Tests;

public sealed class SmoothWheelTests(ITestOutputHelper output)
{
    private static readonly Point Pointer = new(40, 40);
    private static ScrollViewer Page() => new() { Content = new Border { Background = Brushes.Transparent, Height = 2400 } };

    private static List<double> TrackOffsets(ScrollViewer scroll)
    {
        var samples = new List<double>();
        scroll.PropertyChanged += (_, e) =>
        {
            if (e.Property == ScrollViewer.OffsetProperty) samples.Add(scroll.Offset.Y);
        };
        return samples;
    }

    private static Point Center(Control control, TopLevel root) => control.TranslatePoint(
        new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), root)!.Value;

    [AvaloniaFact]
    public async Task ReverseStartsAtVisiblePositionAndFineInputCancelsPendingTravel()
    {
        var scroll = Page();
        var window = HeadlessWindowHost.Show(scroll);
        try
        {
            scroll.Offset = new Vector(0, 300);
            var samples = TrackOffsets(scroll);
            window.MouseWheel(Pointer, new Vector(0, -3));
            window.MouseWheel(Pointer, new Vector(0, 1));
            // Headless pumps render frames before delivering the next input event.
            var pivot = samples.Max();
            Assert.True(scroll.Offset.Y < pivot);
            await Task.Delay(300);
            Assert.Equal(pivot - 50, scroll.Offset.Y, 5);
            window.MouseWheel(Pointer, new Vector(0, -2));
            window.MouseWheel(Pointer, new Vector(0, -0.25));
            var start = samples[^2];
            Assert.Equal(start + 12.5, scroll.Offset.Y, 5);
            await Task.Delay(300);
            Assert.Equal(start + 12.5, scroll.Offset.Y, 5);
            output.WriteLine($"Reversed at {pivot} to {pivot - 50}, fine input {start} to {scroll.Offset.Y}");
        }
        finally { HeadlessWindowHost.Close(window); }
    }

    [AvaloniaFact]
    public async Task NestedViewChainsOnlyAtTheEdgeAndDoesNotKeepOverscroll()
    {
        var inner = Page();
        inner.Height = 250;
        var outer = new ScrollViewer { Content = new StackPanel { Children = { inner, new Border { Height = 1500 } } } };
        var window = HeadlessWindowHost.Show(outer);
        try
        {
            var end = inner.ScrollBarMaximum.Y;
            inner.Offset = new Vector(0, end - 20);
            window.MouseWheel(Pointer, new Vector(0, -4));
            await Task.Delay(300);
            Assert.Equal(end, inner.Offset.Y);
            Assert.Equal(0, outer.Offset.Y);
            window.MouseWheel(Pointer, new Vector(0, -1));
            await Task.Delay(300);
            Assert.Equal(50, outer.Offset.Y);
            window.MouseWheel(Pointer, new Vector(0, 1));
            await Task.Delay(300);
            Assert.Equal(end - 50, inner.Offset.Y);
            Assert.Equal(50, outer.Offset.Y);
        }
        finally { HeadlessWindowHost.Close(window); }
    }

    [AvaloniaFact]
    public async Task DraggingTheRealScrollBarAndExplicitOffsetsTakeOver()
    {
        var scroll = Page();
        scroll.AllowAutoHide = false;
        var window = HeadlessWindowHost.Show(scroll);
        try
        {
            var bar = scroll.GetVisualDescendants().OfType<ScrollBar>().Single(b => b.Orientation == Orientation.Vertical);
            var thumb = bar.GetVisualDescendants().OfType<Thumb>().Single();
            window.MouseWheel(Pointer, new Vector(0, -3));
            var point = Center(thumb, window);
            window.MouseDown(point, MouseButton.Left);
            var to = point + new Vector(0, 120);
            window.MouseMove(to, RawInputModifiers.LeftMouseButton);
            window.MouseUp(to, MouseButton.Left);
            var dragged = scroll.Offset.Y;
            Assert.True(dragged > 150);
            await Task.Delay(300);
            Assert.Equal(dragged, scroll.Offset.Y);
            window.MouseWheel(Pointer, new Vector(0, -1));
            scroll.Offset = new Vector(0, 87);
            await Task.Delay(300);
            Assert.Equal(87, scroll.Offset.Y);
            output.WriteLine($"Dragged to {dragged}, programmatic position {scroll.Offset.Y}");
        }
        finally { HeadlessWindowHost.Close(window); }
    }

    [AvaloniaFact]
    public void NumericEditorAndMenuPopupReceiveNativeWheelInput()
    {
        var number = new NumericUpDown { Value = 4, Height = 60 };
        var menuContent = Page();
        menuContent.Width = 220;
        menuContent.Height = 160;
        var menu = new MenuFlyout { Items = { new MenuItem { Header = menuContent } } };
        var button = new Button { Content = "Open", Flyout = menu };
        var page = new ScrollViewer { Content = new StackPanel { Children = { number, button, new Border { Height = 1500 } } } };
        var window = HeadlessWindowHost.Show(page);
        try
        {
            var field = number.GetVisualDescendants().OfType<TextBox>().Single();
            Assert.True(field.Focus());
            window.MouseWheel(Center(field, window), new Vector(0, -1));
            Assert.Equal(3m, number.Value);
            Assert.Equal(0, page.Offset.Y);
            menu.ShowAt(button);
            Dispatcher.UIThread.RunJobs();
            var root = TopLevel.GetTopLevel(menuContent)!;
            root.MouseWheel(Center(menuContent, root), new Vector(0, -1));
            Assert.Equal(50, menuContent.Offset.Y);
            Assert.Equal(0, page.Offset.Y);
            menu.Hide();
        }
        finally { HeadlessWindowHost.Close(window); }
    }

    [AvaloniaFact]
    public async Task SettingsLinkKeepsFocusAndPositionWhenClickedDuringScroll()
    {
        var settings = new SettingsView();
        var window = HeadlessWindowHost.Show(settings);
        try
        {
            var scroll = settings.FindControl<ScrollViewer>("SettingsScroll")!;
            var link = settings.FindControl<Button>("NavNexus")!;
            var section = settings.FindControl<Border>("NexusSection")!;
            // Route the click before Headless can pump the remaining animation frames.
            window.AddHandler(InputElement.PointerWheelChangedEvent, (_, _) =>
            {
                Assert.InRange(scroll.Offset.Y, 0.01, 49.99);
                link.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }, RoutingStrategies.Tunnel, handledEventsToo: true);
            window.MouseWheel(scroll.TranslatePoint(Pointer, window)!.Value, new Vector(0, -1));
            Dispatcher.UIThread.RunJobs();
            var destination = scroll.Offset.Y;
            Assert.Equal(Math.Min(section.Bounds.Y, scroll.ScrollBarMaximum.Y), destination);
            await Task.Delay(300);
            Assert.Equal(destination, scroll.Offset.Y);
            Assert.True(section.IsFocused);
            Assert.Contains("active", link.Classes);
            output.WriteLine($"Settings section {section.Name} stays at {destination}, focused {section.IsFocused}");
        }
        finally { HeadlessWindowHost.Close(window); }
    }

    [AvaloniaFact]
    public async Task DiscoveryResultsAnimateWithoutChangingSelection()
    {
        var view = new DiscoverView();
        var list = view.FindControl<ListBox>("ModList")!;
        list.ItemsSource = Enumerable.Range(1, 40).Select(i => new { Name = $"Mod {i}", Author = "Test" }).ToArray();
        var window = HeadlessWindowHost.Show(view, 1200, 680);
        try
        {
            var scroll = list.GetVisualDescendants().OfType<ScrollViewer>().First();
            var samples = TrackOffsets(scroll);
            window.MouseWheel(Center(list, window), new Vector(0, -1));
            await Task.Delay(300);
            Assert.True(samples.Count > 1, $"List positions: {string.Join(", ", samples)}");
            Assert.InRange(samples[0], 0.01, scroll.Offset.Y - 0.01);
            Assert.Equal(-1, list.SelectedIndex);
        }
        finally { HeadlessWindowHost.Close(window); }
    }

    [AvaloniaFact]
    public async Task WheelMovesOverSeveralFramesAndAccumulatesNativeDistance()
    {
        var scroll = Page();
        var host = new TabPageHost { EnableAnimations = false, Children = { scroll } };
        var window = HeadlessWindowHost.Show(host);
        try
        {
            window.MouseWheel(Pointer, new Vector(0, -1));
            var step = scroll.Offset.Y;
            Assert.True(step > 0);
            scroll.ScrollToHome();
            host.EnableAnimations = true;
            Dispatcher.UIThread.RunJobs();
            var samples = TrackOffsets(scroll);
            window.MouseWheel(Pointer, new Vector(0, -1));
            var initial = samples[0];
            window.MouseWheel(Pointer, new Vector(0, -2));
            await Task.Delay(300);
            output.WriteLine($"Native step {step}, first {initial}, offsets {string.Join(", ", samples.Select(y => y.ToString("F2")))}");
            Assert.InRange(initial, 0.01, step - 0.01);
            Assert.True(samples.Count > 3);
            Assert.Equal(samples.Order(), samples);
            Assert.Equal(step * 3, scroll.Offset.Y);
        }
        finally { HeadlessWindowHost.Close(window); }
    }
}
