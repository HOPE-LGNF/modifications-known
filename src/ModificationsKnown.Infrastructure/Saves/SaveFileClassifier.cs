using System.Globalization;

namespace ModificationsKnown.Infrastructure.Saves;

internal enum SaveFileKind { Shared, Current, Slot, World, Player, OtherSave, Metadata, Registry, ClientInventory, SessionHeader, WorldData }

/// <summary>Classifies paths relative to one game profile, without inspecting the filesystem or reading JSON paths.</summary>
public static class SaveFileClassifier
{
    public static bool IsGroupOwned(string relativePath) => Classify(relativePath) != SaveFileKind.Shared;

    public static bool IsGroupDirectory(string relativePath) => DirectoryKind(Parts(relativePath)) != Layout.None;

    // Return the actual session directory, preserving map names on case-sensitive filesystems.
    public static (string Directory, bool IsWorld)? GetTogetherSession(string relativePath)
    {
        var kind = Classify(relativePath);
        if (kind is not (SaveFileKind.World or SaveFileKind.Player)) return null;
        var directory = Path.GetDirectoryName(relativePath.Replace('\\', Path.DirectorySeparatorChar))!;
        return (kind == SaveFileKind.World ? directory : Path.GetDirectoryName(directory)!, kind == SaveFileKind.World);
    }

    internal static bool IsVisible(SaveFileKind kind) => kind is SaveFileKind.Current or SaveFileKind.Slot
        or SaveFileKind.World or SaveFileKind.Player or SaveFileKind.OtherSave;

    internal static SaveFileKind Classify(string relativePath)
    {
        var parts = Parts(relativePath);
        if (parts.Length == 0) return SaveFileKind.Shared;
        var name = parts[^1];
        if (parts.Length == 1)
        {
            if (name == "save.sv") return SaveFileKind.Current;
            if (name.EndsWith(".sv", StringComparison.Ordinal) && IsSlotStem(name[..^3])) return SaveFileKind.Slot;
            if (name == "qol_slots.json") return SaveFileKind.Registry;
            if (name.EndsWith(".meta", StringComparison.Ordinal))
            {
                var stem = name[..^5];
                if (stem.EndsWith(".sv", StringComparison.Ordinal)) stem = stem[..^3];
                if (stem == "save" || IsSlotStem(stem)) return SaveFileKind.Metadata;
            }
            if (name.EndsWith(".client.json", StringComparison.Ordinal) && IsSlotStem(name[..^12])) return SaveFileKind.ClientInventory;
            return OtherSave(name);
        }

        switch (DirectoryKind(parts.AsSpan(0, parts.Length - 1)))
        {
            case Layout.Session:
                // Together's header belongs to this world. Rule presets and mp_settings.json live at the profile root.
                return name switch
                {
                    "save.sv" => SaveFileKind.World,
                    "mp_rules.json" => SaveFileKind.SessionHeader,
                    "world_tiles.bin" or "world_fluid.bin" or "world_objects.bin" or "qol_worldgen_state.txt" => SaveFileKind.WorldData,
                    "world_poses.json" when parts[0] == "mp_debug_save" => SaveFileKind.WorldData,
                    _ => SaveFileKind.Shared
                };
            case Layout.Player when name == "save.sv": return SaveFileKind.Player;
            case Layout.OtherSaves: return OtherSave(name);
            default: return SaveFileKind.Shared;
        }
    }

    private enum Layout { None, Session, Player, OtherSaves }

    private static Layout DirectoryKind(ReadOnlySpan<string> parts)
    {
        if (parts.Length is 0 or > 3) return Layout.None;
        var root = parts[0];
        if (root is "saves" or "co-op" or "coop" or "multiplayer" or "together")
            return parts.Length == 1 ? Layout.OtherSaves : Layout.None;
        if (root is not ("mp_save" or "mp_debug_save") && !IsBundle(root)) return Layout.None;
        if (parts.Length == 1) return Layout.Session;
        if (parts.Length == 2 && IsPlayer(parts[1])) return Layout.Player;
        // Together ValidDebugMapName: named maps use 1–32 ASCII letters/digits.
        if (root != "mp_debug_save" || parts[1].Length > 32 || !parts[1].All(char.IsAsciiLetterOrDigit)) return Layout.None;
        if (parts.Length == 2) return Layout.Session;
        return IsPlayer(parts[2]) ? Layout.Player : Layout.None;
    }

    internal static bool IsBundle(string name) => name.EndsWith(".mp", StringComparison.OrdinalIgnoreCase) && IsSlotStem(name[..^3]);

    private static bool IsSlotStem(string name) => name.Equals("autosave", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("slot_", StringComparison.OrdinalIgnoreCase) && int.TryParse(name.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0;

    private static bool IsPlayer(string name) => name.StartsWith("steam_", StringComparison.Ordinal)
        && ulong.TryParse(name.AsSpan(6), NumberStyles.None, CultureInfo.InvariantCulture, out _) ||
        name.StartsWith("name_", StringComparison.Ordinal) && name.Length > 5 && (name.Length - 5) % 2 == 0 && name[5..].All(char.IsAsciiHexDigit);

    private static SaveFileKind OtherSave(string name)
    {
        if (Path.GetExtension(name) is not (".sv" or ".sav" or ".save")) return SaveFileKind.Shared;
        var words = Path.GetFileNameWithoutExtension(name).Split(['.', '_', '-', ' ']);
        return words.Any(w => w is "backup" or "backups" or "bak" or "temp" or "tmp") || name.StartsWith('.') || name.StartsWith('~')
            ? SaveFileKind.Shared : SaveFileKind.OtherSave;
    }

    private static string[] Parts(string relativePath)
    {
        if (string.IsNullOrEmpty(relativePath)) return [];
        var parts = relativePath.ToLowerInvariant().Split('/', '\\');
        return parts.Any(p => p.Length == 0 || p.EndsWith('.') || p.EndsWith(' ') || p.Any(c => char.IsControl(c) || "<>:\"|?*".Contains(c))) ? [] : parts;
    }
}
