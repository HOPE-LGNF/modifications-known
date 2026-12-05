using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using ModificationsKnown.Core.Diagnostics;

namespace ModificationsKnown.App.Presentation;

/// <summary>Text is the selectable display value. RawText is the editable value used by commands.</summary>
public sealed class PrivateTextBox : TextBox
{
    public static readonly StyledProperty<string?> RawTextProperty = AvaloniaProperty.Register<PrivateTextBox, string?>(
        nameof(RawText), defaultBindingMode: BindingMode.TwoWay);
    private static readonly StyledProperty<bool> HideUserNameProperty = AvaloniaProperty.Register<PrivateTextBox, bool>("HideUserName");
    private bool _formatting;

    public PrivateTextBox() => Bind(HideUserNameProperty,
        new Binding(nameof(PrivacyDisplay.HideUserName)) { Source = PrivacyDisplay.Current });

    protected override Type StyleKeyOverride => typeof(TextBox);

    public string? RawText
    {
        get => GetValue(RawTextProperty);
        set => SetValue(RawTextProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (_formatting) return;
        if (change.Property != TextProperty && change.Property != RawTextProperty && change.Property != HideUserNameProperty) return;
        _formatting = true;
        try
        {
            var raw = RawText ?? string.Empty;
            var hide = GetValue(HideUserNameProperty);
            if (change.Property == TextProperty)
            {
                var edited = Text ?? string.Empty;
                raw = hide ? UserNameRedactor.Local.ApplyDisplayEdit(raw, edited) : edited;
                SetCurrentValue(RawTextProperty, raw);
            }
            SetCurrentValue(TextProperty, hide ? UserNameRedactor.Local.Redact(raw) : raw);
            if (change.Property == HideUserNameProperty) SetCurrentValue(IsUndoEnabledProperty, !hide);
        }
        finally { _formatting = false; }
    }
}
