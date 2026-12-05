using ModificationsKnown.Infrastructure.Saves;

namespace ModificationsKnown.Tests;

public class SaveFileClassifierTests
{
    [Theory]
    [InlineData("save.sv")]
    [InlineData("slot_1.sv.meta")]
    [InlineData("slot_2.meta")]
    [InlineData("autosave.client.json")]
    [InlineData("qol_slots.json")]
    [InlineData("legacy.save")]
    [InlineData("saves/custom.sav")]
    [InlineData("co-op/save.sv")]
    [InlineData("MP_SAVE\\mp_rules.json")]
    [InlineData("mp_save/NAME_E4B8AD/save.sv")]
    [InlineData("slot_12.mp/STEAM_17/save.sv")]
    [InlineData("autosave.mp/qol_worldgen_state.txt")]
    [InlineData("slot_12.mp/world_objects.bin")]
    [InlineData("mp_debug_save/world_tiles.bin")]
    [InlineData("mp_debug_save/A2/world_poses.json")]
    [InlineData("mp_debug_save/A2/world_fluid.bin")]
    [InlineData("mp_debug_save/A2/NAME_61/save.sv")]
    public void SaveGroupCanReachEveryOwnedFile(string relative)
    {
        Assert.True(SaveFileClassifier.IsGroupOwned(relative));
        var parts = relative.Replace('\\', '/').Split('/');
        for (var n = 1; n < parts.Length; n++)
            Assert.True(SaveFileClassifier.IsGroupDirectory(string.Join('/', parts[..n])));
    }

    [Theory]
    [InlineData("mp_rules.json")]
    [InlineData("mp_settings.json")]
    [InlineData("mp_rule_presets.json")]
    [InlineData("settings.json")]
    [InlineData("qol-mod-presets.json")]
    [InlineData("qol-mod-plugin-version-cache.json")]
    [InlineData("console.json")]
    [InlineData("Player-prev.log")]
    [InlineData("config/save.sv")]
    [InlineData("logs/save.sv")]
    [InlineData("backup/save.sv")]
    [InlineData("temp/save.sv")]
    [InlineData("qol_mp_client_restore_backup.sv")]
    [InlineData("save.sv.qol-tmp-1234")]
    [InlineData("save.sv.bak")]
    [InlineData("mp_save/unknown.json")]
    [InlineData("mp_save/settings.json")]
    [InlineData("mp_save/STEAM_17/world_tiles.bin")]
    [InlineData("mp_debug_save/unsafe-name/mp_rules.json")]
    [InlineData("mp_debug_save/A2/unknown.json")]
    [InlineData("mp_save_host_transfer_backups/abc/save.sv")]
    [InlineData("mod.mp/mp_rules.json")]
    [InlineData("orphan.meta")]
    [InlineData("/save.sv")]
    [InlineData("../save.sv")]
    [InlineData("C:\\save.sv")]
    [InlineData("mp_save/../save.sv")]
    public void SharedOrUnrecognizedFilesStayWithInstance(string relative) => Assert.False(SaveFileClassifier.IsGroupOwned(relative));
}
