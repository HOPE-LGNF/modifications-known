using Avalonia.Controls;
using ModificationsKnown.App.Presentation;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace ModificationsKnown.App.Views;

public partial class ConfirmDialog : DialogWindow
{
    public ConfirmDialog()
    {
        InitializeComponent();
        KeyDown += OnWindowKeyDown;
    }

    public ConfirmDialog(
        string title,
        string message,
        string confirmText,
        string cancelText,
        bool showCancel,
        bool danger = false,
        string? warning = null,
        bool preferCancel = false)
        : this()
    {
        PrivateTextExtension.Set(this, TitleProperty, title);
        PrivateTextExtension.Set(TitleText, TextBlock.TextProperty, title);
        PrivateTextExtension.Set(MessageText, TextBlock.TextProperty, message);
        ConfirmButton.Content = confirmText;
        CancelButton.Content = cancelText;
        CancelButton.IsVisible = showCancel;
        if (danger)
        {
            TitleText.Classes.Add("danger-title");
            ConfirmButton.Classes.Remove("Primary");
            ConfirmButton.Classes.Add("Danger");
            PrivateTextExtension.Set(WarningText, TextBlock.TextProperty, warning);
            WarningText.IsVisible = !string.IsNullOrEmpty(warning);
        }

        var primary = ConfirmButton;
        if (showCancel && preferCancel)
        {
            // Keep the recommended choice on the right without inverting the dialog result.
            Actions.Children.Move(1, 0);
            ConfirmButton.Classes.Remove("Primary");
            if (!danger) ConfirmButton.Classes.Add("Ghost");
            CancelButton.Classes.Remove("Ghost");
            CancelButton.Classes.Add("Primary");
            primary = CancelButton;
        }
        Opened += (_, _) => primary.Focus();
    }

    private void OnConfirmClick(object? sender, RoutedEventArgs e) => Close(true);

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(false);

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Close(false);
    }
}
