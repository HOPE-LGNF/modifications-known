using System.Text.Json;
using ModificationsKnown.Core.Settings;

namespace ModificationsKnown.Tests;

public sealed class SaveCardPreferencesTests
{
    [Theory]
    [InlineData("{}")]
    [InlineData("""{"SaveCardPreferences": null}""")]
    [InlineData("""{"SaveCardPreferences": [1], "CompactSaveList": {}}""")]
    public void MissingOrMalformedPreferencesUseBannerAndAutomaticArtwork(string json)
    {
        var settings = JsonSerializer.Deserialize<AppSettings>(json)!;
        Assert.False(settings.CompactSaveList);
        Assert.Equal(SaveCardArtwork.CharacterLoading, settings.SaveCardPreferences.Artwork);
        Assert.Equal(SaveCardCharacter.Automatic, settings.SaveCardPreferences.CharacterOverride);
        Assert.Equal(SaveLayerFont.Game, settings.SaveCardPreferences.LayerFont);
    }

    [Fact]
    public void InvalidFieldsFallBackIndividuallyAndKeepOtherSettings()
    {
        var settings = JsonSerializer.Deserialize<AppSettings>("""
            {"PageSize":55,"CompactSaveList":true,"SaveCardPreferences":{
                "Artwork":"future","CharacterOverride":{},"LayerFont":"Interface"}}
            """)!;
        Assert.Equal(55, settings.PageSize);
        Assert.True(settings.CompactSaveList);
        Assert.Equal(SaveCardArtwork.CharacterLoading, settings.SaveCardPreferences.Artwork);
        Assert.Equal(SaveCardCharacter.Automatic, settings.SaveCardPreferences.CharacterOverride);
        Assert.Equal(SaveLayerFont.Interface, settings.SaveCardPreferences.LayerFont);
    }

    [Theory]
    [InlineData("Experiment", SaveCardCharacter.Experiment, SaveCardArtwork.CharacterLoading)]
    [InlineData("Milky", SaveCardCharacter.Milky, SaveCardArtwork.CharacterLoading)]
    [InlineData("Dune", SaveCardCharacter.Dune, SaveCardArtwork.CharacterLoading)]
    [InlineData(null, SaveCardCharacter.Automatic, SaveCardArtwork.Screenshot)]
    [InlineData("Other", SaveCardCharacter.Automatic, SaveCardArtwork.Screenshot)]
    [InlineData("1", SaveCardCharacter.Automatic, SaveCardArtwork.Screenshot)]
    public void AutomaticArtworkFollowsOnlyKnownSaveCharacters(string? detected, SaveCardCharacter expected, SaveCardArtwork artwork)
    {
        var prefs = new AppSettings().SaveCardPreferences;
        Assert.Equal(expected, prefs.ResolveCharacter(detected));
        Assert.Equal(artwork, prefs.ResolveArtwork(detected));
    }

    [Fact]
    public void CustomCharacterWorksForUnknownSavesAndRespectsExplicitArtwork()
    {
        var prefs = new SaveCardPreferences(CharacterOverride: SaveCardCharacter.Dune);
        Assert.Equal(SaveCardCharacter.Dune, prefs.ResolveCharacter(null));
        Assert.Equal(SaveCardArtwork.CharacterLoading, prefs.ResolveArtwork(null));
        foreach (var art in new[] { SaveCardArtwork.Screenshot, SaveCardArtwork.LayerIcon })
        {
            var settings = new AppSettings
            {
                SaveCardPreferences = prefs with { Artwork = art, LayerFont = SaveLayerFont.Interface },
                CompactSaveList = true
            };
            var restored = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!;
            Assert.Equal(settings.SaveCardPreferences, restored.SaveCardPreferences);
            Assert.True(restored.CompactSaveList);
            Assert.Equal(art, restored.SaveCardPreferences.ResolveArtwork("Milky"));
        }
    }
}
