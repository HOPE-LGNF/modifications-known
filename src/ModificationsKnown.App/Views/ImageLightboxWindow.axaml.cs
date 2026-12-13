using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace ModificationsKnown.App.Views;

/// <summary>
/// Zoom is display pixels per decoded image pixel. Pointer and viewport coordinates are DIPs.
/// </summary>
public partial class ImageLightboxWindow : Window
{
    private const double ViewportPadding = 24;
    private const double ZoomStep = 1.15;
    private readonly PixelSize _pixels;
    private readonly MatrixTransform _transform = new();
    private double _zoom = 1;
    private bool _fitting = true;
    private Point _offset;
    private IPointer? _dragPointer;
    private Point _lastPoint;
    private bool _backdropClick;

    public ImageLightboxWindow()
        : this(null, string.Empty)
    {
    }

    public ImageLightboxWindow(Bitmap? bitmap, string caption)
    {
        InitializeComponent();

        CaptionText.Text = caption;
        if (bitmap is null) return;

        _pixels = bitmap.PixelSize;
        ResolutionText.Text = $"{_pixels.Width} × {_pixels.Height} px";
        LightboxImage.Source = bitmap;
        LightboxImage.Width = _pixels.Width;
        LightboxImage.Height = _pixels.Height;
        LightboxImage.RenderTransform = _transform;

        KeyDown += OnWindowKeyDown;
        ScalingChanged += (_, _) => Reframe(Viewport.Bounds.Size);
        Opened += (_, _) =>
        {
            FitToOwner();
            Root.Transitions =
            [
                new DoubleTransition
                {
                    Property = OpacityProperty,
                    Duration = TimeSpan.FromMilliseconds(150),
                    Easing = new CubicEaseOut()
                }
            ];
            DispatcherTimer.RunOnce(() => Root.Opacity = 1, TimeSpan.FromMilliseconds(16));
        };
    }

    private void FitToOwner()
    {
        if (Owner is not { } owner) return;

        void Align(object? sender, EventArgs e)
        {
            Position = owner.PointToScreen(default);
            Width = owner.ClientSize.Width;
            Height = owner.ClientSize.Height;
        }

        Align(owner, EventArgs.Empty);
        owner.SizeChanged += Align;
        owner.PositionChanged += Align;
        Closed += (_, _) =>
        {
            owner.SizeChanged -= Align;
            owner.PositionChanged -= Align;
        };
    }

    private Point ViewCenter => new(Viewport.Bounds.Width / 2, Viewport.Bounds.Height / 2);
    private double Scale => _zoom / RenderScaling;

    private double FitZoom()
    {
        var width = Math.Max(1, Viewport.Bounds.Width - ViewportPadding * 2);
        var height = Math.Max(1, Viewport.Bounds.Height - ViewportPadding * 2);
        return Math.Min(1, Math.Min(width / _pixels.Width, height / _pixels.Height) * RenderScaling);
    }

    private void Center(bool fit)
    {
        _fitting = fit;
        _zoom = fit ? FitZoom() : 1;
        _offset = ViewCenter - new Point(_pixels.Width, _pixels.Height) * (Scale / 2);
        Apply();
    }

    private static double LimitOffset(double offset, double image, double viewport)
    {
        // Allow blank space past every edge, keeping a reachable part of the image in view.
        var visible = Math.Min(64, Math.Min(image, viewport / 2));
        return Math.Clamp(offset, visible - image, viewport - visible);
    }

    private void Apply()
    {
        var scale = Scale;
        _offset = new Point(LimitOffset(_offset.X, _pixels.Width * scale, Viewport.Bounds.Width),
                            LimitOffset(_offset.Y, _pixels.Height * scale, Viewport.Bounds.Height));
        // At 1:1 avoid interpolating a pixel across two display pixels on odd-sized windows.
        if (_zoom == 1)
            _offset = new Point(Math.Round(_offset.X * RenderScaling), Math.Round(_offset.Y * RenderScaling)) / RenderScaling;
        _transform.Matrix = new Matrix(scale, 0, 0, scale, _offset.X, _offset.Y);
        ZoomText.Text = $"{(_fitting ? "适应 " : "")}{_zoom * 100:0.##}%";
    }

    private void OnViewportSizeChanged(object? sender, SizeChangedEventArgs e) => Reframe(e.PreviousSize);

    private void Reframe(Size previous)
    {
        if (_fitting)
        {
            Center(fit: true);
            return;
        }

        // Preserve the source point at the previous center across resizing and monitor changes.
        var centerPixel = (new Point(previous.Width / 2, previous.Height / 2) - _offset) / _transform.Matrix.M11;
        _offset = ViewCenter - centerPixel * Scale;
        Apply();
    }

    private void ZoomAt(Point anchor, double steps)
    {
        // After a resize the previous manual zoom can already be below the new floor.
        var minimum = Math.Min(_zoom, Math.Min(0.1, FitZoom() / 2));
        var target = Math.Clamp(_zoom * Math.Pow(ZoomStep, steps), minimum, 8);
        if (target == _zoom) return;

        _backdropClick = false;
        _fitting = false;
        _offset = anchor - (anchor - _offset) * (target / _zoom);
        _zoom = target;
        Apply();
    }

    private void OnPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        ZoomAt(e.GetPosition(Viewport), e.Delta.Y);
        e.Handled = true;
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_dragPointer is not null || !e.GetCurrentPoint(Viewport).Properties.IsLeftButtonPressed) return;
        _lastPoint = e.GetPosition(Viewport);
        _backdropClick = e.Source is not Image;
        _dragPointer = e.Pointer;
        e.Pointer.Capture(Viewport);
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (e.Pointer != _dragPointer) return;
        var position = e.GetPosition(Viewport);
        var delta = position - _lastPoint;
        if (_backdropClick && Math.Abs(delta.X) + Math.Abs(delta.Y) <= 2) return;
        if (delta == default) return;

        _backdropClick = false;
        _fitting = false;
        _lastPoint = position;
        _offset += delta;
        Apply();
    }

    private void OnPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => _dragPointer = null;

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer != _dragPointer || e.InitialPressMouseButton != MouseButton.Left) return;

        // Capture redirects the release to the viewport even when the press hit the image.
        var delta = e.GetPosition(Viewport) - _lastPoint;
        var close = _backdropClick && Math.Abs(delta.X) + Math.Abs(delta.Y) <= 2
            && !new Rect(LightboxImage.Bounds.Size).Contains(e.GetPosition(LightboxImage));
        _dragPointer = null;
        e.Pointer.Capture(null);
        if (close) Close();
    }

    private void OnResetClick(object? sender, RoutedEventArgs e) => Center(fit: true);
    private void OnOriginalClick(object? sender, RoutedEventArgs e) => Center(fit: false);
    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape: Close(); break;
            case Key.D0 or Key.NumPad0: Center(fit: true); break;
            case Key.D1 or Key.NumPad1: Center(fit: false); break;
            case Key.Add or Key.OemPlus: ZoomAt(ViewCenter, 1); break;
            case Key.Subtract or Key.OemMinus: ZoomAt(ViewCenter, -1); break;
            default: return;
        }
        e.Handled = true;
    }
}
