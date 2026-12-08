using Avalonia.Headless.XUnit;
using Avalonia.Platform;
using ModificationsKnown.App.Presentation;
using SkiaSharp;

namespace ModificationsKnown.App.Tests;

public class SaveLayerResourceTests
{
    [AvaloniaFact]
    public void Each_layer_has_a_decodable_screenshot_icon_and_three_character_scenes()
    {
        var root = new Uri("avares://ModificationsKnown/Assets/SaveLayers/");
        for (var layer = 1; layer <= 12; layer++)
        {
            var directory = new Uri(root, $"{layer:D2}/");
            var filenames = new[] { "screenshot.webp", "icon.png", "loading-Experiment.webp", "loading-Milky.webp", "loading-Dune.webp" };
            foreach (var file in filenames)
            {
                using var input = AssetLoader.Open(new Uri(directory, file));
                using var decoded = SKBitmap.Decode(input);
                Assert.NotNull(decoded);
                Assert.True(decoded.Width > 0 && decoded.Height > 0);
                if (file.StartsWith("loading-")) Assert.Equal(new SKSizeI(640, 360), decoded.Info.Size);
            }
        }

        using var font = AssetLoader.Open(new Uri(root, "Fonts/LayerTitleGlyphs.otf"));
        using var face = SKTypeface.FromStream(font);
        Assert.Equal("Layer Title Glyphs", face.FamilyName);
        Assert.Equal("地球", SaveLayerAssets.Name(12));
        Assert.Equal("某个实验室...", SaveLayerAssets.Subtitle(12));
        Assert.Null(SaveLayerAssets.GetBitmap(0, "loading", "Milky"));
    }
}
