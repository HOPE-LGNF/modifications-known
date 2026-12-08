using ModificationsKnown.App.ViewModels;
using ModificationsKnown.Infrastructure.Saves;

namespace ModificationsKnown.App.Tests;

public sealed class SaveCardRowTests
{
    [Fact]
    public void AWorldCollectsOnlyActualPlayerFilesUnderItsOwnSessionInThisSnapshot()
    {
        static SaveProfileFile FileAt(string path) => new(path, 500, new DateTime(2026, 1, 2));
        var cards = SaveCardRow.FromFiles([
            FileAt("autosave.sv"), FileAt("slot_4.sv"), FileAt("mp_save/STEAM_18/save.sv"),
            FileAt("mp_debug_save/A1/save.sv"), FileAt("mp_debug_save/B2/NAME_61/save.sv"),
            FileAt("mp_save/save.sv") with { Layer = new(3, SaveLayerMeaning.Current) }, FileAt("mp_save/NAME_62/save.sv"),
            FileAt("slot_4.mp/save.sv"), FileAt("slot_4.mp/NAME_61/save.sv"), FileAt("other.save")
        ]);
        Assert.Equal(7, cards.Count);
        Assert.Equal(3, cards.Count(c => c.IsSession));
        Assert.Contains(cards, c => c.RelativePath == "mp_debug_save/B2/NAME_61/save.sv" && !c.IsSession);
        var session = cards.Single(c => c.RelativePath == "mp_save/save.sv");
        Assert.Equal(3, session.LayerNumber);
        Assert.Equal("当前层级 · 第 03 层", session.LayerLabel);
        Assert.Equal(new[] { "mp_save/STEAM_18/save.sv", "mp_save/NAME_62/save.sv" }, session.Players.Select(p => p.RelativePath));
        Assert.Single(cards.Single(c => c.RelativePath == "slot_4.mp/save.sv").Players);
        Assert.False(cards.Single(c => c.RelativePath == "mp_debug_save/A1/save.sv").HasPlayers);
        Assert.False(Assert.Single(SaveCardRow.FromFiles([FileAt("mp_save/STEAM_18/save.sv")])).IsSession);
    }
}
