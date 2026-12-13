using System.Globalization;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace ModificationsKnown.App.Presentation;

/// <summary>Local artwork shared by all visible save cards. The cache has at most 60 entries.</summary>
public static class SaveLayerAssets
{
    private const string Root = "avares://ModificationsKnown/Assets/SaveLayers/";
    private static readonly string[] Names =
    [
        "砾石荒原", "深层砾石带", "干旱沙漠", "辐射废土", "深林丛渊", "覆冰断崖",
        "真菌洼地", "晶蚀空穴", "地热喷口", "必 须 抵 达 之 地", "猩红长阶", "地球"
    ];
    private static readonly Dictionary<string, Bitmap?> Images = new(StringComparer.Ordinal);

    public static FontFamily GameTitleFont { get; } = new(Root + "Fonts#Layer Title Glyphs");
    public static string Name(int layer) => layer is >= 1 and <= 12 ? Names[layer - 1] : "地层未知";
    public static string? Subtitle(int layer) => layer == 12 ? "某个实验室..." : null;

    public static Bitmap? GetBitmap(int layer, string kind, string? character = null)
    {
        if (layer is < 1 or > 12) return null;
        var file = kind switch
        {
            "loading" when character is "Milky" or "Dune" => $"loading-{character}.webp",
            "loading" => "loading-Experiment.webp",
            "screenshot" => "screenshot.webp",
            "icon" => "icon.png",
            _ => null
        };
        if (file is null) return null;
        var path = layer.ToString("D2", CultureInfo.InvariantCulture) + "/" + file;
        lock (Images)
        {
            if (Images.TryGetValue(path, out var cached)) return cached;
            var uri = new Uri(Root + path);
            if (!AssetLoader.Exists(uri)) return Images[path] = null;
            using var stream = AssetLoader.Open(uri);
            return Images[path] = new Bitmap(stream);
        }
    }
}
