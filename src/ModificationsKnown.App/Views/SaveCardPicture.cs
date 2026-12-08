using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace ModificationsKnown.App.Views;

/// <summary>Draws a cover crop into the entire picture slot in logical coordinates.</summary>
public sealed class SaveCardPicture : Control
{
    public static readonly StyledProperty<Bitmap?> SourceProperty =
        AvaloniaProperty.Register<SaveCardPicture, Bitmap?>(nameof(Source));
    public static readonly StyledProperty<RelativePoint> CropFocusProperty =
        AvaloniaProperty.Register<SaveCardPicture, RelativePoint>(nameof(CropFocus), RelativePoint.Center);

    static SaveCardPicture() => AffectsRender<SaveCardPicture>(SourceProperty, CropFocusProperty);

    public Bitmap? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public RelativePoint CropFocus
    {
        get => GetValue(CropFocusProperty);
        set => SetValue(CropFocusProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Source is not { } bitmap) return;
        var frame = Bounds.Size;
        if (frame.Width <= 0 || frame.Height <= 0) return;
        var image = bitmap.Size;
        var scale = Math.Max(frame.Width / image.Width, frame.Height / image.Height);
        var crop = new Size(frame.Width / scale, frame.Height / scale);
        var origin = CropFocus.ToPixels(new Size(Math.Max(0, image.Width - crop.Width), Math.Max(0, image.Height - crop.Height)));
        context.DrawImage(bitmap, new Rect(origin, crop), new Rect(frame));
    }
}
