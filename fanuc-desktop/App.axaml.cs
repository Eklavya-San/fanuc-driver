using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using FanucStudio.Desktop.Services;
using FanucStudio.Desktop.ViewModels;
using FanucStudio.Desktop.Views;

namespace FanucStudio.Desktop;

public partial class App : Application
{
    private ConfigRepository? _configRepo;
    private TelemetryStore? _telemetryStore;
    private TelemetryClient? _telemetryClient;
    private SidecarProcessManager? _sidecar;
    private ConnectionTester? _connectionTester;
    private TrayService? _trayService;
    private MainWindowViewModel? _mainViewModel;
    private MainWindow? _mainWindow;
    private bool _quitting;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _configRepo = new ConfigRepository();
            _configRepo.EnsureInitialized();

            var settings = _configRepo.LoadSettings();
            ApplyTheme(settings.Theme);

            _telemetryStore = TelemetryStore.CreateWithDispatcherTimer();
            _telemetryClient = new TelemetryClient(_telemetryStore);
            _sidecar = new SidecarProcessManager();
            _connectionTester = new ConnectionTester();
            _trayService = new TrayService();

            _mainViewModel = new MainWindowViewModel(
                _configRepo,
                _telemetryStore,
                _telemetryClient,
                _sidecar,
                _connectionTester,
                applyTheme: ApplyTheme,
                requestQuit: () => _ = QuitAsync(desktop),
                dispatchToUi: action =>
                {
                    if (Dispatcher.UIThread.CheckAccess())
                        action();
                    else
                        Dispatcher.UIThread.Post(action);
                });

            _mainWindow = new MainWindow
            {
                DataContext = _mainViewModel
            };

            _mainWindow.Closing += (_, e) =>
            {
                if (!_quitting &&
                    _mainViewModel.Settings.MinimizeToTray &&
                    _trayService.IsSupported)
                {
                    e.Cancel = true;
                    _mainWindow.Hide();
                }
            };

            _trayService.OpenRequested += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                _mainWindow.Show();
                _mainWindow.Activate();
            });
            _trayService.StartRequested += (_, _) => _ = _mainViewModel.StartSidecarAsync();
            _trayService.StopRequested += (_, _) => _ = _mainViewModel.StopSidecarAsync();
            _trayService.RestartRequested += (_, _) => _ = _mainViewModel.RestartSidecarAsync();
            _trayService.QuitRequested += (_, _) => Dispatcher.UIThread.Post(() => _ = QuitAsync(desktop));
            _trayService.Initialize(this);

            _sidecar.StateChanged += (_, state) => Dispatcher.UIThread.Post(() =>
                _trayService.UpdateCollectorState(state is SidecarState.Running or SidecarState.Starting or SidecarState.Unresponsive));

            desktop.MainWindow = _mainWindow;
            desktop.ShutdownRequested += (_, _) =>
            {
                if (!_quitting)
                {
                    _quitting = true;
                    CleanupSync();
                }
            };

            _ = _mainViewModel.InitializeAsync();
        }

        base.OnFrameworkInitializationCompleted();
    }

    public void ApplyTheme(string? theme) =>
        RequestedThemeVariant = theme?.ToLowerInvariant() switch
        {
            "light" => ThemeVariant.Light,
            "dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default
        };

    private async Task QuitAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (_quitting)
            return;

        _quitting = true;
        try
        {
            if (_telemetryClient is not null)
                await _telemetryClient.DisposeAsync();
            if (_sidecar is not null)
                await _sidecar.DisposeAsync();
        }
        finally
        {
            _trayService?.Dispose();
            _mainViewModel?.Dispose();
            _telemetryStore?.Dispose();
            desktop.Shutdown();
        }
    }

    private void CleanupSync()
    {
        try
        {
            _telemetryClient?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
        }

        try
        {
            _sidecar?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
        }
        catch
        {
        }

        _trayService?.Dispose();
        _mainViewModel?.Dispose();
        _telemetryStore?.Dispose();
    }
}
