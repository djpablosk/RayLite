using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using RayLite.Models;
using RayLite.Services;
using RayLite.ViewModels;

namespace RayLite;

public partial class App : Application
{
    private const string MutexName = "RayLite_SingleInstance_Mutex";

    private Mutex? _mutex;
    private bool _ownsMutex;
    private HotKeyManager? _hotKeys;
    private TrayIcon? _tray;
    private MainWindow? _mainWindow;
    private MainViewModel? _viewModel;
    private SettingsWindow? _settingsWindow;
    private IndexManager? _index;
    private FrecencyStore? _frecency;
    private AppSettings _settings = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _mutex = new Mutex(true, MutexName, out bool createdNew);
        _ownsMutex = createdNew;
        if (!createdNew)
        {
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;

        // Explicit culture initialization (must run before any WPF element is created).
        var culture = System.Globalization.CultureInfo.GetCultureInfo("en-US");
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = culture;
        System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = culture;
        System.Threading.Thread.CurrentThread.CurrentCulture = culture;
        System.Threading.Thread.CurrentThread.CurrentUICulture = culture;
        FrameworkElement.LanguageProperty.OverrideMetadata(
            typeof(FrameworkElement),
            new FrameworkPropertyMetadata(System.Windows.Markup.XmlLanguage.GetLanguage("en-US")));

        _settings = SettingsService.Load();
        // The Run key is the source of truth (the installer's startup task writes it); refresh the path in case the app moved.
        try { _settings.RunOnStartup = StartupManager.IsEnabled(); if (_settings.RunOnStartup) StartupManager.Apply(true); }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or System.Security.SecurityException) { LogError(ex); }

        _frecency = FrecencyStore.Load();
        var engine = new SearchEngine { Frecency = _frecency };
        _index = new IndexManager(engine);

        var viewModel = new MainViewModel(engine, _frecency)
        {
            AlwaysLaunchNewInstance = _settings.AlwaysLaunchNewInstance
        };
        _viewModel = viewModel;
        _mainWindow = new MainWindow(viewModel);
        _mainWindow.Prewarm();

        _index.IndexUpdated += () => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_mainWindow is { IsVisible: true }) viewModel.Refresh();
        }));

        _hotKeys = new HotKeyManager();
        _hotKeys.HotKeyPressed += OnHotKeyPressed;
        if (!_hotKeys.TryRegister(_settings.Hotkey, out string error))
        {
            MessageBox.Show(
                error + "\n\nOpen Settings from the tray icon to choose a different hotkey.",
                "RayLite", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        _tray = new TrayIcon(_hotKeys);
        _tray.OpenRequested += () => _mainWindow?.ShowLauncher();
        _tray.SettingsRequested += ShowSettings;
        _tray.RebuildRequested += () => _index?.RebuildAsync(_settings.Clone());
        _tray.UpdateRequested += () => _ = ShowUpdateCheckFromTrayAsync();
        _tray.ExitRequested += () => Shutdown();

        // The "Settings" built-in command opens the same window as the tray menu.
        SystemCommandService.SettingsRequested = ShowSettings;

        _index.RebuildAsync(_settings.Clone());
        MemoryTrimmer.ScheduleTrim();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _frecency?.Flush();
        _tray?.Dispose();
        _hotKeys?.Dispose();
        if (_mutex != null)
        {
            if (_ownsMutex) _mutex.ReleaseMutex();
            _mutex.Dispose();
        }
        base.OnExit(e);
    }

    /// <summary>
    /// The launcher can always be hidden with the hotkey; showing it is skipped while a fullscreen app/game/video
    /// has the foreground (checked only at this exact moment: no timers, no hooks).
    /// </summary>
    private void OnHotKeyPressed()
    {
        if (_mainWindow == null) return;

        if (_mainWindow.IsVisible)
        {
            _mainWindow.HideLauncher();
            return;
        }

        if (_settings.IgnoreFullscreen && FullscreenDetector.IsFullscreenAppActive()) return;

        _mainWindow.ShowLauncher();
    }

    private void ShowSettings()
    {
        _mainWindow?.HideLauncher();

        if (_settingsWindow != null)
        {
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(_settings, ApplySettings, async () => (await CheckForUpdatesAsync()).Message);
        _settingsWindow.Closed += (_, _) =>
        {
            _settingsWindow = null;
            MemoryTrimmer.ScheduleTrim();
        };
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    /// <summary>Applies and persists new settings. Returns an error message, or null on success.</summary>
    private string? ApplySettings(AppSettings updated)
    {
        string previousHotkey = _settings.Hotkey;
        bool hotkeyChanged = !string.Equals(updated.Hotkey, previousHotkey, StringComparison.OrdinalIgnoreCase);

        if (hotkeyChanged && _hotKeys != null && !_hotKeys.TryRegister(updated.Hotkey, out string error))
        {
            _hotKeys.TryRegister(previousHotkey, out _);
            return error;
        }

        try
        {
            StartupManager.Apply(updated.RunOnStartup);
            SettingsService.Save(updated);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
        {
            if (hotkeyChanged) _hotKeys?.TryRegister(previousHotkey, out _);
            return "Could not save settings: " + ex.Message;
        }

        _settings = updated;
        if (_viewModel != null) _viewModel.AlwaysLaunchNewInstance = updated.AlwaysLaunchNewInstance;
        _index?.RebuildAsync(updated.Clone());
        return null;
    }

    /// <summary>
    /// Queries GitHub on demand. A newer release asks before opening the release page in the browser.
    /// Returns the result and the message to show to the user.
    /// </summary>
    private async Task<(UpdateCheckResult Result, string Message)> CheckForUpdatesAsync()
    {
        UpdateCheckResult result = await UpdateChecker.CheckAsync();
        string message;

        switch (result.State)
        {
            case UpdateState.Newer:
                message = $"RayLite {result.LatestVersion} is available (you have {result.CurrentVersion}).";
                if (MessageBox.Show(
                        message + "\n\nOpen the release page in your browser?",
                        "RayLite update", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
                {
                    OpenReleasePage(result.ReleaseUrl);
                }
                break;

            case UpdateState.UpToDate:
                message = $"You're on the latest version ({result.CurrentVersion}).";
                break;

            default:
                message = "Could not check for updates: " + result.Error;
                break;
        }

        return (result, message);
    }

    private async Task ShowUpdateCheckFromTrayAsync()
    {
        try
        {
            var (result, message) = await CheckForUpdatesAsync();
            // A newer release has already been offered in its own dialog; otherwise show the outcome.
            if (result.State != UpdateState.Newer)
                MessageBox.Show(message, "RayLite", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            LogError(ex);
        }
    }

    private static void OpenReleasePage(string? url)
    {
        // Only open GitHub links returned by the API, never arbitrary text.
        if (url == null || !url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)) return;

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            LogError(ex);
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogError(e.Exception);
        e.Handled = true; // keep the tray app alive
    }

    internal static void LogError(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(SettingsService.FolderPath);
            File.AppendAllText(
                Path.Combine(SettingsService.FolderPath, "error.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (Exception logEx) when (logEx is IOException or UnauthorizedAccessException) { }
    }
}
