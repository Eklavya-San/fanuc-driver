using Avalonia;
using Avalonia.Controls;

namespace FanucStudio.Desktop.Services;

public sealed class TrayService : IDisposable
{
    private TrayIcon? _trayIcon;
    private NativeMenuItem? _startItem;
    private NativeMenuItem? _stopItem;
    private bool _disposed;

    public bool IsSupported { get; private set; }

    public event EventHandler? OpenRequested;
    public event EventHandler? StartRequested;
    public event EventHandler? StopRequested;
    public event EventHandler? RestartRequested;
    public event EventHandler? QuitRequested;

    public void Initialize(Application application, WindowIcon? icon = null, string toolTip = "Fanuc Driver Studio")
    {
        ArgumentNullException.ThrowIfNull(application);

        if (OperatingSystem.IsLinux() &&
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")) &&
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
        {
            IsSupported = false;
            return;
        }

        try
        {
            var openItem = new NativeMenuItem("Open Studio");
            openItem.Click += (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty);

            _startItem = new NativeMenuItem("Start Collector");
            _startItem.Click += (_, _) => StartRequested?.Invoke(this, EventArgs.Empty);

            _stopItem = new NativeMenuItem("Stop Collector");
            _stopItem.Click += (_, _) => StopRequested?.Invoke(this, EventArgs.Empty);

            var restartItem = new NativeMenuItem("Restart Collector");
            restartItem.Click += (_, _) => RestartRequested?.Invoke(this, EventArgs.Empty);

            var quitItem = new NativeMenuItem("Quit");
            quitItem.Click += (_, _) => QuitRequested?.Invoke(this, EventArgs.Empty);

            var menu = new NativeMenu();
            menu.Items.Add(openItem);
            menu.Items.Add(new NativeMenuItemSeparator());
            menu.Items.Add(_startItem);
            menu.Items.Add(_stopItem);
            menu.Items.Add(restartItem);
            menu.Items.Add(new NativeMenuItemSeparator());
            menu.Items.Add(quitItem);

            var trayIcon = new TrayIcon
            {
                ToolTipText = toolTip,
                Icon = icon,
                Menu = menu,
                IsVisible = true
            };
            trayIcon.Clicked += (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty);

            TrayIcon.SetIcons(application, [trayIcon]);
            _trayIcon = trayIcon;
            IsSupported = true;
            UpdateCollectorState(isRunning: false);
        }
        catch (Exception) when (OperatingSystem.IsLinux())
        {
            IsSupported = false;
            _trayIcon = null;
        }
        catch (PlatformNotSupportedException)
        {
            IsSupported = false;
            _trayIcon = null;
        }
    }

    public void UpdateCollectorState(bool isRunning)
    {
        if (_startItem is not null)
            _startItem.IsEnabled = !isRunning;

        if (_stopItem is not null)
            _stopItem.IsEnabled = isRunning;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_trayIcon is not null)
        {
            _trayIcon.IsVisible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        IsSupported = false;
    }
}
