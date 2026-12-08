using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ModificationsKnown.App.Services;
using ModificationsKnown.Core.Settings;

namespace ModificationsKnown.App.ViewModels;

public partial class SavesViewModel
{
    [ObservableProperty] private SaveCardPreferences _cardPreferences = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DensityButtonText))]
    private bool _isCompactList;

    public string DensityButtonText => IsCompactList ? "详细列表" : "紧凑列表";

    private void InitializeDisplayPreferences()
    {
        ApplyDisplayPreferences();
        _shell.Settings.Changed += (_, _) =>
        {
            if (Dispatcher.UIThread.CheckAccess()) ApplyDisplayPreferences();
            else Dispatcher.UIThread.Post(ApplyDisplayPreferences);
        };
    }

    private void ApplyDisplayPreferences()
    {
        CardPreferences = _shell.Settings.Current.SaveCardPreferences;
        IsCompactList = _shell.Settings.Current.CompactSaveList;
    }

    [RelayCommand]
    private async Task ToggleDensityAsync()
    {
        var previous = _shell.Settings.Current.CompactSaveList;
        _shell.Settings.Current.CompactSaveList = !previous;
        ApplyDisplayPreferences();
        try { await _shell.Settings.SaveAsync(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _shell.Settings.Current.CompactSaveList = previous;
            ApplyDisplayPreferences();
            _shell.SetStatus($"无法保存存档列表布局：{e.Message}", StatusKind.Warning);
        }
    }
}
