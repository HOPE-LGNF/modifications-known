using System.Text.Json;
using ModificationsKnown.Core.Diagnostics;
using ModificationsKnown.Core.Settings;
using ModificationsKnown.Infrastructure.Diagnostics;

namespace ModificationsKnown.Tests;

public sealed class UserPrivacyTests
{
    private readonly UserNameRedactor _redactor = new("Alice", @"C:\Users\Alice.DESKTOP", "/home/alice");

    [Theory]
    [InlineData("handler=\"c:/USERS\\alice.desktop/bin/MK.exe\" \"%1\"", "handler=\"c:/USERS\\***/bin/MK.exe\" \"%1\"")]
    [InlineData("/home/alice/mods/Alice Tools/Alice.dll", "/home/***/mods/Alice Tools/Alice.dll")]
    [InlineData("/home/alice2 /home/alice-old /home/alice.bak", "/home/alice2 /home/alice-old /home/alice.bak")]
    [InlineData("username=ALICE; author=Alice; Alice-Mod.dll", "username=***; author=Alice; Alice-Mod.dll")]
    [InlineData("user=Alice.Mod user=Alice2", "user=Alice.Mod user=Alice2")]
    [InlineData("正在使用「ALICE」，已移除「Alice 2」。", "正在使用「***」，已移除「Alice 2」。")]
    [InlineData("用户名：Alice", "用户名：***")]
    [InlineData("Alice", "***")]
    public void MasksKnownProfileComponentsAndExplicitUserTokens(string raw, string expected) =>
        Assert.Equal(expected, _redactor.Redact(raw));

    [Fact]
    public void ThirdPartyTextKeepsAuthorEvenWhenTheyShareTheLocalUserName() =>
        Assert.Equal("Alice authored this. Example: /home/***/mods/Alice.dll", _redactor.RedactPaths("Alice authored this. Example: /home/alice/mods/Alice.dll"));

    [Theory]
    [InlineData("/home/***/Game2", "/home/alice/Game2")]
    [InlineData("/home/**/Game", "/home/alice/Game")]
    [InlineData("/home/Other/Game", "/home/Other/Game")]
    [InlineData("/other/***/Data", "/home/alice/Game")]
    public void EditsMapToRawPathAndPartialMasksAreRejected(string edited, string expected) =>
        Assert.Equal(expected, _redactor.ApplyDisplayEdit("/home/alice/Game", edited));

    [Fact]
    public async Task ConsoleUsesLiveSwitchWhileDiskKeepsPathsAndNeitherSinkWritesKeys()
    {
        using var directory = new TempDirectory();
        using var console = new StringWriter();
        var anonymize = true;
        var logger = new FileAppLogger(() => anonymize, () => "test-api-secret", directory.Path, console);
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Mods");
        logger.Error("test-api-secret nxm://example/file?key=test-nxm-secret", new IOException(path));
        Assert.DoesNotContain(path, console.ToString());
        Assert.Contains("***", console.ToString());
        var disk = await logger.ReadRecentAsync();
        Assert.Contains(path, disk);
        Assert.DoesNotContain("test-api-secret", disk + console);
        Assert.DoesNotContain("test-nxm-secret", disk + console);
        anonymize = false;
        logger.Info(path);
        Assert.Contains(path, console.ToString());
    }

    [Fact]
    public void SettingsRoundTripBothSwitchesIndependently()
    {
        var legacy = JsonSerializer.Deserialize<AppSettings>("{}")!;
        Assert.False(legacy.HideUserName);
        Assert.False(legacy.AnonymizeConsole);
        legacy.AnonymizeConsole = true;
        legacy.GamePath = @"C:\Users\Alice\Game";
        var restored = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(legacy))!;
        Assert.True(restored.AnonymizeConsole);
        Assert.False(restored.HideUserName);
        Assert.Equal(legacy.GamePath, restored.GamePath);
    }
}
