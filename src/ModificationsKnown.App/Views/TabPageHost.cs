using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Threading;

namespace ModificationsKnown.App.Views;

/// <summary>Owns at most one lazily created content tree for each of the shell's page models.</summary>
public sealed class TabPageHost : Panel
{
    public static readonly StyledProperty<bool> EnableAnimationsProperty =
        AvaloniaProperty.Register<TabPageHost, bool>(nameof(EnableAnimations), true);

    private readonly Dictionary<object, ContentControl> _views = new(ReferenceEqualityComparer.Instance);
    private readonly Transitions _fade = [new DoubleTransition
    {
        Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(120), Easing = new CubicEaseOut()
    }];
    private ContentControl? _current;
    private int _generation;
    private bool _awaitingLayout;

    public bool EnableAnimations
    {
        get => GetValue(EnableAnimationsProperty);
        set => SetValue(EnableAnimationsProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == EnableAnimationsProperty && !EnableAnimations)
        {
            Transitions = null;
            Opacity = 1;
        }
    }

    internal event Action<object>? PagePresented;

    internal void Reset()
    {
        _generation++;
        _awaitingLayout = false;
        Transitions = null;
        Opacity = 1;
        Children.Clear();
        _views.Clear();
        _current = null;
    }

    internal void ShowPage(object page)
    {
        if (ReferenceEquals(_current?.Content, page)) return;
        bool animate = _current is not null && EnableAnimations && SystemAllowsAnimations();
        if (_current is not null) _current.IsVisible = false;
        if (!_views.TryGetValue(page, out var view))
        {
            view = new ContentControl { Content = page };
            _views.Add(page, view);
            Children.Add(view);
        }
        view.IsVisible = true;
        _current = view;
        _generation++;
        _awaitingLayout = true;
        InvalidateArrange();

        Transitions = null; // Interrupt the previous fade before its next tick.
        Opacity = animate ? 0.80 : 1;
        if (animate)
        {
            Transitions = _fade;
            Opacity = 1;
        }
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var size = base.ArrangeOverride(finalSize);
        if (_awaitingLayout && _current?.Content is { } page)
        {
            _awaitingLayout = false;
            var generation = _generation;
            Dispatcher.UIThread.Post(() =>
            {
                if (generation == _generation && IsEffectivelyVisible && VisualRoot is not null)
                    PagePresented?.Invoke(page);
            }, DispatcherPriority.Background);
        }
        return size;
    }

    // SPI_GETCLIENTAREAANIMATION reflects the Windows accessibility animation preference.
    internal static bool SystemAllowsAnimations() => !OperatingSystem.IsWindows()
        || (SystemParametersInfo(0x1042, 0, out var enabled, 0) && enabled != 0);

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    private static extern bool SystemParametersInfo(uint action, uint parameter, out int value, uint flags);
}
