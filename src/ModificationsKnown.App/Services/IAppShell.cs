using ModificationsKnown.Core.Settings;

namespace ModificationsKnown.App.Services;

public enum StatusKind
{
    Info,
    Success,
    Warning,
    Error
}

public interface IAppShell
{
    GameContext Game { get; }

    IAppSettingsService Settings { get; }

    void SetStatus(string message, StatusKind kind = StatusKind.Info);

    void ReportProgress(string message);

    Task RefreshGameAsync();

    bool CanLaunch { get; }

    string LaunchButtonText { get; }

    bool IsCloseAction { get; }

    Task LaunchGameAsync();

    event Action<IReadOnlyCollection<string>>? ModsChanged;

    void NotifyModsChanged(IReadOnlyCollection<string> packageNames);

    void NavigateTo(string key);

    void NavigateSettings(string focus);
}

public interface IAsyncPage
{
    Task OnActivatedAsync(CancellationToken cancellationToken = default);
}
