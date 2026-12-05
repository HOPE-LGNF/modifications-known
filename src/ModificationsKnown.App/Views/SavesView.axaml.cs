using Avalonia;
using Avalonia.Controls;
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

    private void ScrollToCurrent() => InstancesScroll.Offset = default;
}
