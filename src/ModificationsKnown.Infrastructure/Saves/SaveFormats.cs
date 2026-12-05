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
    private readonly HashSet<string> _bundleDirectories = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool _profileHasModFiles;
    private static readonly HashSet<string> DemoFields = new(StringComparer.Ordinal)
    {
        "body", "limbs", "items", "itemComponents", "bodyComponents", "limbComponents", "biome", "totalTraveled", "runTime",
        "cHeight", "cAge", "cId", "cVer", "savedRecipeData", "lastHappiness", "trapRarity", "lootRarity", "caloriesConsumed", "runSettings"
    };

    public SaveFormats(string profile, SaveBuild build, IReadOnlyList<SaveProfileFile> files, CancellationToken token)
    {
        _budget = new(profile, token);
        _build = build;
        _token = token;
        foreach (var file in files)
        {
            _files.TryAdd(file.RelativePath, file);
            var first = file.RelativePath.Split(Path.DirectorySeparatorChar)[0];
            if (IsBundle(first)) _bundleDirectories.Add(first);
            if (IsMultiplayerName(first) || IsSlot(first) || IsBundle(first) || IsClientSnapshot(first) || Eq(first, "qol_slots.json") || first.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                _profileHasModFiles = true;
        }
    }

    public static int Priority(string relativePath) => IsSlot(relativePath) ? 0 : Eq(relativePath, "save.sv") ? 1 : 2;

    public SaveProfileFile Describe(SaveProfileFile file)
    {
        _token.ThrowIfCancellationRequested();
        var parts = file.RelativePath.Split(Path.DirectorySeparatorChar);
        var first = parts[0];
        var name = parts[^1];
        if (parts.Length > 1 && (Eq(first, "mp_save") || Eq(first, "mp_debug_save") || IsBundle(first)))
            return Together(file, parts);
        if (parts.Any(IsMultiplayerName)) return file with { Format = "联机存档（未识别布局）", Detail = "无法解读此联机格式。" };
        if (parts.Length == 1)
        {
            if (Eq(name, "qol_slots.json")) return Registry(file);
            if (IsClientSnapshot(name)) return ClientInventory(file);
            if (Eq(name, "save.sv") || IsSlot(name)) return Slot(file);
            if (name.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) return file with { Format = "存档元数据" };
        }
        return IsSaveExtension(name)
            ? file with { Format = "其他存档", Detail = file.Length == 0 ? "空文件" : "无法解读此存档格式。" }
            : file;
    }

    private SaveProfileFile Slot(SaveProfileFile file)
    {
        var name = file.RelativePath;
        var slot = IsSlot(name);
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
        if (_files.ContainsKey(stem + ".client.json") || kind == "MultiplayerClientInventory") format = "QoL Unknown / Together · 客户端槽位";
        else if (_bundleDirectories.Contains(stem + ".mp") || kind == "MultiplayerHostBundle") format = "QoL Unknown / Together · 房主槽位";
        else if (kind == "Multiplayer") format = "QoL Unknown · 联机槽位";
        var failure = ReadObject(file, true, root => ApplyBody(root, detail,
            !slot && !hasMeta && !_profileHasModFiles && _build.IsStockDemo));
        if (failure is not null) notes.Add("正文" + failure);
        return file with { Format = format, Detail = detail.Describe(notes) };
    }

    private SaveProfileFile Together(SaveProfileFile file, string[] parts)
    {
        var bundle = IsBundle(parts[0]);
        var prefix = bundle ? "QoL Unknown / Together" : "Together";
        var name = parts[^1];
        var debug = Eq(parts[0], "mp_debug_save");
        // Named debug maps have an extra directory. Player folders use persistent IDs;
        // metadata keys are never interpreted as paths or displayed as player names.
        var sessionDepth = debug && parts.Length >= 3 && !IsPlayerId(parts[1]) ? 2 : 1;
        var direct = parts.Length == sessionDepth + 1;
        var player = parts.Length == sessionDepth + 2;
        if (direct && Eq(name, "mp_rules.json"))
        {
            var fields = new List<string>();
            var error = ReadObject(file, false, root =>
            {
                if (VersionText(root, "MPVERSION") is { } mod) fields.Add("Together " + mod);
                if (VersionText(root, "GAMEVERSION") is { } game) fields.Add("游戏 " + game);
                if (Field(root, "LEVEL").ValueKind is JsonValueKind.True or JsonValueKind.False)
                    fields.Add(Field(root, "LEVEL").GetBoolean() ? "层内保存" : "换层保存");
                if (Field(root, "PLRPOS") is { ValueKind: JsonValueKind.Object } players)
                    fields.Add($"记录玩家 {players.EnumerateObject().Count()}");
                if (fields.Count == 0) throw new InvalidDataException();
            });
            return file with { Format = prefix + " · 联机规则", Detail = error ?? string.Join(" · ", fields) };
        }
        if ((direct || player) && Eq(name, "save.sv"))
        {
            var detail = new RunDetails { StoredLayer = true };
            var error = ReadObject(file, true, root => ApplyBody(root, detail, false));
            return file with { Format = prefix + (direct ? " · 世界存档" : " · 玩家存档"), Detail = detail.Describe(error is null ? [] : [error]) };
        }
        return file with { Format = prefix + (debug ? " · 调试地图附属文件" : " · 联机附属文件"), Detail = "未解读附属数据。" };
    }

    private SaveProfileFile ClientInventory(SaveProfileFile file)
    {
        int items = 0;
        var error = ReadObject(file, false, root =>
        {
            if (Field(root, "items") is not { ValueKind: JsonValueKind.Array } inventory) throw new InvalidDataException();
            items = inventory.GetArrayLength();
        });
        return file with { Format = "QoL Unknown / Together · 客户端背包", Detail = error ?? $"物品 {items}" };
    }

    private SaveProfileFile Registry(SaveProfileFile file)
    {
        var slots = new HashSet<int>();
        var error = ReadObject(file, false, root =>
        {
            if (Field(root, "Slots") is not { ValueKind: JsonValueKind.Array } array) throw new InvalidDataException();
            foreach (var item in array.EnumerateArray())
                if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var n) && n > 0) slots.Add(n);
        });
        var filled = slots.Count(n => _files.ContainsKey($"slot_{n}.sv"));
        return file with { Format = "QoL Unknown · 槽位清单", Detail = error ?? $"登记槽位 {slots.Count} · 已有存档 {filled}" };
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
        details.Character = Integer(root, "character") switch
        {
            0 => "Experiment", 1 => "Milky", 2 => "Dune",
            _ when !hasCharacter && mayInferDemo && layer.HasValue && runtime.HasValue
                && Field(root, "body") is { ValueKind: JsonValueKind.Object } body
                && !body.TryGetProperty("charType", out _) && !body.TryGetProperty("character", out _)
                && Field(root, "limbs").ValueKind == JsonValueKind.Array
                && Field(root, "items").ValueKind == JsonValueKind.Array && root.EnumerateObject().All(p => DemoFields.Contains(p.Name))
                => "Experiment（推断：原版单角色 Demo）",
            _ => "角色未知"
        };
    }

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
    private static bool IsSaveExtension(string name) => Path.GetExtension(name).ToLowerInvariant() is ".sv" or ".sav" or ".save";
    private static bool IsSlotStem(string stem) => Eq(stem, "autosave") || stem.StartsWith("slot_", StringComparison.OrdinalIgnoreCase)
        && int.TryParse(stem.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out _);
    private static bool IsSlot(string name) => name.EndsWith(".sv", StringComparison.OrdinalIgnoreCase) && IsSlotStem(name[..^3]);
    private static bool IsBundle(string name) => name.EndsWith(".mp", StringComparison.OrdinalIgnoreCase) && IsSlotStem(name[..^3]);
    private static bool IsClientSnapshot(string name) => name.EndsWith(".client.json", StringComparison.OrdinalIgnoreCase) && IsSlotStem(name[..^12]);
    private static bool IsPlayerId(string s) => s.StartsWith("STEAM_", StringComparison.OrdinalIgnoreCase) || s.StartsWith("NAME_", StringComparison.OrdinalIgnoreCase);
    private static bool IsMultiplayerName(string name) => name.StartsWith("mp_", StringComparison.OrdinalIgnoreCase) || name.Contains("co-op", StringComparison.OrdinalIgnoreCase)
        || name.Contains("coop", StringComparison.OrdinalIgnoreCase) || name.Contains("multiplayer", StringComparison.OrdinalIgnoreCase) || name.Contains("together", StringComparison.OrdinalIgnoreCase);
}
