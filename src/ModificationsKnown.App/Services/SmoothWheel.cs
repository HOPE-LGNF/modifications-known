using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using ModificationsKnown.App.Views;

namespace ModificationsKnown.App.Services;

internal sealed class SmoothWheel(ScrollViewer viewer, Window window)
{
    private static readonly AttachedProperty<SmoothWheel?> MotionProperty =
        AvaloniaProperty.RegisterAttached<SmoothWheel, ScrollViewer, SmoothWheel?>("Motion");
    private const double DurationMs = 150;
    private long _start;
    private double _from;
    private double _target = viewer.Offset.Y;
    private Vector _last;

    public static void Install()
    {
        InputElement.PointerWheelChangedEvent.AddClassHandler<Window>(Wheel, RoutingStrategies.Tunnel);
        InputElement.PointerPressedEvent.AddClassHandler<ScrollViewer>((scroll, _) => Stop(scroll), RoutingStrategies.Tunnel, true);
        InputElement.KeyDownEvent.AddClassHandler<ScrollViewer>((scroll, _) => Stop(scroll), RoutingStrategies.Tunnel, true);
    }

    public static void Stop(ScrollViewer scroll)
    {
        if (scroll.GetValue(MotionProperty) != null) scroll.ClearValue(MotionProperty);
    }

    private static void Wheel(Window window, PointerWheelEventArgs e)
    {
        if (e.Source is not Visual source || source.FindAncestorOfType<IPopupHost>() != null) return;
        var delta = e.Delta.Y;
        var discrete = e.Pointer.Type == PointerType.Mouse && e.KeyModifiers == KeyModifiers.None &&
            e.Delta.X == 0 && delta != 0 && double.IsInteger(delta);

        foreach (var ancestor in source.GetSelfAndVisualAncestors())
        {
            if (ancestor is NumericUpDown or ButtonSpinner or ComboBox or ScrollBar or TextBox) return;
            if (ancestor is not ScrollContentPresenter presenter ||
                presenter.TemplatedParent is not ScrollViewer scroll || scroll.ScrollBarMaximum.Y <= 0) continue;

            if (!discrete || !presenter.CanVerticallyScroll || presenter.VerticalSnapPointsType != SnapPointsType.None ||
                presenter.Child is ILogicalScrollable { IsLogicalScrollEnabled: true })
            {
                Stop(scroll);
                return;
            }

            var y = scroll.Offset.Y;
            if (delta > 0 ? y <= 0 : y >= scroll.ScrollBarMaximum.Y)
            {
                Stop(scroll);
                if (!presenter.IsScrollChainingEnabled) return;
                continue;
            }

            var distance = -delta * WheelStep(scroll);
            e.Handled = true;
            if (distance == 0 || !TabPageHost.SystemAllowsAnimations() ||
                scroll.FindAncestorOfType<TabPageHost>()?.EnableAnimations == false)
            {
                Stop(scroll);
                scroll.SetCurrentValue(ScrollViewer.OffsetProperty, scroll.Offset.WithY(y + distance));
                return;
            }

            var motion = scroll.GetValue(MotionProperty);
            if (motion == null || motion._last != scroll.Offset)
            {
                motion = new SmoothWheel(scroll, window);
                scroll.SetValue(MotionProperty, motion);
                window.RequestAnimationFrame(motion.Frame);
            }
            motion.Scroll(distance);
            return;
        }
    }

    private void Scroll(double distance)
    {
        var y = viewer.Offset.Y;
        // Keep untravelled distance only when the next notch continues in the same direction.
        var origin = (_target - y) * distance > 0 ? _target : y;
        var target = Math.Clamp(origin + distance, 0, viewer.ScrollBarMaximum.Y);
        if (target == _target) return; // Repeated notches at the edge must not prolong the animation.
        _target = target;
        _start = Stopwatch.GetTimestamp();
        // Give immediate feedback without jumping through a backlog of notches.
        _from = y + Math.Clamp((_target - y) * 0.1, -5, 5);
        Move(_from);
    }

    private void Frame(TimeSpan time)
    {
        if (viewer.GetValue(MotionProperty) != this) return;
        // Layout, focus navigation and programmatic scrolling own their new position.
        if (viewer.Offset != _last || !viewer.IsEffectivelyVisible || TopLevel.GetTopLevel(viewer) != window)
        {
            Stop(viewer);
            return;
        }
        var remaining = Math.Max(0, 1 - Stopwatch.GetElapsedTime(_start).TotalMilliseconds / DurationMs);
        Move(_target + (_from - _target) * remaining * remaining * remaining);
        if (remaining == 0) Stop(viewer);
        else window.RequestAnimationFrame(Frame);
    }

    private void Move(double y)
    {
        _last = viewer.Offset.WithY(y);
        viewer.SetCurrentValue(ScrollViewer.OffsetProperty, _last);
    }

    private static double WheelStep(ScrollViewer scroll)
    {
        // Avalonia 11.3 scrolls 50 DIPs per notch. Windows delivers raw notches,
        // so scale that default for a custom line count or a full-page preference.
        const double defaultStep = 50;
        if (!OperatingSystem.IsWindows() || !SystemParametersInfo(0x0068, 0, out var lines, 0))
            return defaultStep;
        return lines == uint.MaxValue ? scroll.Viewport.Height : defaultStep * lines / 3;
    }

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    private static extern bool SystemParametersInfo(uint action, uint parameter, out uint value, uint flags);
}
