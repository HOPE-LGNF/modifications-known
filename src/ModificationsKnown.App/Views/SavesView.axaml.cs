using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ModificationsKnown.App.ViewModels;

namespace ModificationsKnown.App.Views;

public partial class SavesView : UserControl
{
    private SavesViewModel? _page;

    public SavesView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => ObservePage(DataContext as SavesViewModel);
        DetachedFromVisualTree += (_, _) => ObservePage(null);
        DataContextChanged += (_, _) =>
        {
            if (this.IsAttachedToVisualTree()) ObservePage(DataContext as SavesViewModel);
        };
    }

    private void ObservePage(SavesViewModel? page)
    {
        if (_page == page) return;
        if (_page is not null) _page.SelectedInstanceChanged -= ScrollToCurrent;
        _page = page;
        if (_page is not null) _page.SelectedInstanceChanged += ScrollToCurrent;
    }

    private async void OnApplyGroupClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SaveInstanceItem item } button ||
            item.SelectedSaveGroup is not { } target || TopLevel.GetTopLevel(this) is not { } top) return;
        var focusMoved = false;
        void TrackFocus(object? _, GotFocusEventArgs args) => focusMoved |= args.Source != button && args.Source != top;
        top.AddHandler(GotFocusEvent, TrackFocus, RoutingStrategies.Bubble, handledEventsToo: true);
        try
        {
            // Button executes its command after Click. Its refresh replaces the original focus target.
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            if (item.UseSelectedSaveGroupCommand.ExecutionTask is not { } task) return;
            await task;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (focusMoved || !IsEffectivelyVisible || TopLevel.GetTopLevel(this) != top) return;
                this.GetVisualDescendants().OfType<ComboBox>().FirstOrDefault(picker => picker.DataContext is SaveInstanceItem current
                    && current.Installation == item.Installation && current.ActiveId == target.Id)?.Focus();
            }, DispatcherPriority.Loaded);
        }
        finally { top.RemoveHandler(GotFocusEvent, TrackFocus); }
    }

    private void ScrollToCurrent() => InstancesScroll.Offset = default;
}
