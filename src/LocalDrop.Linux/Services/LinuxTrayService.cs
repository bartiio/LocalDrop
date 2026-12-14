using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using LocalDrop.Core.Storage;

namespace LocalDrop.Linux.Services;

/// <summary>
/// Manages the Linux system tray icon using Avalonia's native <see cref="TrayIcon"/>
/// (StatusNotifierItem / AppIndicator on Linux Mint).
/// </summary>
public sealed class LinuxTrayService : IDisposable
{
    private readonly SettingsService _settingsService;
    private TrayIcon? _trayIcon;
    private Window? _hostWindow;
    private Action? _onOpenRequested;
    private Action? _onQuickWebShareRequested;
    private Action? _onExitRequested;
    private bool _isExplicitExit;
    private bool _disposed;

    public LinuxTrayService(SettingsService settingsService)
    {
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
    }

    public void Initialize(
        Window hostWindow,
        Action onOpenRequested,
        Action onQuickWebShareRequested,
        Action onExitRequested)
    {
        ArgumentNullException.ThrowIfNull(hostWindow);
        _hostWindow = hostWindow;
        _onOpenRequested = onOpenRequested;
        _onQuickWebShareRequested = onQuickWebShareRequested;
        _onExitRequested = onExitRequested;

        _hostWindow.Closing -= OnHostWindowClosing;
        _hostWindow.Closing += OnHostWindowClosing;

        if (_trayIcon is not null)
        {
            return;
        }

        var menu = new NativeMenu();

        var openItem = new NativeMenuItem("Otwórz Local Drop");
        openItem.Click += (_, _) => _onOpenRequested?.Invoke();

        var webShareItem = new NativeMenuItem("Szybkie udostępnianie QR");
        webShareItem.Click += (_, _) => _onQuickWebShareRequested?.Invoke();

        var exitItem = new NativeMenuItem("Zakończ");
        exitItem.Click += (_, _) => RequestExit();

        menu.Items.Add(openItem);
        menu.Items.Add(webShareItem);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(exitItem);

        _trayIcon = new TrayIcon
        {
            Icon = LoadWindowIcon(),
            ToolTipText = "Local Drop — Gotowy w sieci LAN",
            Menu = menu,
            IsVisible = true
        };
        _trayIcon.Clicked += (_, _) => _onOpenRequested?.Invoke();

        if (Application.Current is not null)
        {
            var icons = TrayIcon.GetIcons(Application.Current) ?? new TrayIcons();
            icons.Add(_trayIcon);
            TrayIcon.SetIcons(Application.Current, icons);
        }
    }

    public static WindowIcon? LoadWindowIcon()
    {
        foreach (string assetUri in new[]
        {
            "avares://LocalDrop/Assets/app.ico",
            "avares://LocalDrop/Assets/logo.png"
        })
        {
            try
            {
                var uri = new Uri(assetUri);
                if (AssetLoader.Exists(uri))
                {
                    using Stream stream = AssetLoader.Open(uri);
                    return new WindowIcon(stream);
                }
            }
            catch
            {
                // Ignore and try fallback.
            }
        }

        return null;
    }

    public static Bitmap? LoadLogoBitmap()
    {
        try
        {
            var uri = new Uri("avares://LocalDrop/Assets/logo.png");
            if (AssetLoader.Exists(uri))
            {
                using Stream stream = AssetLoader.Open(uri);
                return new Bitmap(stream);
            }
        }
        catch
        {
            // Ignore missing logo.
        }

        return null;
    }

    public void UpdateTooltip(string tooltipText)
    {
        if (_trayIcon is null || _disposed)
        {
            return;
        }

        string safeText = string.IsNullOrWhiteSpace(tooltipText)
            ? "Local Drop"
            : tooltipText;

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_trayIcon is not null && !_disposed)
            {
                _trayIcon.ToolTipText = safeText;
            }
        });
    }

    public void ShowMainWindow()
    {
        if (_hostWindow is null)
        {
            return;
        }

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (!_hostWindow.IsVisible)
            {
                _hostWindow.Show();
            }

            if (_hostWindow.WindowState == WindowState.Minimized)
            {
                _hostWindow.WindowState = WindowState.Normal;
            }

            _hostWindow.Activate();
            _hostWindow.Focus();
        });
    }

    public void RequestExit()
    {
        _isExplicitExit = true;
        _onExitRequested?.Invoke();
    }

    private void OnHostWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (!_isExplicitExit)
        {
            if (_settingsService.Current.MinimizeToTray)
            {
                e.Cancel = true;
                _hostWindow?.Hide();
                UpdateTooltip("Local Drop — Działa w tle (zasobnik)");
            }
            else
            {
                e.Cancel = true;
                RequestExit();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_hostWindow is not null)
        {
            _hostWindow.Closing -= OnHostWindowClosing;
        }

        if (_trayIcon is not null)
        {
            _trayIcon.IsVisible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
    }
}
