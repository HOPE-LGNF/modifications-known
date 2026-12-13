using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using ModificationsKnown.App.Services;
using ModificationsKnown.App.ViewModels;
using ModificationsKnown.App.Views;
using ModificationsKnown.Core.Settings;
using ModificationsKnown.Infrastructure.Windows;

namespace ModificationsKnown.App.Tests;

public sealed class SettingsDomainTests
{
    [AvaloniaFact]
    public void GeneralSettingsExplainWhichValuesWillBeTestedBeforeAnyRequests()
    {
        var shell = new FakeAppShell(new FakeAppSettingsService());
        using var monitor = new GameProcessMonitor(shell.Game);
        var page = CreatePage(shell, monitor);

        Assert.Equal("尚未检查", page.AccountStatus);
        Assert.Equal("测试连接会使用当前填写的游戏域和凭据。", page.ConnectionStatus);
        Assert.Equal("尚未检查更新。", page.AppUpdateStatus);
        Assert.False(page.AppUpdateAvailable);
        if (!OperatingSystem.IsWindows())
        {
            Assert.False(page.NxmProtocolSupported);
            Assert.False(page.NxmProtocolRegistered);
            Assert.Equal("当前平台不支持 NXM 协议注册。", page.NxmProtocolStatus);
        }
    }

    [AvaloniaFact]
    public async Task ResetOnlyChangesTheDraftUntilSavedAndNeverRescans()
    {
        var settings = new FakeAppSettingsService();
        settings.Current.NexusGameDomain = "custom-game";
        var shell = new FakeAppShell(settings);
        using var monitor = new GameProcessMonitor(shell.Game);
        var page = CreatePage(shell, monitor);

        Assert.True(page.ResetDomainCommand.CanExecute(null));
        page.ResetDomainCommand.Execute(null);
        await page.OnActivatedAsync();
        Assert.Equal("scavprototype", page.NexusDomain);
        Assert.False(page.CanResetDomain);
        Assert.True(page.HasUnsavedChanges);
        Assert.Equal("custom-game", settings.Current.NexusGameDomain);
        page.DiscardChangesCommand.Execute(null);
        Assert.Equal("custom-game", page.NexusDomain);
        Assert.True(page.CanResetDomain);
        Assert.False(page.HasUnsavedChanges);
        Assert.Equal(0, settings.SaveCount);

        page.ResetDomainCommand.Execute(null);
        await page.SaveCommand.ExecuteAsync(null);
        Assert.Equal("scavprototype", settings.Current.NexusGameDomain);
        Assert.False(page.HasUnsavedChanges);
        Assert.Equal(1, settings.SaveCount);
        Assert.Equal(0, shell.GameRefreshCount);
    }

    [AvaloniaFact]
    public void ResetButtonUsesTheRawDraftEvenWhenEmptyInputNormalizesToTheSavedDefault()
    {
        var shell = new FakeAppShell(new FakeAppSettingsService());
        using var monitor = new GameProcessMonitor(shell.Game);
        var page = CreatePage(shell, monitor);
        var view = new SettingsView { DataContext = page };
        var window = HeadlessWindowHost.Show(view);
        try
        {
            var input = Assert.IsType<TextBox>(view.FindControl<TextBox>("NexusDomainInput"));
            var reset = Assert.IsType<Button>(view.FindControl<Button>("ResetDomainButton"));
            Assert.Same(page.ResetDomainCommand, reset.Command);
            Assert.Equal("scavprototype", input.Text);
            Assert.False(reset.IsEffectivelyEnabled);
            input.Text = string.Empty;
            Assert.False(page.HasUnsavedChanges);
            Assert.True(page.CanResetDomain);
            Assert.True(reset.IsEffectivelyEnabled);
            reset.Command!.Execute(null);
            Assert.Equal("scavprototype", input.Text);
            Assert.False(reset.IsEffectivelyEnabled);
            Assert.False(page.ResetDomainCommand.CanExecute(null));
            Assert.False(page.HasUnsavedChanges);
        }
        finally { HeadlessWindowHost.Close(window); }
    }

    [AvaloniaFact]
    public async Task SavingBlankDomainReflectsTheDefaultInTheEditor()
    {
        var settings = new FakeAppSettingsService();
        settings.Current.NexusGameDomain = "custom-game";
        var shell = new FakeAppShell(settings);
        using var monitor = new GameProcessMonitor(shell.Game);
        var page = CreatePage(shell, monitor);
        page.NexusDomain = "   ";
        Assert.True(page.CanResetDomain);
        Assert.True(page.HasUnsavedChanges);

        await page.SaveCommand.ExecuteAsync(null);

        Assert.Equal("scavprototype", settings.Current.NexusGameDomain);
        Assert.Equal("scavprototype", page.NexusDomain);
        Assert.False(page.CanResetDomain);
        Assert.False(page.HasUnsavedChanges);
    }

    [AvaloniaFact]
    public async Task FailedSaveKeepsSharedNexusSettingsAndLeavesTheDraftDiscardable()
    {
        var settings = new UnwritableSettings();
        var shell = new FakeAppShell(settings);
        using var monitor = new GameProcessMonitor(shell.Game);
        var page = CreatePage(shell, monitor);
        page.ResetDomainCommand.Execute(null);
        page.NexusApiKey = "draft-only";

        await page.SaveCommand.ExecuteAsync(null);

        Assert.Equal(StatusKind.Error, shell.LastStatusKind);
        Assert.Equal("custom-game", settings.Current.NexusGameDomain);
        Assert.Equal("saved-only", settings.Current.NexusApiKey);
        Assert.True(page.HasUnsavedChanges);
        page.DiscardChangesCommand.Execute(null);
        Assert.Equal("custom-game", page.NexusDomain);
        Assert.Equal("saved-only", page.NexusApiKey);
        Assert.False(page.HasUnsavedChanges);
        Assert.Equal(0, shell.GameRefreshCount);
    }

    private static SettingsViewModel CreatePage(FakeAppShell shell, GameProcessMonitor monitor) =>
        new(shell, shell.Settings, null!, null!, new FakeFilePickerService(), new FakeAppLogger(),
            new NxmProtocolRegistrar(), null!, null!, null!, monitor);

    private sealed class UnwritableSettings : IAppSettingsService
    {
        public AppSettings Current { get; } = new() { NexusGameDomain = "custom-game", NexusApiKey = "saved-only" };
        public event EventHandler? Changed { add { } remove { } }
        public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SaveAsync(CancellationToken cancellationToken = default) => Task.FromException(new IOException("read-only"));
    }
}
