using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using ModificationsKnown.App.ViewModels;
using ModificationsKnown.App.Views;
using ModificationsKnown.Core.Games;
using ModificationsKnown.Core.Mods;
using ModificationsKnown.Infrastructure.BepInEx;

namespace ModificationsKnown.App.Tests;

public sealed class InstalledModActionTests
{
    [Fact]
    public async Task OpenDirectoryUsesThePackageFolderOrTheLooseDllsSharedFolder()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var game = new GameInstallation(KnownGameProfiles.Full, root.FullName, null, true, true);
            var package = Directory.CreateDirectory(Path.Combine(game.PluginsDirectory, "Pack"));
            File.WriteAllText(Path.Combine(package.FullName, "Mod.dll"), "");
            File.WriteAllText(Path.Combine(game.PluginsDirectory, "Loose.dll.disabled"), "");
            var mods = await new BepInExModManager().ScanAsync(game);
            Assert.Equal(2, mods.Count);

            string? opened = null;
            static Task NoAction(InstalledMod _) => Task.CompletedTask;
            foreach (var mod in mods)
            {
                var item = new InstalledModItemViewModel(mod, NoAction, NoAction, NoAction, NoAction,
                    NoAction, _ => Task.CompletedTask, path => opened = path);
                Assert.True(item.OpenDirectoryCommand.CanExecute(null));
                item.OpenDirectoryCommand.Execute(null);
                if (mod.PackageId == "Pack")
                {
                    Assert.Equal(package.FullName, opened);
                    package.Delete(recursive: true);
                    Assert.False(item.OpenDirectoryCommand.CanExecute(null));
                }
                else
                {
                    Assert.Equal(game.PluginsDirectory, opened);
                    Assert.False(item.CanDeleteWhole);
                }
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [AvaloniaTheory]
    [InlineData(true, "此操作不可恢复，确认继续吗？")]
    [InlineData(true, null)]
    [InlineData(false, null)]
    public void ConfirmationUsesTheDangerPaletteOnlyForRequestedElements(bool danger, string? warning)
    {
        var dialog = new ConfirmDialog("标题", "正文", "确认", "取消", showCancel: true, danger: danger, warning: warning);
        dialog.Show();
        try
        {
            Assert.True(Application.Current!.TryFindResource("DangerBrush", out var brush));
            var title = dialog.FindControl<TextBlock>("TitleText")!;
            var body = dialog.FindControl<TextBlock>("MessageText")!;
            var notice = dialog.FindControl<TextBlock>("WarningText")!;
            var confirm = dialog.FindControl<Button>("ConfirmButton")!;
            Assert.Equal(danger, Equals(brush, title.Foreground));
            Assert.Equal(danger, Equals(brush, confirm.Foreground));
            Assert.NotEqual(brush, body.Foreground);
            Assert.Equal(warning is not null, notice.IsVisible);
            if (warning is not null)
            {
                Assert.Equal(warning, notice.Text);
                Assert.Equal(brush, notice.Foreground);
            }
        }
        finally
        {
            HeadlessWindowHost.Close(dialog);
        }
    }
}
