using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Diagnostics;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ModificationsKnown.App.Views;

namespace ModificationsKnown.App.Services;

internal sealed class WindowToolTips
{
    private const int FadeMs = 100;
    private readonly Window _window;
    private readonly DispatcherTimer _timer = new();
    private readonly List<Visual> _ancestors = [];
    private PixelPoint? _lastPoint;
    private Control? _target;
    private ToolTip? _tip;
    private bool _keyboard;
    private bool _closing;
    private long? _lastClosed;

    private static readonly AttachedProperty<WindowToolTips?> ControllerProperty =
        AvaloniaProperty.RegisterAttached<WindowToolTips, Control, WindowToolTips?>("Controller", inherits: true);

    public static void Install()
    {
        Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) =>
        {
            if (!ToolTip.GetServiceEnabled(window)) return;
            // Disable only the automatic timer. Keep native ToolTip.Tip bindings and popup ownership.
            ToolTip.SetServiceEnabled(window, false);
            window.SetValue(ControllerProperty, new WindowToolTips(window));
        });
        // A flyout's event route can end at its Popup, even when using an overlay.
        RegisterInput<Window>();
        RegisterInput<Popup>();
    }

    private static void RegisterInput<T>() where T : Control
    {
        InputElement.PointerMovedEvent.AddClassHandler<T>((root, e) =>
            root.GetValue(ControllerProperty)?.Moved(e), RoutingStrategies.Tunnel, true);
        InputElement.PointerPressedEvent.AddClassHandler<T>((root, e) =>
            root.GetValue(ControllerProperty)?.Pressed(e), RoutingStrategies.Tunnel, true);
        InputElement.PointerWheelChangedEvent.AddClassHandler<T>((root, e) =>
        {
            if (root.GetValue(ControllerProperty) is not { } owner) return;
            owner._lastPoint = owner._window.PointToScreen(e.GetPosition(owner._window));
            owner.Dismiss();
        }, RoutingStrategies.Tunnel, true);
        InputElement.GotFocusEvent.AddClassHandler<T>((root, e) =>
        {
            if (e.NavigationMethod is NavigationMethod.Tab or NavigationMethod.Directional)
                root.GetValue(ControllerProperty)?.Select(FindTarget(e.Source as Visual), keyboard: true);
        }, RoutingStrategies.Bubble, true);
        InputElement.LostFocusEvent.AddClassHandler<T>((root, _) =>
        {
            if (root.GetValue(ControllerProperty) is { _keyboard: true } owner) owner.Dismiss();
        }, RoutingStrategies.Bubble, true);
        InputElement.KeyDownEvent.AddClassHandler<T>((root, e) =>
            root.GetValue(ControllerProperty)?.KeyDown(e), RoutingStrategies.Tunnel, true);
    }

    private WindowToolTips(Window window)
    {
        _window = window;
        _timer.Tick += (_, _) =>
        {
            _timer.Stop();
            if (_closing) Close();
            else Open();
        };
        window.PointerExited += Exited;
        window.Deactivated += (_, _) => Close();
        window.Closed += (_, _) => Close();
    }

    private void Exited(object? sender, PointerEventArgs e)
    {
        _lastPoint = null;
        if (!_keyboard) Dismiss();
    }

    private void KeyDown(KeyEventArgs e)
    {
        if ((e.Key == Key.F1 || e is { Source: InfoHint, Key: Key.Enter or Key.Space }) &&
            FindTarget(e.Source as Visual) is { } target)
        {
            Select(target, keyboard: true);
            e.Handled = true;
        }
        else Dismiss();
    }

    private void Pressed(PointerPressedEventArgs e)
    {
        if (FindTarget(e.Source as Visual) is InfoHint hint)
        {
            _lastPoint = hint.PointToScreen(e.GetPosition(hint));
            Select(hint, keyboard: false);
            e.Handled = true;
        }
        else Dismiss();
    }

    private void Moved(PointerEventArgs e)
    {
        if (e.Pointer.Type == PointerType.Touch || e.Source is not Visual source ||
            TopLevel.GetTopLevel(source) is not { } root) return;
        var point = e.GetPosition(root);
        var screen = root.PointToScreen(point);
        // Scrolling can change the hit target under a stationary cursor. Only
        // an actual change of pointer position can start a new hover delay.
        if (_lastPoint == screen) return;
        _lastPoint = screen;
        if (e.Pointer.Captured != null || !_window.IsActive)
        {
            Dismiss();
            return;
        }

        // Routed pointer events skip disabled children; MK uses ShowOnDisabled
        // for explanations on buttons such as the protected save group.
        var hit = root.InputHitTest(point, enabledElementsOnly: false) as Visual;
        Select(FindTarget(hit), keyboard: false);
    }

    private static bool CanShow(Control target) => target.IsEffectivelyEnabled || ToolTip.GetShowOnDisabled(target);

    private static Control? FindTarget(Visual? hit)
    {
        for (; hit != null; hit = hit.GetVisualParent())
            if (hit is Control c && ToolTip.GetTip(c) != null && CanShow(c)) return c;
        return null;
    }

    private void Select(Control? target, bool keyboard)
    {
        if (target == null)
        {
            Dismiss();
            return;
        }
        if (target == _target && _keyboard == keyboard && !_closing)
        {
            Position();
            return;
        }

        Close();
        _target = target;
        _keyboard = keyboard;
        target.DetachedFromVisualTree += Detached;
        foreach (var ancestor in target.GetSelfAndVisualAncestors())
        {
            _ancestors.Add(ancestor);
            ancestor.PropertyChanged += Changed;
            if (ancestor is PopupRoot popupRoot) popupRoot.PointerExited += Exited;
        }

        int delay = ToolTip.GetShowDelay(target);
        if (keyboard || delay <= 0 || (_lastClosed is long at &&
            Environment.TickCount64 - at <= ToolTip.GetBetweenShowDelay(target))) Open();
        else StartTimer(delay);
    }

    private void Detached(object? sender, VisualTreeAttachmentEventArgs e) => Close();

    private void Changed(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == ScrollViewer.OffsetProperty) Dismiss();
        else if (e.Property == Visual.IsVisibleProperty && e.NewValue is false) Close();
        else if (sender == _target && _target != null)
        {
            if (e.Property == ToolTip.IsOpenProperty && e.NewValue is false ||
                e.Property == ToolTip.TipProperty && e.NewValue == null ||
                e.Property == InputElement.IsEffectivelyEnabledProperty && !CanShow(_target)) Close();
        }
    }

    private void Open()
    {
        if (_target is not { IsEffectivelyVisible: true } target || !_window.IsActive || !CanShow(target))
        {
            Close();
            return;
        }
        ToolTip.SetIsOpen(target, true);
        if (!ToolTip.GetIsOpen(target) || target.GetValue(ToolTipDiagnostics.ToolTipProperty) is not ToolTip tip)
        {
            Close();
            return;
        }
        _tip = tip;
        // A fast move may pass through the old popup before it is repositioned.
        if (tip.Parent is Popup { Host: InputElement host }) host.IsHitTestVisible = false;
        Position();
        tip.Transitions = null;
        if (TabPageHost.SystemAllowsAnimations() && target.FindAncestorOfType<TabPageHost>()?.EnableAnimations != false)
        {
            tip.Opacity = 0;
            tip.Transitions = [new DoubleTransition { Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(FadeMs) }];
        }
        tip.Opacity = 1;
    }

    private void Position()
    {
        if (_target == null || _tip?.Parent is not Popup popup || ToolTip.GetPlacement(_target) != PlacementMode.Pointer) return;
        // Pointer placement samples only on open in Avalonia 11.3. Update the
        // native anchor rectangle directly, retaining screen-edge constraints.
        if (popup.Placement != PlacementMode.BottomEdgeAlignedLeft)
            popup.SetCurrentValue(Popup.PlacementProperty, PlacementMode.BottomEdgeAlignedLeft);
        popup.PlacementRect = !_keyboard && _lastPoint is { } p
            ? new Rect(_target.PointToClient(p), new Size(1, 1)) : null;
    }

    private void StartTimer(int milliseconds)
    {
        _timer.Interval = TimeSpan.FromMilliseconds(milliseconds);
        _timer.Start();
    }

    private void Dismiss()
    {
        if (_target == null || _closing) return;
        if (_tip?.Transitions == null)
        {
            Close();
            return;
        }
        _closing = true;
        _tip.Opacity = 0;
        StartTimer(FadeMs);
    }

    private void Close()
    {
        _timer.Stop();
        if (_target == null) return;
        _target.DetachedFromVisualTree -= Detached;
        foreach (var ancestor in _ancestors)
        {
            ancestor.PropertyChanged -= Changed;
            if (ancestor is PopupRoot popupRoot) popupRoot.PointerExited -= Exited;
        }
        _ancestors.Clear();
        if (_tip != null)
        {
            _lastClosed = Environment.TickCount64;
            ToolTip.SetIsOpen(_target, false);
            _tip.ClearValue(Visual.OpacityProperty);
            _tip.ClearValue(Animatable.TransitionsProperty);
            if (_tip.Parent is Popup popup) popup.PlacementRect = null;
            _tip = null;
        }
        _target = null;
        _closing = false;
    }
}
