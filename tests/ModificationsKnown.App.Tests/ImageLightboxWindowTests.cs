using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ModificationsKnown.App.Views;

namespace ModificationsKnown.App.Tests;

public sealed class ImageLightboxWindowTests
{
    [AvaloniaFact]
    public void WheelCanGoBelowFitAndKeepsSourcePixelUnderCursor()
    {
        using var viewer = new Viewer();
        Assert.Contains("59%", viewer.Zoom);
        var anchor = new Point(360, 260);
        var source = viewer.Window.TranslatePoint(anchor, viewer.Image)!.Value;
        viewer.Window.MouseWheel(anchor, new Vector(0, -1));
        Assert.True(viewer.Frame.Width < 1180, $"After zooming out: {viewer.Zoom}, {viewer.Frame}");
        var after = viewer.Window.TranslatePoint(anchor, viewer.Image)!.Value;
        Assert.Equal(source.X, after.X, 5);
        Assert.Equal(source.Y, after.Y, 5);
        viewer.Window.MouseWheel(anchor, new Vector(0, 1));
        Assert.Equal(1180, viewer.Frame.Width, 5);
    }

    [AvaloniaFact]
    public void FitAllowsDraggingInBothAxes()
    {
        using var viewer = new Viewer();
        var before = viewer.Frame;
        viewer.Drag(100, -40);
        Assert.Equal(before.X + 100, viewer.Frame.X, 5);
        Assert.Equal(before.Y - 40, viewer.Frame.Y, 5);
        Assert.True(viewer.Window.IsVisible);
    }

    [AvaloniaFact]
    public void ClickOnImageStaysOpenButBackdropCloses()
    {
        using var viewer = new Viewer();
        viewer.Click(viewer.Frame.Center);
        Assert.True(viewer.Window.IsVisible);
        viewer.Click(viewer.Viewport.Bounds.TopLeft + new Point(5, 5));
        Assert.False(viewer.Window.IsVisible);
    }

    [AvaloniaFact]
    public void OriginalUsesDecodedPixelsRegardlessOfBitmapDpiAndButtonsRemainReachable()
    {
        using var viewer = new Viewer(dpi: 192);
        Assert.Equal("2000 × 800 px", viewer.Window.FindControl<TextBlock>("ResolutionText")!.Text);
        Assert.Equal("适应 59%", viewer.Zoom);
        viewer.ClickButton("OriginalButton");
        Assert.Equal("100%", viewer.Zoom);
        Assert.Equal(2000, viewer.Frame.Width * viewer.Window.RenderScaling, 5);
        Assert.Equal(800, viewer.Frame.Height * viewer.Window.RenderScaling, 5);
        Assert.Equal(Math.Round(viewer.Frame.Y), viewer.Frame.Y);
        viewer.ClickButton("ResetButton");
        Assert.Equal("适应 59%", viewer.Zoom);
        viewer.ClickButton("CloseButton");
        Assert.False(viewer.Window.IsVisible);
    }

    [AvaloniaFact]
    public void BothZoomExtremesAllowOverscrollAndKeepPartOfTheImageReachable()
    {
        using var viewer = new Viewer();
        var view = viewer.Viewport.Bounds;
        foreach (var steps in new[] { -100, 100 })
        {
            viewer.Window.MouseWheel(view.Center, new Vector(0, steps));
            Assert.Equal(steps < 0 ? "10%" : "800%", viewer.Zoom);
            viewer.Drag(30000, 30000);
            Assert.Equal(view.Right - 64, viewer.Frame.X, 5);
            Assert.Equal(view.Bottom - 64, viewer.Frame.Y, 5);
            viewer.Drag(-30000, -30000);
            Assert.Equal(view.X + 64, viewer.Frame.Right, 5);
            Assert.Equal(view.Y + 64, viewer.Frame.Bottom, 5);
            Assert.True(viewer.Window.IsVisible);
        }
    }

    [AvaloniaFact]
    public void ResizeRefitsUntilUserZoomsThenPreservesCentralPixelAndScale()
    {
        using var viewer = new Viewer();
        viewer.Window.Width = 1048;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("适应 50%", viewer.Zoom);
        viewer.Key(PhysicalKey.Digit1);
        Assert.Equal("100%", viewer.Zoom);
        viewer.Drag(90, 10);
        var centered = viewer.Window.TranslatePoint(viewer.Viewport.Bounds.Center, viewer.Image)!.Value;
        viewer.Window.Width = 1148;
        viewer.Window.Height = 740;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(centered, viewer.Window.TranslatePoint(viewer.Viewport.Bounds.Center, viewer.Image)!.Value);
        viewer.Key(PhysicalKey.Minus);
        Assert.True(viewer.Frame.Width < 2000);
        viewer.Key(PhysicalKey.Equal);
        Assert.Equal(2000, viewer.Frame.Width, 5);
        viewer.Key(PhysicalKey.Digit0);
        Assert.Equal("适应 55%", viewer.Zoom);
        viewer.Key(PhysicalKey.Escape);
        Assert.False(viewer.Window.IsVisible);
    }

    [AvaloniaFact]
    public void ModalFollowsOwnerAndWheelDuringDragDoesNotResetThePan()
    {
        var owner = HeadlessWindowHost.Show(new Border(), 1228, 780);
        using var bitmap = new WriteableBitmap(new PixelSize(2000, 800), new Vector(96, 96));
        var window = new ImageLightboxWindow(bitmap, "模组顶图");
        try
        {
            _ = window.ShowDialog(owner);
            Dispatcher.UIThread.RunJobs();
            owner.Width = 1048;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(owner.ClientSize, window.ClientSize);
            var image = window.FindControl<Image>("LightboxImage")!;
            var anchor = new Point(200, 350);
            window.MouseDown(anchor, MouseButton.Left);
            window.MouseWheel(anchor, new Vector(0, -2), RawInputModifiers.LeftMouseButton);
            var before = image.TranslatePoint(default, window)!.Value;
            var end = anchor + new Point(60, 30);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            var after = image.TranslatePoint(default, window)!.Value;
            Assert.Equal(before.X + 60, after.X, 5);
            Assert.Equal(before.Y + 30, after.Y, 5);
        }
        finally { HeadlessWindowHost.Close(owner); }
    }

    [AvaloniaFact]
    public void TinyImagesAreNotUpscaledAndRemainVisibleWhenPanned()
    {
        using var viewer = new Viewer(32, 16);
        Assert.Equal("适应 100%", viewer.Zoom);
        viewer.Drag(-5000, 5000);
        Assert.True(viewer.Viewport.Bounds.Contains(viewer.Frame));
        viewer.Window.MouseWheel(viewer.Viewport.Bounds.Center, new Vector(0, -1));
        Assert.True(viewer.Frame.Width < 32);
    }

    private sealed class Viewer : IDisposable
    {
        private readonly WriteableBitmap _bitmap;
        public ImageLightboxWindow Window { get; }
        public Image Image => Window.FindControl<Image>("LightboxImage")!;
        public Control Viewport => Window.FindControl<Control>("Viewport")!;
        public string Zoom => Window.FindControl<TextBlock>("ZoomText")!.Text!;
        public Rect Frame => new(Image.TranslatePoint(default, Window)!.Value,
            Image.TranslatePoint(new Point(Image.Bounds.Width, Image.Bounds.Height), Window)!.Value);

        public Viewer(int width = 2000, int height = 800, int dpi = 96)
        {
            _bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(dpi, dpi));
            Window = new ImageLightboxWindow(_bitmap, "模组顶图") { Width = 1228, Height = 780 };
            Window.Show();
            Dispatcher.UIThread.RunJobs();
        }

        public void ClickButton(string name)
        {
            var button = Window.FindControl<Button>(name)!;
            Click(button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), Window)!.Value);
        }

        public void Key(PhysicalKey key)
        {
            Window.KeyPressQwerty(key, RawInputModifiers.None);
            if (Window.IsVisible) Window.KeyReleaseQwerty(key, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
        }

        public void Click(Point point)
        {
            Window.MouseDown(point, MouseButton.Left);
            Window.MouseUp(point, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }

        public void Drag(int x, int y)
        {
            var start = Viewport.Bounds.Center;
            var end = start + new Point(x, y);
            Window.MouseDown(start, MouseButton.Left);
            Window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            Window.MouseUp(end, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }

        public void Dispose()
        {
            if (Window.IsVisible) HeadlessWindowHost.Close(Window);
            _bitmap.Dispose();
        }
    }
}
