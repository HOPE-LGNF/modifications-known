using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using ModificationsKnown.App.Presentation;
using ModificationsKnown.App.ViewModels;
using ModificationsKnown.Core.Settings;

namespace ModificationsKnown.App.Views;

public partial class SaveLayerCard : UserControl
{
    public static readonly StyledProperty<bool> IsCompactProperty =
        AvaloniaProperty.Register<SaveLayerCard, bool>(nameof(IsCompact));
    public static readonly StyledProperty<SaveCardPreferences> PreferencesProperty =
        AvaloniaProperty.Register<SaveLayerCard, SaveCardPreferences>(nameof(Preferences));

    private static readonly IBrush ShadeLeft = CreateShade(false);
    private static readonly IBrush ShadeRight = CreateShade(true);
    private readonly ImageBrush _photo = new() { Stretch = Stretch.Fill };

    public SaveLayerCard()
    {
        InitializeComponent();
        Picture.SizeChanged += (_, _) => CropPicture();
        DataContextChanged += (_, _) =>
        {
            PlayerFiles.IsExpanded = false;
            PlayerFiles.Header = DataContext is SaveCardRow { HasPlayers: true } row ? $"玩家存档（{row.Players.Count}）" : null;
            UpdateAppearance();
        };
    }

    public bool IsCompact
    {
        get => GetValue(IsCompactProperty);
        set => SetValue(IsCompactProperty, value);
    }

    public SaveCardPreferences Preferences
    {
        get => GetValue(PreferencesProperty);
        set => SetValue(PreferencesProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsCompactProperty || change.Property == PreferencesProperty) UpdateAppearance();
    }

    private void UpdateAppearance()
    {
        if (Scene is null || DataContext is not SaveCardRow row) return;
        var known = row.LayerNumber is >= 1 and <= 12;
        Scene.IsVisible = Heading.IsVisible = known;
        UnknownLayer.IsVisible = !known;
        ToolTip.SetTip(Modified, row.IsSession ? "房主根档修改时间" : "文件修改时间");
        ToolTip.SetTip(FileSize, row.IsSession ? "房主根档大小" : null);

        ArrangeCard(IsCompact && known);
        if (!known) return;
        var layer = row.LayerNumber!.Value;
        UpdateArt(row, layer);
        UpdateTitle(layer);
    }

    private void ArrangeCard(bool side)
    {
        var first = CardBody.ColumnDefinitions[0];
        first.Width = side ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        first.MaxWidth = side ? 300 : 0;
        CardBody.ColumnDefinitions[1].Width = new GridLength(side ? 3 : 1, GridUnitType.Star);
        Grid.SetColumnSpan(Scene, side ? 1 : 2);
        Grid.SetRowSpan(Scene, side ? 2 : 1);
        Grid.SetColumn(Heading, side ? 1 : 0);
        Grid.SetColumnSpan(Heading, side ? 1 : 2);
        Grid.SetColumn(FileBody, side ? 1 : 0);
        Grid.SetColumnSpan(FileBody, side ? 1 : 2);
    }

    private void UpdateArt(SaveCardRow row, int layer)
    {
        var side = IsCompact;
        var artwork = Preferences.ResolveArtwork(row.Character);
        var loading = artwork == SaveCardArtwork.CharacterLoading;
        var iconOnly = artwork == SaveCardArtwork.LayerIcon;
        var right = loading && !side;
        var icon = SaveLayerAssets.GetBitmap(layer, "icon");
        _photo.Source = iconOnly ? null : SaveLayerAssets.GetBitmap(layer, loading ? "loading" : "screenshot",
            Preferences.ResolveCharacter(row.Character).ToString());
        Picture.Background = _photo.Source is null ? null : _photo;
        CropPicture();
        Shade.Background = right ? ShadeRight : ShadeLeft;
        Shade.IsVisible = !iconOnly && !side;
        Scene.MinHeight = side ? 94 : 111;
        SceneIcon.Source = iconOnly ? icon : null;
        SceneIcon.IsVisible = iconOnly;
        SceneIcon.HorizontalAlignment = side ? HorizontalAlignment.Center : HorizontalAlignment.Right;
        SceneIcon.Margin = side ? default : new Thickness(0, 0, 32, 0);
        HeadingIcon.Source = iconOnly ? null : icon;
        HeadingIcon.IsVisible = !iconOnly;
        HeadingIcon.Width = HeadingIcon.Height = side ? 30 : 36;
        DockPanel.SetDock(HeadingIcon, right ? Dock.Right : Dock.Left);
        HeadingIcon.Margin = right ? new Thickness(10, 0, 0, 0) : new Thickness(0, 0, 10, 0);
        Heading.HorizontalAlignment = right ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        Heading.Margin = side ? new Thickness(12, 8, 12, 0) : new Thickness(16);
        LayerLabels.Orientation = side ? Orientation.Horizontal : Orientation.Vertical;
        LayerLabels.Spacing = side ? 10 : 2;
        Classes.Set("overlay", !iconOnly && !side);
        Classes.Set("loading", right);
    }

    private void UpdateTitle(int layer)
    {
        var side = IsCompact;
        LayerName.Text = SaveLayerAssets.Name(layer);
        LayerSubtitle.Text = SaveLayerAssets.Subtitle(layer);
        LayerSubtitle.IsVisible = !side && LayerSubtitle.Text is not null;
        var gameFont = Preferences.LayerFont == SaveLayerFont.Game;
        if (gameFont)
        {
            LayerName.FontFamily = LayerSubtitle.FontFamily = SaveLayerAssets.GameTitleFont;
        }
        else
        {
            LayerName.ClearValue(TextBlock.FontFamilyProperty);
            LayerSubtitle.ClearValue(TextBlock.FontFamilyProperty);
        }
        LayerName.FontWeight = gameFont ? FontWeight.Normal : FontWeight.SemiBold;
        LayerName.FontSize = side ? (gameFont ? 18 : 16) : (gameFont ? 24 : 23);
    }

    private void CropPicture()
    {
        if (_photo.Source is not IImage { Size.Width: > 0, Size.Height: > 0 } image || DataContext is not SaveCardRow row) return;
        var frame = Picture.Bounds.Size;
        if (frame.Width <= 0 || frame.Height <= 0) return;
        var scale = Math.Max(frame.Width / image.Size.Width, frame.Height / image.Size.Height);
        var width = frame.Width / scale;
        var height = frame.Height / scale;
        // The loading illustrations place the character low and to the left of the scene.
        var loading = Preferences.ResolveArtwork(row.Character) == SaveCardArtwork.CharacterLoading;
        var x = (image.Size.Width - width) * (loading ? (IsCompact ? 0 : .35) : .5);
        var y = (image.Size.Height - height) * (loading ? .82 : .5);
        _photo.SourceRect = new RelativeRect(x, y, width, height, RelativeUnit.Absolute);
    }

    private void OnPlayerExpansionChanged(object? sender, RoutedEventArgs e) =>
        PlayerRows.ItemsSource = PlayerFiles.IsExpanded ? (DataContext as SaveCardRow)?.Players : null;

    private static IBrush CreateShade(bool right) => new LinearGradientBrush
    {
        StartPoint = new RelativePoint(right ? 1 : 0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(right ? 0 : 1, 0, RelativeUnit.Relative),
        GradientStops = [new(Color.FromArgb(214, 7, 11, 12), 0), new(Color.FromArgb(150, 7, 11, 12), .4), new(Colors.Transparent, .85)]
    };
}
