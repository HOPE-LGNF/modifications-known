using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ModificationsKnown.App.ViewModels;

namespace ModificationsKnown.App.Views;

public partial class MainWindow : Window
{
    private ShellViewModel? _shell;
    private bool _tabsPressed;
    private bool _tabsCaptured;
    private Point _tabsStart;
    private double _tabsStartOffset;
    private DateTime _lastDragOverUtc;

    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => BindShell(DataContext as ShellViewModel);
        Closed += (_, _) => BindShell(null);
        PageHost.PagePresented += page => _ = _shell?.ActivatePresentedPageAsync(page);

        try
        {
            using var stream = AssetLoader.Open(
                new Uri("avares://ModificationsKnown.App/Assets/ModificationsKnown-64.png"));
            Icon = new WindowIcon(stream);
        }
        catch
        {
            // The embedded icon is best effort; the exe icon still applies.
        }

        AddHandler(DragDrop.DragEnterEvent, OnDragOver);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDrop);

        TitleTabsScroll.AddHandler(PointerPressedEvent, OnTabsPointerPressed, RoutingStrategies.Tunnel, true);
        TitleTabsScroll.AddHandler(PointerMovedEvent, OnTabsPointerMoved, RoutingStrategies.Tunnel, true);
        TitleTabsScroll.AddHandler(PointerReleasedEvent, OnTabsPointerReleased, RoutingStrategies.Tunnel, true);
    }

    private void BindShell(ShellViewModel? shell)
    {
        if (_shell is not null) _shell.PropertyChanged -= OnShellPropertyChanged;
        PageHost.Reset();
        _shell = shell;
        if (_shell is null) return;
        _shell.PropertyChanged += OnShellPropertyChanged;
        if (_shell.CurrentPage is { } page) PageHost.ShowPage(page);
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ShellViewModel.CurrentPage) && _shell?.CurrentPage is { } page)
            PageHost.ShowPage(page);
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.ClickCount == 1)
            BeginMoveDrag(e);
    }

    private void OnTitleBarDoubleTapped(object? sender, TappedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnMinimizeClick(object? sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object? sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty)
        {
            var maximized = WindowState == WindowState.Maximized;
            if (MaximizeIcon is not null) MaximizeIcon.IsVisible = !maximized;
            if (RestoreIcon is not null) RestoreIcon.IsVisible = maximized;
        }
    }

    private bool TabsOverflow => TitleTabsScroll.Extent.Width > TitleTabsScroll.Viewport.Width + 1;

    private void OnTabsPointerWheel(object? sender, PointerWheelEventArgs e)
    {
        if (!TabsOverflow) return;

        var max = Math.Max(0, TitleTabsScroll.Extent.Width - TitleTabsScroll.Viewport.Width);
        var offset = Math.Clamp(TitleTabsScroll.Offset.X - e.Delta.Y * 70, 0, max);
        TitleTabsScroll.Offset = new Vector(offset, 0);
        e.Handled = true;
    }

    private void OnTabsPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(TitleTabsScroll).Properties.IsLeftButtonPressed) return;
        _tabsPressed = true;
        _tabsCaptured = false;
        _tabsStart = e.GetPosition(TitleTabsScroll);
        _tabsStartOffset = TitleTabsScroll.Offset.X;
    }

    private void OnTabsPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_tabsPressed || !TabsOverflow) return;

        var x = e.GetPosition(TitleTabsScroll).X;
        if (!_tabsCaptured && Math.Abs(x - _tabsStart.X) < 8) return;

        if (!_tabsCaptured)
        {
            _tabsCaptured = true;
            e.Pointer.Capture(TitleTabsScroll);
        }

        var max = Math.Max(0, TitleTabsScroll.Extent.Width - TitleTabsScroll.Viewport.Width);
        var offset = Math.Clamp(_tabsStartOffset - (x - _tabsStart.X), 0, max);
        TitleTabsScroll.Offset = new Vector(offset, 0);
        e.Handled = true;
    }

    private void OnTabsPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer.Captured == TitleTabsScroll)
            e.Pointer.Capture(null);

        _tabsPressed = false;
        _tabsCaptured = false;
    }

    private static List<string> GetArchivePaths(DragEventArgs e) =>
        (e.DataTransfer.TryGetFiles() ?? [])
        .Select(item => item.TryGetLocalPath())
        .OfType<string>()
        .Where(path => ShellViewModel.ArchiveExtensions.Contains(
            Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
        .ToList();

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        _lastDragOverUtc = DateTime.UtcNow;
        e.DragEffects = GetArchivePaths(e).Count > 0 ? DragDropEffects.Copy : DragDropEffects.None;
        DropOverlay.IsVisible = e.DragEffects != DragDropEffects.None;
    }

    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        // DragLeave bubbles from child controls too. Only hide if no fresh
        // DragOver arrived after a short grace period, which stops the overlay
        // from flickering while the pointer crosses the card.
        var stamp = _lastDragOverUtc;
        DispatcherTimer.RunOnce(
            () =>
            {
                if (stamp == _lastDragOverUtc) DropOverlay.IsVisible = false;
            },
            TimeSpan.FromMilliseconds(160));
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        DropOverlay.IsVisible = false;
        var paths = GetArchivePaths(e);
        if (paths.Count > 0 && DataContext is ShellViewModel shell)
            await shell.InstallDroppedArchivesAsync(paths);
    }
}