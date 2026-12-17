using System.Threading;
using System.Windows;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;
using LucasScreentime.Logging;
using LucasScreentime.Notifications;
using LucasScreentime.Settings;
using LucasScreentime.Storage;
using LucasScreentime.Tracking;
using LucasScreentime.UI;
using LucasScreentime.Update;

namespace LucasScreentime;

public partial class App : Application
{
    private Mutex? _mutex;
    private bool _ownsMutex;
    private TrayIcon? _trayIcon;
    private ScreentimeTracker? _tracker;
    private DailyReportJob? _reportJob;
    private AutoUpdater? _updater;
    private GitHubLogUploader? _logUploader;

    // Which subsystems are currently failing. The tray icon is red while any
    // are, and goes back to normal once each has succeeded again.
    private readonly HashSet<string> _errorSources = new();
    private bool _cleanedUp;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        RegisterGlobalExceptionHandlers();

        // Windows is shutting down or the user is logging off. End the open
        // session now, synchronously, rather than relying on OnExit being reached.
        SessionEnding += (_, _) => Cleanup();

        try
        {
            _mutex = new Mutex(true, "LucasScreentime_SingleInstance", out bool isFirst);
            _ownsMutex = isFirst;
            if (!isFirst)
            {
                MessageBox.Show("Lucas Screentime is already running.",
                    "Lucas Screentime", MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }

            var settings = AppSettings.Load();
            AppLogger.Log("App started");
            if (settings.LoadError != null)
                AppLogger.Log($"Settings file could not be read, using defaults: {settings.LoadError}");

            var repo = new ScreentimeRepository();

            _tracker = new ScreentimeTracker(repo);
            _tracker.Initialize();

            var emailService = new EmailService(settings);
            _reportJob = new DailyReportJob(settings, repo, emailService, _tracker);
            _updater = new AutoUpdater(settings);
            _logUploader = new GitHubLogUploader(settings);

            System.Windows.Forms.Application.EnableVisualStyles();
            _trayIcon = new TrayIcon(_tracker);

            _trayIcon.SettingsRequested += () =>
            {
                var win = new SettingsWindow(settings, emailService, _updater);
                win.Show();
                win.Activate();
            };

            _trayIcon.ExitRequested += () =>
            {
                Cleanup();
                Shutdown();
            };

            _reportJob.OnError += _ => SetSourceError("report", true);
            _reportJob.OnSuccess += () => SetSourceError("report", false);
            _updater.OnError += _ => SetSourceError("update", true);
            _updater.OnSuccess += () => SetSourceError("update", false);
            _logUploader.OnError += ex =>
            {
                AppLogger.Log($"Log upload failed: {ex.Message}");
                SetSourceError("upload", true);
            };
            _logUploader.OnSuccess += () => SetSourceError("upload", false);

            if (settings.LoadError != null)
                SetSourceError("settings", true);

            _reportJob.Start();
            _updater.Start();
            _logUploader.Start(settings.LogUploadIntervalMinutes);

            // Only an installed copy should start with Windows; a dev build run
            // from bin/ must not register itself on the developer's machine.
            if (_updater.IsInstalled)
                Program.RegisterStartup();

            if (!settings.IsConfigured)
            {
                var win = new SettingsWindow(settings, emailService, _updater);
                win.Show();
            }
        }
        catch (Exception ex)
        {
            // Log the error before showing UI so there's a diagnostic trail.
            AppLogger.Log($"Fatal startup error: {ex}");

            MessageBox.Show(
                $"Lucas Screentime failed to start.\n\n{ex.Message}",
                "Lucas Screentime — Startup Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);

            Cleanup();
            Shutdown();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Cleanup();
        base.OnExit(e);
    }

    private void RegisterGlobalExceptionHandlers()
    {
        // A fault in a UI callback shouldn't stop tracking for the rest of the
        // day: record it, flag it on the tray icon, and keep running.
        DispatcherUnhandledException += (_, args) =>
        {
            AppLogger.Log($"Unhandled UI exception: {args.Exception}");
            SetSourceError("app", true);
            args.Handled = true;
        };

        // Fatal by this point; the log line is all that can be saved.
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            AppLogger.Log($"Unhandled exception, app is terminating: {args.ExceptionObject}");

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLogger.Log($"Unobserved task exception: {args.Exception}");
            args.SetObserved();
        };
    }

    /// <summary>
    /// Marks one subsystem as failing or recovered. Callers are timer threads,
    /// and the tray icon may only be touched from the UI thread.
    /// </summary>
    private void SetSourceError(string source, bool hasError)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (hasError) _errorSources.Add(source);
            else _errorSources.Remove(source);

            if (!_cleanedUp)
                _trayIcon?.SetError(_errorSources.Count > 0);
        });
    }

    /// <summary>
    /// Stops everything and closes the open session. Reached from tray Exit,
    /// Windows shutdown/logoff, normal exit and a failed startup, so it has to
    /// tolerate being called more than once and with only some parts created.
    /// </summary>
    private void Cleanup()
    {
        if (_cleanedUp) return;
        _cleanedUp = true;

        _reportJob?.Dispose();
        _updater?.Dispose();
        _logUploader?.Dispose();
        _tracker?.Dispose();
        _trayIcon?.Dispose();

        if (_ownsMutex)
        {
            _mutex?.ReleaseMutex();
            _ownsMutex = false;
        }
    }
}
