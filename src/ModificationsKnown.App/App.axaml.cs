using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using ModificationsKnown.App.Presentation;
using ModificationsKnown.App.Services;
using ModificationsKnown.App.Theming;
using ModificationsKnown.App.ViewModels;
using ModificationsKnown.App.Views;
using ModificationsKnown.Infrastructure.BepInEx;
using ModificationsKnown.Infrastructure.Diagnostics;
using ModificationsKnown.Infrastructure.Games;
using ModificationsKnown.Infrastructure.Installation;
using ModificationsKnown.Infrastructure.Network;
using ModificationsKnown.Infrastructure.Nexus;
using ModificationsKnown.Infrastructure.Storage;

namespace ModificationsKnown.App;

public class App : Application
{
    static App()
    {
        WindowToolTips.Install();
        SmoothWheel.Install();
    }

    public static string? StartupNxmLink { get; set; }

    public static SingleInstanceService? SingleInstance { get; set; }

    private NexusModsClient? _nexusClient;
    private HttpFileDownloader? _downloader;
    private ThumbnailService? _thumbnails;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (OperatingSystem.IsWindows())
        {
            try { NativeMethods.SetCurrentProcessExplicitAppUserModelID("HOPE.ModificationsKnown"); }
            catch { }
        }

        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            base.OnFrameworkInitializationCompleted();
            return;
        }

        var settings = new JsonAppSettingsService();
        settings.LoadAsync().GetAwaiter().GetResult();
        var privacy = PrivacyDisplay.Current;
        privacy.HideUserName = settings.Current.HideUserName;
        privacy.AnonymizeConsole = settings.Current.AnonymizeConsole;
        var logger = new FileAppLogger(() => privacy.AnonymizeConsole, () => settings.Current.NexusApiKey);
        logger.Info("Starting Modifications Known");

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            logger.Error("Unhandled exception", args.ExceptionObject as Exception);

        ThemeService.LoadCustomThemes(logger);
        ThemeService.Apply(settings.Current.ThemePreset);
        logger.Info("Settings loaded; creating shell");

        _nexusClient = new NexusModsClient(() => settings.Current.NexusApiKey, logger);
        _downloader = new HttpFileDownloader(logger);
        _thumbnails = new ThumbnailService(logger);

        var locator = new SteamGameLocator(settings, logger);
        var modManager = new BepInExModManager(logger);
        var installer = new ArchiveModInstaller(logger);
        var launcher = new GameLauncher(logger);
        var dialogs = new UserDialogService(() => desktop.MainWindow, _nexusClient);
        var filePicker = new FilePickerService(() => desktop.MainWindow);

        var shell = new ShellViewModel(
            settings,
            logger,
            locator,
            _nexusClient,
            modManager,
            installer,
            _downloader,
            launcher,
            dialogs,
            filePicker,
            _thumbnails);

        SingleInstance?.SetHandler(url =>
        {
            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    await shell.HandleNxmLinkAsync(url);
                }
                catch (Exception exception)
                {
                    logger.Error("Forwarded NXM handling failed", exception);
                }
            });
        });

        var window = new MainWindow
        {
            DataContext = shell
        };

        desktop.MainWindow = window;
        logger.Info("Main window created");
        desktop.Exit += (_, _) =>
        {
            shell.Shutdown();
            _nexusClient.Dispose();
            _downloader.Dispose();
            _thumbnails.Dispose();
        };

        window.Opened += async (_, _) =>
        {
            logger.Info("Main window opened");
            try
            {
                await shell.InitializeAsync();
                logger.Info($"Startup NXM: {(string.IsNullOrWhiteSpace(StartupNxmLink) ? "none" : "present")}");

                if (!string.IsNullOrWhiteSpace(StartupNxmLink))
                {
                    var nxm = StartupNxmLink;
                    StartupNxmLink = null;
                    await shell.HandleNxmLinkAsync(nxm);
                }
            }
            catch (Exception exception)
            {
                logger.Error("Startup initialization failed", exception);
            }
        };

        base.OnFrameworkInitializationCompleted();
    }

    private static class NativeMethods
    {
        [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        internal static extern int SetCurrentProcessExplicitAppUserModelID(string appId);
    }
}
