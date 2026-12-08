using Avalonia;
using Avalonia.Controls;

namespace ModificationsKnown.App.Views;

/// <summary>Keep the natural height of each row, including expanded player lists.</summary>
public sealed class SaveCardPanel : WrapPanel
{
    public static readonly StyledProperty<bool> IsCompactProperty =
        AvaloniaProperty.Register<SaveCardPanel, bool>(nameof(IsCompact));

    static SaveCardPanel() => AffectsMeasure<SaveCardPanel>(IsCompactProperty);

    public SaveCardPanel() => ItemSpacing = LineSpacing = 9;

    public bool IsCompact
    {
        get => GetValue(IsCompactProperty);
        set => SetValue(IsCompactProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        // The 900-DIP window breakpoint excludes the page and instance padding here.
        var width = double.IsFinite(availableSize.Width) ? availableSize.Width : double.NaN;
        if (!IsCompact && width > 820) width = (width - ItemSpacing) / 2;
        ItemWidth = width;
        return base.MeasureOverride(availableSize);
    }
}
