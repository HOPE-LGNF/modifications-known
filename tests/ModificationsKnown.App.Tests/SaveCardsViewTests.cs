using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ModificationsKnown.App.Presentation;
using ModificationsKnown.App.Services;
using ModificationsKnown.Core.Settings;
using ModificationsKnown.App.ViewModels;
using ModificationsKnown.App.Views;
using ModificationsKnown.Core.Games;
using ModificationsKnown.Infrastructure.Saves;
using SkiaSharp;

namespace ModificationsKnown.App.Tests;

[CollectionDefinition("Save card rendering", DisableParallelization = true)]
public sealed class SaveCardRenderingCollection { }

[Collection("Save card rendering")]
public sealed class SaveCardsViewTests
{
    [AvaloniaFact]
    public async Task PickerPreviewsFilesAndOnlyTheApplyButtonChangesTheActiveGroup()
    {
        var profile = Directory.CreateTempSubdirectory("mk-group-picker-");
        try
        {
            var store = new SaveGroupStore();
            var groups = store.Create(profile.FullName, "第二组");
            var second = groups.Groups.Single(group => group.Name == "第二组");
            File.WriteAllText(Path.Combine(profile.FullName, "save.sv"), "first");
            store.Switch(profile.FullName, second.Id, groups.ActiveId);
            File.WriteAllText(Path.Combine(profile.FullName, "slot_2.sv"), "second");
            store.Switch(profile.FullName, groups.ActiveId, second.Id);
            var shell = new FakeAppShell(new FakeAppSettingsService());
            using var monitor = new GameProcessMonitor(shell.Game);
            var page = await OpenPage(shell, monitor, profile);
            var view = new SavesView { DataContext = page };
            var window = HeadlessWindowHost.Show(view);
            try
            {
                Assert.Contains("使用中", VisibleText(view));
                Assert.Contains("save.sv", VisibleText(view));
                Assert.DoesNotContain("slot_2.sv", VisibleText(view));
                var more = VisibleButton(view, "⋮ 更多操作");
                Activate(window, more);
                var menu = Assert.IsType<MenuFlyout>(more.Flyout);
                Assert.True(menu.IsOpen);
                var rename = Assert.Single(menu.Items.OfType<MenuItem>(), item => Equals(item.Header, "重命名所选组…"));
                var delete = Assert.Single(menu.Items.OfType<MenuItem>(), item => Equals(item.Header, "删除所选组…"));
                Assert.False(rename.IsEffectivelyEnabled);
                Assert.False(delete.IsEffectivelyEnabled);
                Assert.Equal("默认组名称固定，始终保留", ToolTip.GetTip(delete));
                Assert.True(Assert.Single(menu.Items.OfType<MenuItem>(), item => Equals(item.Header, "新建存档组…")).IsEffectivelyEnabled);
                menu.Hide();
                var backup = Assert.Single(view.GetVisualDescendants().OfType<Button>(), button =>
                    Equals(Avalonia.Automation.AutomationProperties.GetName(button), "备份当前组与配置…"));
                Assert.Equal("复制当前组存档和本实例的公共文件；其他存档组需另行备份。", ToolTip.GetTip(backup));
                var picker = Assert.Single(view.GetVisualDescendants().OfType<ComboBox>());
                var selectedParts = picker.GetVisualDescendants().OfType<TextBlock>()
                    .Where(text => text.IsEffectivelyVisible).ToArray();
                var selectedName = Assert.Single(selectedParts, text => text.Text == "默认组");
                var selectedMarker = Assert.Single(selectedParts, text => text.Text == " · 使用中");
                var selectedRow = Assert.Single(picker.GetVisualDescendants().OfType<Grid>(),
                    grid => grid.DataContext is SaveGroupRow && grid.IsEffectivelyVisible);
                Assert.Equal(GridUnitType.Auto, selectedRow.ColumnDefinitions[0].Width.GridUnitType);
                var nameRight = selectedName.TranslatePoint(new Point(selectedName.Bounds.Width, 0), picker)!.Value.X;
                var markerLeft = selectedMarker.TranslatePoint(default, picker)!.Value.X;
                Assert.InRange(markerLeft - nameRight, 0, 8);
                picker.SelectedIndex = 1;
                await page.Instances[0].PreviewTask;
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("slot_2.sv", VisibleText(view));
                Assert.DoesNotContain("save.sv", VisibleText(view));
                Assert.Contains("1 个存档文件", VisibleText(view));
                Assert.Equal("first", File.ReadAllText(Path.Combine(profile.FullName, "save.sv")));
                var apply = VisibleButton(view, "切换到此组");
                var command = Assert.IsAssignableFrom<CommunityToolkit.Mvvm.Input.IAsyncRelayCommand>(apply.Command);
                Activate(window, apply);
                await command.ExecutionTask!;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(second.Id, store.List(profile.FullName).ActiveId);
                Assert.Same(Assert.Single(view.GetVisualDescendants().OfType<ComboBox>()), window.FocusManager?.GetFocusedElement());
                Assert.Contains("使用中", VisibleText(view));
                Assert.DoesNotContain(view.GetVisualDescendants().OfType<Button>(),
                    b => b.IsEffectivelyVisible && Equals(b.Content, "切换到此组"));
            }
            finally { HeadlessWindowHost.Close(window); }
        }
        finally { profile.Delete(true); }
    }

    [AvaloniaFact]
    public async Task LongActiveGroupKeepsStatusInsideThePicker()
    {
        var profile = Directory.CreateTempSubdirectory("mk-long-save-group-");
        try
        {
            var store = new SaveGroupStore();
            var named = store.Create(profile.FullName, new string('长', 70));
            store.Switch(profile.FullName, named.Groups[^1].Id, named.ActiveId);
            var shell = new FakeAppShell(new FakeAppSettingsService());
            using var monitor = new GameProcessMonitor(shell.Game);
            var view = new SavesView { DataContext = await OpenPage(shell, monitor, profile) };
            var window = HeadlessWindowHost.Show(view);
            try
            {
                var picker = Assert.Single(view.GetVisualDescendants().OfType<ComboBox>());
                var texts = picker.GetVisualDescendants().OfType<TextBlock>()
                    .Where(text => text.IsEffectivelyVisible).ToArray();
                var name = Assert.Single(texts, text => text.Text == new string('长', 70));
                var marker = Assert.Single(texts, text => text.Text == " · 使用中");
                var markerRight = marker.TranslatePoint(new Point(marker.Bounds.Width, 0), picker)!.Value.X;
                Assert.InRange(markerRight, 0, picker.Bounds.Width - 12);
                Assert.True(name.Bounds.Width < picker.Bounds.Width - marker.Bounds.Width);
            }
            finally { HeadlessWindowHost.Close(window); }
        }
        finally { profile.Delete(true); }
    }

    [AvaloniaFact]
    public async Task WideBannersShareARowAndTheDensityButtonTogglesAFullWidthList()
    {
        var profile = Directory.CreateTempSubdirectory("mk-card-layout-");
        try
        {
            File.WriteAllText(Path.Combine(profile.FullName, "slot_1.sv"), "one");
            File.WriteAllText(Path.Combine(profile.FullName, "slot_2.sv"), "two");
            var settings = new FakeAppSettingsService();
            var shell = new FakeAppShell(settings);
            using var monitor = new GameProcessMonitor(shell.Game);
            var view = new SavesView { DataContext = await OpenPage(shell, monitor, profile) };
            var window = HeadlessWindowHost.Show(view, 1120);
            try
            {
                var cards = view.GetVisualDescendants().OfType<Border>()
                    .Where(border => border.Classes.Contains("save-card")).ToArray();
                Assert.Equal(2, cards.Length);
                double Top(int i) => cards[i].TranslatePoint(default, view)!.Value.Y;
                Assert.Equal(Top(0), Top(1));
                var bannerWidth = cards[0].Bounds.Width;
                Activate(window, VisibleButton(view, "紧凑列表"));
                Assert.True(Top(1) > Top(0));
                Assert.True(cards[0].Bounds.Width > bannerWidth);
                Assert.Equal(1, settings.SaveCount);
                Activate(window, VisibleButton(view, "详细列表"));
                Assert.Equal(Top(0), Top(1));
                window.Width = 720;
                Dispatcher.UIThread.RunJobs();
                Assert.True(Top(1) > Top(0));
            }
            finally { HeadlessWindowHost.Close(window); }
        }
        finally { profile.Delete(true); }
    }

    [Fact]
    public async Task AppliedArtworkAndFontUpdateTheLayerAndLeaveUnknownFilesWithoutAnImage()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(RenderedCardsApp), AvaloniaTestIsolationLevel.PerTest);
        await session.Dispatch(RenderArtworkChanges, CancellationToken.None);
    }

    public static class RenderedCardsApp
    {
        public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<ModificationsKnown.App.App>().UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
    }

    private static async Task<bool> RenderArtworkChanges()
    {
        var profile = Directory.CreateTempSubdirectory("mk-card-art-");
        try
        {
            var settings = new FakeAppSettingsService();
            var shell = new FakeAppShell(settings);
            using var monitor = new GameProcessMonitor(shell.Game);
            var files = new SaveProfileFile[]
            {
                new("save.sv", 2, DateTime.Today) { Layer = new(12, SaveLayerMeaning.Resume), Character = "Milky" },
                new("slot_2.sv", 3, DateTime.Today),
                new("slot_3.sv", 4, DateTime.Today)
                {
                    Layer = new(8, SaveLayerMeaning.Current),
                    Facts = [new("角色", "角色未知")],
                    Detail = "角色未知"
                }
            };
            var view = new SavesView { DataContext = await OpenPage(shell, monitor, profile, files) };
            var window = HeadlessWindowHost.Show(view);
            try
            {
                var cards = view.GetVisualDescendants().OfType<SaveLayerCard>().ToArray();
                Assert.Equal(3, cards.Length);
                var fallback = cards[2].FindControl<SaveCardPicture>("Picture")!;
                var unknownRow = Assert.IsType<SaveCardRow>(cards[2].DataContext);
                Assert.Null(unknownRow.Character);
                Assert.Equal("角色未知", Assert.Single(unknownRow.Facts).Value);
                Assert.Same(SaveLayerAssets.GetBitmap(8, "loading", "Experiment"), fallback.Source);
                Assert.Same(fallback.Source, SaveLayerAssets.GetBitmap(8, "loading", "custom"));
                var art = cards[0].FindControl<SaveCardPicture>("Picture")!;
                var title = cards[0].FindControl<TextBlock>("LayerName")!;
                Assert.Equal("地球", title.Text);
                Assert.Contains("续玩层级 · 第 12 层", VisibleText(cards[0]));
                Assert.Contains("某个实验室...", VisibleText(cards[0]));
                Assert.Same(SaveLayerAssets.GetBitmap(12, "loading", "Milky"), art.Source);
                Assert.Equal(new RelativePoint(.35, .82, RelativeUnit.Relative), art.CropFocus);
                Assert.False(cards[1].FindControl<SaveCardPicture>("Picture")!.IsEffectivelyVisible);
                Assert.Same(SaveLayerAssets.GameTitleFont, title.FontFamily);
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                Activate(window, VisibleButton(view, "紧凑列表"));
                Assert.Equal(new RelativePoint(0, .82, RelativeUnit.Relative), art.CropFocus);
                settings.Current.SaveCardPreferences = new(CharacterOverride: SaveCardCharacter.Dune);
                await settings.SaveAsync();
                Assert.Same(SaveLayerAssets.GetBitmap(8, "loading", "Dune"), fallback.Source);
                Assert.Same(SaveLayerAssets.GetBitmap(12, "loading", "Dune"), art.Source);
                Assert.Null(unknownRow.Character);
                Assert.Equal("角色未知", Assert.Single(unknownRow.Facts).Value);
                Assert.Equal("Milky", Assert.IsType<SaveCardRow>(cards[0].DataContext).Character);
                settings.Current.SaveCardPreferences = new(SaveCardArtwork.Screenshot, SaveLayerFont.Interface);
                await settings.SaveAsync();
                Assert.NotSame(SaveLayerAssets.GameTitleFont, title.FontFamily);
                Assert.Same(SaveLayerAssets.GetBitmap(12, "screenshot"), art.Source);
                Assert.Equal(RelativePoint.Center, art.CropFocus);
                Assert.Same(SaveLayerAssets.GetBitmap(8, "screenshot"), fallback.Source);
                settings.Current.SaveCardPreferences = new(SaveCardArtwork.LayerIcon, SaveLayerFont.Interface);
                await settings.SaveAsync();
                Assert.Null(art.Source);
                var sceneIcon = cards[0].FindControl<Image>("SceneIcon")!;
                Assert.True(sceneIcon.IsEffectivelyVisible);
                Assert.Same(SaveLayerAssets.GetBitmap(12, "icon"), sceneIcon.Source);
                Assert.Equal(Stretch.Uniform, sceneIcon.Stretch);
                Assert.False(cards[0].FindControl<Image>("HeadingIcon")!.IsEffectivelyVisible);
                Assert.False(cards[1].FindControl<Grid>("Scene")!.IsEffectivelyVisible);
                Assert.Contains("地层未知", VisibleText(cards[1]));
                return true;
            }
            finally { HeadlessWindowHost.Close(window); }
        }
        finally { profile.Delete(true); }
    }

    [Fact]
    public async Task BannerShadeDoesNotAddAWhiteArcToDarkLoadingArtwork()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(RenderedCardsApp), AvaloniaTestIsolationLevel.PerTest);
        await session.Dispatch(VerifyDarkLoadingShade, CancellationToken.None);
    }

    private static async Task<bool> VerifyDarkLoadingShade()
    {
        var profile = Directory.CreateTempSubdirectory("mk-dark-save-card-");
        try
        {
            var shell = new FakeAppShell(new FakeAppSettingsService());
            using var monitor = new GameProcessMonitor(shell.Game);
            var files = new[]
            {
                new SaveProfileFile("save.sv", 2, DateTime.Today)
                    { Layer = new(12, SaveLayerMeaning.Current), Character = "Experiment" }
            };
            var view = new SavesView { DataContext = await OpenPage(shell, monitor, profile, files) };
            var window = HeadlessWindowHost.Show(view, 1120);
            try
            {
                var card = Assert.Single(view.GetVisualDescendants().OfType<SaveLayerCard>());
                var scene = card.FindControl<Grid>("Scene")!;
                var shade = card.FindControl<Border>("Shade")!;
                Assert.True(shade.IsEffectivelyVisible);
                var origin = scene.TranslatePoint(default, window)!.Value;
                var x = (int)Math.Round(origin.X + scene.Bounds.Width * .38);
                var y = (int)Math.Round(origin.Y + scene.Bounds.Height * .12);
                using var shadedFrame = window.CaptureRenderedFrame();
                shade.IsVisible = false;
                Dispatcher.UIThread.RunJobs();
                using var unshadedFrame = window.CaptureRenderedFrame();
                using var shadedBytes = new MemoryStream();
                using var unshadedBytes = new MemoryStream();
                shadedFrame!.Save(shadedBytes);
                unshadedFrame!.Save(unshadedBytes);
                shadedBytes.Position = unshadedBytes.Position = 0;
                using var shaded = SKBitmap.Decode(shadedBytes);
                using var unshaded = SKBitmap.Decode(unshadedBytes);
                Assert.InRange((int)shaded.GetPixel(x, y).Red - unshaded.GetPixel(x, y).Red, -2, 5);
                return true;
            }
            finally { HeadlessWindowHost.Close(window); }
        }
        finally { profile.Delete(true); }
    }

    private static IEnumerable<string?> VisibleText(Control view) => view.GetVisualDescendants()
        .OfType<TextBlock>().Where(block => block.IsEffectivelyVisible).Select(block => block.Text);

    private static Button VisibleButton(Control view, string text) => Assert.Single(view.GetVisualDescendants()
        .OfType<Button>(), button => button.IsEffectivelyVisible && Equals(button.Content, text));

    private static void Activate(Window window, Button button)
    {
        Assert.True(button.Focus());
        window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    internal static async Task<SavesViewModel> OpenPage(FakeAppShell shell, GameProcessMonitor monitor, DirectoryInfo profile,
        IReadOnlyList<SaveProfileFile>? snapshot = null)
    {
        var game = new GameInstallation(KnownGameProfiles.Full, profile.FullName, null, false, false);
        shell.Game.Installations.Add(game);
        shell.Game.Selected = game;
        var page = new SavesViewModel(shell, new LocalProfiles(snapshot), null!, new FakeFilePickerService(), new FakeAppLogger(), monitor);
        await page.OnActivatedAsync();
        return page;
    }

    private sealed class LocalProfiles(IReadOnlyList<SaveProfileFile>? snapshot) : ISaveProfileSource
    {
        public string? ManagedProfilesRoot => null;
        public InstanceSaveProfile Read(GameInstallation game, CancellationToken token) =>
            new(game.GameDirectory, false, snapshot is null ? SaveProfileReader.Read(game.GameDirectory, game, token) :
                new SaveProfileSnapshot(game.Profile.EditionLabel, snapshot, "", true));
        public bool? IsLive(string profile) => false;
        public string GetProfileDirectory(GameInstallation installation) => installation.GameDirectory;
    }
}
