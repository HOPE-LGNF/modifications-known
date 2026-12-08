using ModificationsKnown.Infrastructure.Saves;

namespace ModificationsKnown.App.ViewModels;

public sealed class SaveCardRow
{
    private SaveCardRow(SaveProfileFile file, bool isSession = false, IReadOnlyList<SaveCardRow>? players = null)
    {
        RelativePath = file.RelativePath;
        SizeLabel = file.Length switch
        {
            < 1024 => $"{file.Length} B",
            < 1024 * 1024 => $"{file.Length / 1024m:0.#} KB",
            _ => $"{file.Length / 1024m / 1024m:0.#} MB"
        };
        UpdatedLabel = file.Modified.ToString("yyyy-MM-dd HH:mm");
        Format = file.Format;
        Detail = file.Detail;
        Facts = file.Facts.Count == 0 && file.Detail.Length > 0 ? [new("存档信息", file.Detail)] : file.Facts;
        Character = file.Character;
        LayerNumber = file.Layer?.Number;
        LayerLabel = file.Layer is { } layer ? $"{layer.Label} · 第 {layer.Number:D2} 层" : "地层未知";
        IsSession = isSession;
        Players = players ?? [];
    }

    public string RelativePath { get; }
    public string SizeLabel { get; }
    public string Format { get; }
    public string Detail { get; }
    public string UpdatedLabel { get; }
    public string? Character { get; }
    public int? LayerNumber { get; }
    public string LayerLabel { get; }
    public IReadOnlyList<SaveCardFact> Facts { get; }
    public bool IsSession { get; }
    public IReadOnlyList<SaveCardRow> Players { get; }
    public bool HasPlayers => Players.Count > 0;

    /// <summary>Project one group's inventory. Players without a world root remain visible individually.</summary>
    public static IReadOnlyList<SaveCardRow> FromFiles(IReadOnlyList<SaveProfileFile> files)
    {
        var entries = files.Select(f => (File: f, Session: SaveFileClassifier.GetTogetherSession(f.RelativePath))).ToArray();
        var worlds = entries.Where(e => e.Session is { IsWorld: true }).Select(e => e.Session!.Value.Directory).ToHashSet();
        var players = entries.Where(e => e.Session is { IsWorld: false }).ToLookup(e => e.Session!.Value.Directory, e => e.File);
        var cards = new List<SaveCardRow>();
        foreach (var (file, session) in entries)
        {
            if (session is { IsWorld: true } world)
                cards.Add(new(file, true, players[world.Directory].Select(p => new SaveCardRow(p)).ToArray()));
            else if (session is null || !worlds.Contains(session.Value.Directory))
                cards.Add(new(file));
        }
        return cards;
    }
}
