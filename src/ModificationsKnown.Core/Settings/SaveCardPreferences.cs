using System.Text.Json;
using System.Text.Json.Serialization;

namespace ModificationsKnown.Core.Settings;

public enum SaveCardArtwork { CharacterLoading, Screenshot, LayerIcon }
public enum SaveLayerFont { Game, Interface }
public enum SaveCardCharacter { Automatic, Experiment, Milky, Dune }

[JsonConverter(typeof(SaveCardPreferencesConverter))]
public readonly record struct SaveCardPreferences(
    SaveCardArtwork Artwork = SaveCardArtwork.CharacterLoading,
    SaveLayerFont LayerFont = SaveLayerFont.Game,
    SaveCardCharacter CharacterOverride = SaveCardCharacter.Automatic)
{
    public SaveCardCharacter ResolveCharacter(string? detectedCharacter) => CharacterOverride switch
    {
        SaveCardCharacter.Experiment or SaveCardCharacter.Milky or SaveCardCharacter.Dune => CharacterOverride,
        _ => detectedCharacter switch
        {
            "Experiment" => SaveCardCharacter.Experiment,
            "Milky" => SaveCardCharacter.Milky,
            "Dune" => SaveCardCharacter.Dune,
            _ => SaveCardCharacter.Automatic
        }
    };

    public SaveCardArtwork ResolveArtwork(string? detectedCharacter) => Artwork switch
    {
        SaveCardArtwork.LayerIcon or SaveCardArtwork.Screenshot => Artwork,
        _ => ResolveCharacter(detectedCharacter) == SaveCardCharacter.Automatic
            ? SaveCardArtwork.Screenshot : SaveCardArtwork.CharacterLoading
    };
}

// A malformed display preference must not cause the settings service to discard unrelated settings.
internal sealed class SaveCardPreferencesConverter : JsonConverter<SaveCardPreferences>
{
    private sealed record Fields(JsonElement Artwork, JsonElement LayerFont, JsonElement CharacterOverride);

    public override SaveCardPreferences Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            reader.Skip();
            return new();
        }

        var fields = JsonSerializer.Deserialize<Fields>(ref reader, options)!;
        return new(ReadChoice<SaveCardArtwork>(fields.Artwork), ReadChoice<SaveLayerFont>(fields.LayerFont),
            ReadChoice<SaveCardCharacter>(fields.CharacterOverride));
    }

    private static T ReadChoice<T>(JsonElement field) where T : struct, Enum
    {
        if (field.ValueKind != JsonValueKind.String) return default;
        var name = field.GetString();
        return Enum.TryParse<T>(name, true, out var choice) && string.Equals(Enum.GetName(choice), name, StringComparison.OrdinalIgnoreCase)
            ? choice : default;
    }

    public override void Write(Utf8JsonWriter writer, SaveCardPreferences value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, new
        {
            Artwork = value.Artwork.ToString(),
            LayerFont = value.LayerFont.ToString(),
            CharacterOverride = value.CharacterOverride.ToString()
        }, options);
}

internal sealed class CompactSaveListConverter : JsonConverter<bool>
{
    public override bool Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        var compact = reader.TokenType == JsonTokenType.True;
        reader.Skip();
        return compact;
    }

    public override void Write(Utf8JsonWriter writer, bool value, JsonSerializerOptions options) => writer.WriteBooleanValue(value);
}
