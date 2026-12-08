using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using ModificationsKnown.App.Views;
using SkiaSharp;

namespace ModificationsKnown.App.Tests;

[Collection("Save card rendering")]
public sealed class SaveCardPictureTests
{
    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    public async Task ArtworkCoversTheFrameWithoutShiftingOrStretching(double scale)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(SaveCardsViewTests.RenderedCardsApp),
            AvaloniaTestIsolationLevel.PerTest);
        await session.Dispatch(() =>
        {
            using var first = MakeCoordinateImage(200, 120, 60);
            using var second = MakeCoordinateImage(100, 160, 220);
            var picture = new SaveCardPicture { Source = first, UseLayoutRounding = false };
            var canvas = new Canvas { UseLayoutRounding = false, Children = { picture } };
            const double left = 13.25, top = 7.75;
            Canvas.SetLeft(picture, left);
            Canvas.SetTop(picture, top);

            // The banner's 5:2 aspect exposes 200 × 80 source pixels. Of the 40 spare rows,
            // the centered crop skips 20 and the loading illustration skips 82%.
            var banner = new Rect(left, top, 125.5, 50.2);
            picture.Width = banner.Width;
            picture.Height = banner.Height;
            AssertCrop(canvas, scale, banner, new Rect(0, 20, 200, 80), 60);
            picture.CropFocus = new RelativePoint(.35, .82, RelativeUnit.Relative);
            AssertCrop(canvas, scale, banner, new Rect(0, 32.8, 200, 80), 60);

            // Resize the same control: the 1:2 side exposes 60 × 120, leaving 140 spare columns.
            var side = new Rect(left, top, 47.25, 94.5);
            picture.Width = side.Width;
            picture.Height = side.Height;
            AssertCrop(canvas, scale, side, new Rect(49, 0, 60, 120), 60);
            picture.CropFocus = new RelativePoint(0, .82, RelativeUnit.Relative);
            AssertCrop(canvas, scale, side, new Rect(0, 0, 60, 120), 60);
            picture.CropFocus = RelativePoint.Center;
            AssertCrop(canvas, scale, side, new Rect(70, 0, 60, 120), 60);

            picture.Source = second;
            AssertCrop(canvas, scale, side, new Rect(10, 0, 80, 160), 220);
            picture.Source = null;
            using var empty = Render(canvas, scale);
            Assert.Equal((byte)0, empty.GetPixel((int)(side.Center.X * scale), (int)(side.Center.Y * scale)).Alpha);
        }, CancellationToken.None);
    }

    // Red and green encode the original column and row. Blue identifies the image after a swap.
    private static Bitmap MakeCoordinateImage(int width, int height, byte blue)
    {
        using var pixels = new SKBitmap(width, height);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
                pixels.SetPixel(x, y, new SKColor((byte)x, (byte)y, blue));
        }
        using var data = pixels.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = data.AsStream();
        return new Bitmap(stream);
    }

    private static void AssertCrop(Canvas canvas, double scale, Rect frame, Rect sourcePixels, byte blue)
    {
        using var image = Render(canvas, scale);
        // Sample the first and last fully covered device pixels on each edge and the center.
        int x0 = (int)Math.Ceiling(frame.X * scale), x1 = (int)Math.Floor(frame.Right * scale) - 1;
        int y0 = (int)Math.Ceiling(frame.Y * scale), y1 = (int)Math.Floor(frame.Bottom * scale) - 1;
        foreach (var y in new[] { y0, (y0 + y1) / 2, y1 })
        foreach (var x in new[] { x0, (x0 + x1) / 2, x1 })
        {
            var pixel = image.GetPixel(x, y);
            var column = sourcePixels.X + ((x + .5) / scale - frame.X) * sourcePixels.Width / frame.Width - .5;
            var row = sourcePixels.Y + ((y + .5) / scale - frame.Y) * sourcePixels.Height / frame.Height - .5;
            Assert.True(pixel.Alpha == 255 && pixel.Blue == blue &&
                        Math.Abs(pixel.Red - column) <= 1 && Math.Abs(pixel.Green - row) <= 1,
                $"{scale:P0}, frame {frame}, pixel ({x}, {y}): expected source ({column:F1}, {row:F1}), blue {blue}, got {pixel}.");
        }
        Assert.Equal((byte)0, image.GetPixel(x0 - 2, (y0 + y1) / 2).Alpha);
        Assert.Equal((byte)0, image.GetPixel(x1 + 2, (y0 + y1) / 2).Alpha);
        Assert.Equal((byte)0, image.GetPixel((x0 + x1) / 2, y0 - 2).Alpha);
        Assert.Equal((byte)0, image.GetPixel((x0 + x1) / 2, y1 + 2).Alpha);
    }

    private static SKBitmap Render(Canvas canvas, double scale)
    {
        var size = new Size(160, 120);
        // The offscreen canvas has no window layout manager to propagate a child's resize.
        canvas.InvalidateMeasure();
        canvas.InvalidateArrange();
        canvas.Measure(size);
        canvas.Arrange(new Rect(size));
        using var target = new RenderTargetBitmap(PixelSize.FromSize(size, scale), new Vector(96 * scale, 96 * scale));
        target.Render(canvas);
        using var stream = new MemoryStream();
        target.Save(stream);
        stream.Position = 0;
        return SKBitmap.Decode(stream);
    }
}
