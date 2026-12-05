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
    private string? _slotSummary;

    public SaveFormats(string profile, SaveBuild build, IReadOnlyList<SaveProfileFile> files, CancellationToken token)
    {
        _budget = new(profile, token);
        _build = build;
        _token = token;
        foreach (var file in files) _files.TryAdd(file.RelativePath, file);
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
        var notes = new List<string>();
        string? kind = null;
        var hasMeta = false;
        foreach (var path in new[] { name + ".meta", stem + ".meta" })
        {
            if (!_files.TryGetValue(path, out var meta)) continue;
            hasMeta = true;
            var error = ReadObject(meta, false, root =>
            {
                detail.Layer = NonnegativeInt(root, "BiomeIndex");
                detail.Seconds = Seconds(root, "IGTSeconds");
                detail.Seed = Integer(root, "SeedValue");
                var timestamp = Text(root, "Timestamp");
                if (timestamp?.Length <= 80 && DateTimeOffset.TryParse(timestamp, CultureInfo.CurrentCulture, DateTimeStyles.AllowWhiteSpaces, out var saved))
                    detail.Saved = saved.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                kind = Text(root, "SaveKind");
                if (kind == null && Field(root, "SavedDuringMultiplayer").ValueKind == JsonValueKind.True) kind = "Multiplayer";
            });
            if (error is null) break;
            notes.Add("元数据" + error);
        }
        var format = slot ? (Eq(name, "autosave.sv") ? "QoL Unknown · 自动存档" : "QoL Unknown · 槽位")
            : hasMeta ? "QoL Unknown · 当前存档" : "当前单人存档";
        var client = _files.GetValueOrDefault(stem + ".client.json");
        var host = _files.ContainsKey(Path.Combine(stem + ".mp", "save.sv")) || _files.ContainsKey(Path.Combine(stem + ".mp", "mp_rules.json"));
        if (client is not null || kind == "MultiplayerClientInventory") format = "QoL Unknown / Together · 客户端槽位";
        else if (host || kind == "MultiplayerHostBundle") format = "QoL Unknown / Together · 房主槽位";
        else if (kind == "Multiplayer") format = "QoL Unknown · 联机槽位";
        var mayInfer = _build.IsSingleCharacterDemo && client is null && !host && (kind is null or "Singleplayer") && notes.Count == 0;
        var failure = ReadObject(file, true, root => ApplyBody(root, detail, mayInfer));
        if (client is not null)
        {
            int count = 0;
            var error = ReadObject(client, false, root =>
            {
                if (Field(root, "items") is not { ValueKind: JsonValueKind.Array } items) throw new InvalidDataException();
                count = items.GetArrayLength();
            });
            notes.Add(error is null ? $"背包物品 {count}" : "背包" + error);
        }
        if (failure is not null) notes.Add("正文" + failure);
        if (slot && _files.TryGetValue("qol_slots.json", out var registry)) notes.Add(_slotSummary ??= ReadSlotSummary(registry));
        return file with { Format = format, Detail = detail.Describe(notes) };
    }

    private string ReadSlotSummary(SaveProfileFile registry)
    {
        var slots = new HashSet<int>();
        var error = ReadObject(registry, false, root =>
        {
            if (Field(root, "Slots") is not { ValueKind: JsonValueKind.Array } array) throw new InvalidDataException();
            foreach (var item in array.EnumerateArray())
                if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var n) && n > 0) slots.Add(n);
        });
        return error is null ? $"登记槽位 {slots.Count} · 已有存档 {slots.Count(n => _files.ContainsKey($"slot_{n}.sv"))}" : "槽位清单" + error;
    }

    private SaveProfileFile Together(SaveProfileFile file, bool world)
    {
        var first = file.RelativePath.Split(Path.DirectorySeparatorChar)[0];
        var prefix = SaveFileClassifier.IsBundle(first) ? "QoL Unknown / Together" : "Together";
        var detail = new RunDetails { StoredLayer = true };
        var notes = new List<string>();
        var failure = ReadObject(file, true, root => ApplyBody(root, detail, false));
        if (failure is not null) notes.Add("正文" + failure);
        var directory = Path.GetDirectoryName(file.RelativePath)!;
        if (world && _files.TryGetValue(Path.Combine(directory, "mp_rules.json"), out var header))
        {
            var error = ReadObject(header, false, root =>
            {
                if (VersionText(root, "MPVERSION") is { } mod) notes.Add("Together " + mod);
                if (VersionText(root, "GAMEVERSION") is { } game) notes.Add("游戏 " + game);
                if (Field(root, "LEVEL").ValueKind is JsonValueKind.True or JsonValueKind.False)
                    notes.Add(Field(root, "LEVEL").GetBoolean() ? "层内保存" : "换层保存");
                if (Field(root, "PLRPOS") is { ValueKind: JsonValueKind.Object } players)
                    notes.Add($"记录玩家 {players.EnumerateObject().Count()}");
            });
            if (error is not null) notes.Add("联机存档头" + error);
        }
        return file with { Format = prefix + (world ? " · 世界存档" : " · 玩家存档"), Detail = detail.Describe(notes) };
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
        details.Layer ??= layer;
        details.Seconds ??= runtime;
        // A custom species can reuse a vanilla character index (Together stamps ggSpecies/ggSpeciesSlot).
        if (HasSpeciesMarker(root) || Field(root, "body") is { ValueKind: JsonValueKind.Object } body && HasSpeciesMarker(body))
            details.Character = "角色未知";
        else details.Character = Integer(root, "character") switch
        {
            0 => "Experiment", 1 => "Milky", 2 => "Dune",
            _ when !hasCharacter && mayInferDemo && HasDemoLayout(root, layer, runtime) => "Experiment（推断：单角色 Demo）",
            _ => "角色未知"
        };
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
        public int? Layer;
        public double? Seconds;
        public int? Seed;
        public string? Character;
        public string? Saved;
        public bool StoredLayer;

        public string Describe(List<string> notes)
        {
            var parts = new List<string>();
            if (Layer is { } layer) parts.Add(StoredLayer ? $"存储层索引 {layer}" : $"续玩层级 {(long)layer + 1}");
            if (Character is not null) parts.Add(Character);
            if (Seconds is { } seconds)
            {
                var duration = TimeSpan.FromSeconds(Math.Floor(seconds));
                parts.Add($"本局 {(long)duration.TotalHours}:{duration.Minutes:D2}:{duration.Seconds:D2}");
            }
            if (Seed.HasValue) parts.Add($"种子 {Seed}");
            if (Saved is not null) parts.Add($"保存于 {Saved}");
            parts.AddRange(notes);
            return string.Join(" · ", parts);
        }
    }

    private static JsonElement Field(JsonElement root, string field) => root.TryGetProperty(field, out var value) ? value : default;
    private static int? Integer(JsonElement root, string field) => Field(root, field) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out var v) ? v : null;
    private static int? NonnegativeInt(JsonElement root, string field) => Integer(root, field) is >= 0 and var value ? value : null;
    private static double? Seconds(JsonElement root, string field) => Field(root, field) is { ValueKind: JsonValueKind.Number } n && n.TryGetDouble(out var v) && v is >= 0 and < 1e11 ? v : null;
    private static string? Text(JsonElement root, string field) => Field(root, field) is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;
    private static string? VersionText(JsonElement root, string field) => Text(root, field) is { Length: <= 32 } text && Version.TryParse(text, out var v) ? v.ToString() : null;
    private static bool Eq(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
}
