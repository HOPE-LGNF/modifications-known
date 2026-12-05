using System.Globalization;
using Avalonia;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Markup.Xaml;

namespace ModificationsKnown.App.Presentation;

/// <summary>One-way display binding. Tooltips, text selection and automation read the same formatted string.</summary>
public sealed class PrivateTextExtension(string path) : MarkupExtension, IMultiValueConverter
{
    public bool PathsOnly { get; set; }
    public bool SavePath { get; set; }

    public override MultiBinding ProvideValue(IServiceProvider serviceProvider) => CreateBinding(new Binding(path));

    private MultiBinding CreateBinding(Binding text) => new()
    {
        Mode = BindingMode.OneWay,
        Converter = this,
        Bindings = { text, new Binding(nameof(PrivacyDisplay.HideUserName)) { Source = PrivacyDisplay.Current } }
    };

    public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values[0] is not string text) return null;
        return SavePath ? PrivacyDisplay.Current.FormatSavePath(text) : PrivacyDisplay.Current.Format(text, PathsOnly);
    }

    public static void Set(AvaloniaObject target, AvaloniaProperty property, string? text)
    {
        var formatter = new PrivateTextExtension(".");
        target.Bind(property, formatter.CreateBinding(new Binding { Source = text ?? string.Empty }));
    }
}
