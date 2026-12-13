using System.Globalization;
using System.Text.Json;

namespace ModificationsKnown.Infrastructure.Saves;

/// <summary>
/// Stock SaveInfo/SaveSystem (Demo 7.0.1, Full 1.0.0/1.0.2). QoL SaveSlotRegistry,
/// SaveMetadata and MultiplayerSaveBundle (yokarion/QoL-Unknown-Decompiled@83adf29).
/// Together SavesystemPatch v5.5.6 (creaturefeaturelarry/casualties-together@582dacd).
/// The slot/sidecar layout and display fields also follow Sollong's MK PR #3 @0946a3b.
/// </summary>
internal sealed class SaveFormats
{
    private readonly SaveJsonBudget _budget;
    private readonly SaveBuild _build;
    private readonly CancellationToken _token;
    private readonly Dictionary<string, SaveProfileFile> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Lazy<SessionHeader>> _headers = new();

    public SaveFormats(string profile, SaveBuild build, IReadOnlyList<SaveProfileFile> files, CancellationToken token)
    {
        _budget = new(profile, token);
        _build = build;
        _token = token;
        foreach (var file in files)
        {
            _files.TryAdd(file.RelativePath, file);
            if (SaveFileClassifier.Classify(file.RelativePath) == SaveFileKind.SessionHeader)
                _headers.TryAdd(Path.GetDirectoryName(file.RelativePath)!, new(() => ReadHeader(file)));
        }
    }

    public SaveProfileFile Describe(SaveProfileFile file, SaveFileKind kind)
    {
        _token.ThrowIfCancellationRequested();
        return kind switch
        {
            SaveFileKind.Slot or SaveFileKind.Current => Slot(file, kind == SaveFileKind.Slot),
            SaveFileKind.World or SaveFileKind.Player => Together(file, kind == SaveFileKind.World),
            _ => file with { Format = "其他存档", Detail = file.Length == 0 ? "空文件" : "无法解读此存档格式。" }
        };
    }

    private SaveProfileFile Slot(SaveProfileFile file, bool slot)
    {
        var name = file.RelativePath;
        var stem = Path.GetFileNameWithoutExtension(name);
        var detail = new RunDetails();
        bool? vanillaSpawn = null;
        int? metaIndex = null;
        string? kind = null;
        var hasMeta = false;
        foreach (var path in new[] { name + ".meta", stem + ".meta" })
        {
            if (!_files.TryGetValue(path, out var meta)) continue;
            hasMeta = true;
            var error = ReadObject(meta, false, root =>
            {
                var timestamp = Text(root, "Timestamp");
                kind = Text(root, "SaveKind");
                metaIndex = NonnegativeInt(root, "BiomeIndex");
                vanillaSpawn = Boolean(root, "UseVanillaLayerSpawn");
                detail.Seconds = Seconds(root, "IGTSeconds");
                detail.Seed = Integer(root, "SeedValue");
                if (timestamp?.Length <= 80 && DateTimeOffset.TryParse(timestamp, CultureInfo.CurrentCulture, DateTimeStyles.AllowWhiteSpaces, out var saved))
                    detail.Saved = saved.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                if (kind == null && Field(root, "SavedDuringMultiplayer").ValueKind == JsonValueKind.True) kind = "Multiplayer";
            });
            if (error is null) break;
            detail.Extras.Add(new("元数据", error));
        }
        var format = slot ? (Eq(name, "autosave.sv") ? "QoL Unknown · 自动存档" : $"QoL Unknown · 槽位 {int.Parse(stem.AsSpan(5), CultureInfo.InvariantCulture)}")
            : hasMeta ? "QoL Unknown · 当前存档" : "当前单人存档";
        var client = _files.GetValueOrDefault(stem + ".client.json");
        var isClient = client is not null || kind == "MultiplayerClientInventory";
        var host = _files.ContainsKey(Path.Combine(stem + ".mp", "save.sv")) || _files.ContainsKey(Path.Combine(stem + ".mp", "mp_rules.json"));
        if (isClient) detail.Extras.Add(new("联机类型", "Together · 客户端库存"));
        else if (host || kind == "MultiplayerHostBundle") detail.Extras.Add(new("联机类型", "Together · 房主存档"));
        else if (kind == "Multiplayer") detail.Extras.Add(new("联机类型", "联机存档"));
        var mayInfer = _build.IsSingleCharacterDemo && !isClient && !host && (kind is null or "Singleplayer") && detail.Extras.Count == 0;
        var failure = ReadObject(file, true, root => ApplyBody(root, detail, mayInfer));
        // QoL records the live world depth for a checkpoint and the destination depth during a transition.
        // Both fields must come from the metadata; a body biome has different save-time offsets.
        if (isClient) detail.StoredIndex = null;
        else if (metaIndex is { } index)
        {
            detail.StoredIndex = index;
            if (vanillaSpawn is bool spawn) detail.SetLayer(index, spawn ? SaveLayerMeaning.Resume : SaveLayerMeaning.Current);
        }
        else if (!slot && !hasMeta && detail.StoredIndex is { } vanillaIndex)
            detail.SetLayer(vanillaIndex, SaveLayerMeaning.Resume);
        if (client is not null)
        {
            int count = 0;
            var error = ReadObject(client, false, root =>
            {
                if (Field(root, "items") is not { ValueKind: JsonValueKind.Array } items) throw new InvalidDataException();
                count = items.GetArrayLength();
            });
            detail.Extras.Add(error is null ? new("背包物品", count.ToString()) : new("背包", error));
        }
        if (failure is not null) detail.Extras.Add(new("正文", failure));
        return detail.Describe(file, format);
    }

    private SaveProfileFile Together(SaveProfileFile file, bool world)
    {
        var first = file.RelativePath.Split(Path.DirectorySeparatorChar)[0];
        var prefix = SaveFileClassifier.IsBundle(first) ? "QoL Unknown / Together" : "Together";
        var detail = new RunDetails();
        var failure = ReadObject(file, true, root => ApplyBody(root, detail, false));
        if (failure is not null) detail.Extras.Add(new("正文", failure));
        var directory = Path.GetDirectoryName(file.RelativePath)!;
        if (!world) directory = Path.GetDirectoryName(directory)!;
        if (_headers.TryGetValue(directory, out var session))
        {
            var header = session.Value;
            if (detail.StoredIndex is { } stored && header.MidLevel is bool midLevel)
            {
                // Together TryPeekMpWorldState accepts either the world body or a player's fallback body.
                var depth = midLevel ? stored : Math.Max(0, stored - 1);
                detail.SetLayer(depth, midLevel ? SaveLayerMeaning.Current : SaveLayerMeaning.Resume);
            }
            if (world)
            {
                detail.Extras.AddRange(header.Facts);
                // TransferArchive.BuildSaved copied the old host's root because the recipient had no personal save.
                if (header.FreshHost)
                {
                    detail.Character = null;
                    detail.CharacterLabel = "角色未知";
                }
            }
        }
        return detail.Describe(file, prefix + (world ? " · 世界存档" : " · 玩家存档"), world);
    }

    private sealed record SessionHeader(bool? MidLevel, bool FreshHost, IReadOnlyList<SaveCardFact> Facts);

    private SessionHeader ReadHeader(SaveProfileFile file)
    {
        bool? midLevel = null;
        var freshHost = false;
        var facts = new List<SaveCardFact>();
        var error = ReadObject(file, false, root =>
        {
            freshHost = root.TryGetProperty("TRANSFER_FRESH_HOST", out _);
            if (VersionText(root, "MPVERSION") is { } mod) facts.Add(new("Together", mod));
            if (VersionText(root, "GAMEVERSION") is { } game) facts.Add(new("游戏", game));
            midLevel = Boolean(root, "LEVEL");
            if (midLevel is bool mid) facts.Add(new("保存方式", mid ? "层内保存" : "换层保存"));
            if (Field(root, "PLRPOS") is { ValueKind: JsonValueKind.Object } players)
                facts.Add(new("玩家位置记录", players.EnumerateObject().Count().ToString()));
        });
        if (error is not null) facts.Add(new("联机存档头", error));
        return new(midLevel, freshHost, facts);
    }

    private string? ReadObject(SaveProfileFile file, bool gzip, Action<JsonElement> apply)
    {
        if (file.Length == 0) return "为空文件";
        try
        {
            using var doc = _budget.Open(file, gzip);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
            apply(doc.RootElement);
            return null;
        }
        catch (SaveLimitException) { return "超过读取上限"; }
        catch (Exception e) when (SaveProfileReader.IsReadError(e) || e is JsonException or InvalidDataException or InvalidOperationException)
        { return "无法解读"; }
    }

    private static void ApplyBody(JsonElement root, RunDetails details, bool mayInferDemo)
    {
        var layer = NonnegativeInt(root, "biome");
        var runtime = Seconds(root, "runTime");
        var hasCharacter = root.TryGetProperty("character", out _);
        if (layer is null && runtime is null && !hasCharacter) throw new InvalidDataException();
        details.StoredIndex = layer;
        details.Seconds ??= runtime;
        // A custom species can reuse a vanilla character index (Together stamps ggSpecies/ggSpeciesSlot).
        var custom = HasSpeciesMarker(root) || Field(root, "body") is { ValueKind: JsonValueKind.Object } body && HasSpeciesMarker(body);
        if (!custom)
            details.Character = Integer(root, "character") switch { 0 => "Experiment", 1 => "Milky", 2 => "Dune", _ => null };
        if (!custom && !hasCharacter && mayInferDemo && HasDemoLayout(root, layer, runtime))
        {
            details.Character = "Experiment";
            details.CharacterLabel = "Experiment（推断：单角色 Demo）";
        }
        else details.CharacterLabel = details.Character ?? "角色未知";
    }

    private static bool HasSpeciesMarker(JsonElement element) => element.EnumerateObject().Any(p =>
        p.Name.Contains("species", StringComparison.OrdinalIgnoreCase) || p.Name.Equals("customCharacter", StringComparison.OrdinalIgnoreCase));

    private static bool HasDemoLayout(JsonElement root, int? layer, double? runtime)
    {
        var body = Field(root, "body");
        if (body.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object) ||
            Field(root, "items").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Array) ||
            Field(root, "limbs").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Array)) return false;
        // Full writes these fields separately. A missing/invalid character in a foreign layout gives no Demo default.
        if (root.TryGetProperty("endlessLoops", out _) || root.TryGetProperty("isMercRun", out _) || root.TryGetProperty("cheatedSave", out _) ||
            HasCharacterOverride(root) || body.ValueKind == JsonValueKind.Object && HasCharacterOverride(body)) return false;
        return (layer.HasValue || runtime.HasValue) && (body.ValueKind == JsonValueKind.Object || layer.HasValue && runtime.HasValue);
    }

    private static bool HasCharacterOverride(JsonElement element) => element.EnumerateObject().Any(p =>
        p.Name.Contains("character", StringComparison.OrdinalIgnoreCase) || p.Name.Equals("charType", StringComparison.OrdinalIgnoreCase)
            && !(p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out var type) && type == 0));

    private sealed class RunDetails
    {
        public int? StoredIndex;
        public double? Seconds;
        public int? Seed;
        public string? Character;
        public string? CharacterLabel;
        public string? Saved;
        public readonly List<SaveCardFact> Extras = [];
        private SaveLayer? _layer;

        public void SetLayer(int depth, SaveLayerMeaning meaning)
        {
            if (depth is >= 0 and < 12) _layer = new(depth + 1, meaning);
        }

        public SaveProfileFile Describe(SaveProfileFile file, string format, bool world = false)
        {
            var facts = new List<SaveCardFact>();
            if (_layer is null && StoredIndex is { } stored) facts.Add(new("记录层索引", stored.ToString()));
            if (Seconds is { } seconds)
            {
                var duration = TimeSpan.FromSeconds(Math.Floor(seconds));
                facts.Add(new("本局用时", $"{(long)duration.TotalHours}:{duration.Minutes:D2}:{duration.Seconds:D2}"));
            }
            if (Seed is { } seed) facts.Add(new("种子", seed.ToString()));
            if (CharacterLabel is not null || _layer is not null)
                facts.Add(new(world ? "房主角色" : "角色", CharacterLabel ?? "角色未知"));
            if (Saved is not null) facts.Add(new("保存于", Saved));
            facts.AddRange(Extras);
            var summary = facts.Select(f => $"{f.Label} {f.Value}");
            if (_layer is not null) summary = summary.Prepend($"{_layer.Label} · 第 {_layer.Number} 层");
            return file with { Format = format, Detail = string.Join(" · ", summary), Layer = _layer, Facts = facts, Character = Character };
        }
    }

    private static JsonElement Field(JsonElement root, string field) => root.TryGetProperty(field, out var value) ? value : default;
    private static int? Integer(JsonElement root, string field) => Field(root, field) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out var v) ? v : null;
    private static int? NonnegativeInt(JsonElement root, string field) => Integer(root, field) is >= 0 and var value ? value : null;
    private static double? Seconds(JsonElement root, string field) => Field(root, field) is { ValueKind: JsonValueKind.Number } n && n.TryGetDouble(out var v) && v is >= 0 and < 1e11 ? v : null;
    private static string? Text(JsonElement root, string field) => Field(root, field) is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;
    private static string? VersionText(JsonElement root, string field) => Text(root, field) is { Length: <= 32 } text && Version.TryParse(text, out var v) ? v.ToString() : null;
    private static bool? Boolean(JsonElement root, string field) => Field(root, field).ValueKind switch
    {
        JsonValueKind.True => true, JsonValueKind.False => false, _ => null
    };
    private static bool Eq(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
}
