using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace ModificationsKnown.App.Views;

/// <summary>Focusable badge or link with a native tooltip.</summary>
public partial class InfoHint : UserControl
{
    public static readonly StyledProperty<string> TextProperty =
        AvaloniaProperty.Register<InfoHint, string>(nameof(Text), string.Empty);

    public static readonly StyledProperty<string?> LabelProperty =
        AvaloniaProperty.Register<InfoHint, string?>(nameof(Label));

    public InfoHint()
    {
        InitializeComponent();
        ApplyLabel();
    }

    public string Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    /// <summary>When set, the badge becomes an inline link-style label
    /// (e.g. “为什么？”) instead of a round “?” badge.</summary>
    public string? Label
    {
        get => GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == LabelProperty)
            ApplyLabel();
    }

    private void ApplyLabel()
    {
        if (BadgeText is null || Badge is null) return;

        var label = Label;
        if (string.IsNullOrWhiteSpace(label))
        {
            BadgeText.Text = "?";
            BadgeText.FontSize = 10;
            BadgeText.TextDecorations = null;
            Badge.Width = 16;
            Badge.Height = 16;
            Badge.Padding = default;
            Badge.CornerRadius = new Avalonia.CornerRadius(8);
            return;
        }

        BadgeText.Text = label;
        BadgeText.FontSize = 11;
        BadgeText.TextDecorations = TextDecorations.Underline;
        Badge.Width = double.NaN;
        Badge.Height = 18;
        Badge.Padding = new Avalonia.Thickness(2, 0);
        Badge.CornerRadius = new Avalonia.CornerRadius(4);
    }
}
