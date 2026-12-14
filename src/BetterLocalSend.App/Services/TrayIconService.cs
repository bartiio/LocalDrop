using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using BetterLocalSend.App.Helpers;
using BetterLocalSend.Core.Storage;
using Wpf.Ui.Tray.Controls;

namespace BetterLocalSend.App.Services;

/// <summary>
/// Manages the Windows system tray (<c>WPF-UI.Tray</c> <see cref="NotifyIcon"/>),
/// background minimize-to-tray behavior, and context menu actions.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private readonly SettingsService _settingsService;
    private NotifyIcon? _notifyIcon;
    private Window? _hostWindow;
    private Action? _onOpenRequested;
    private Action? _onQuickWebShareRequested;
    private Action? _onExitRequested;
    private bool _isExplicitExit;
    private bool _disposed;

    public TrayIconService(SettingsService settingsService)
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

        if (_notifyIcon is not null)
        {
            return;
        }

        var openItem = new MenuItem { Header = "Otwórz" };
        openItem.Click += (_, _) => _onOpenRequested?.Invoke();

        var webShareItem = new MenuItem { Header = "Szybkie udostępnianie QR" };
        webShareItem.Click += (_, _) => _onQuickWebShareRequested?.Invoke();

        var exitItem = new MenuItem { Header = "Zakończ" };
        exitItem.Click += (_, _) => RequestExit();

        var contextMenu = new ContextMenu();
        contextMenu.Items.Add(openItem);
        contextMenu.Items.Add(webShareItem);
        contextMenu.Items.Add(new Separator());
        contextMenu.Items.Add(exitItem);

        _notifyIcon = new NotifyIcon
        {
            Icon = IconGenerator.TrayIcon,
            TooltipText = "Local Drop — Gotowy w sieci LAN",
            MenuOnRightClick = true,
            FocusOnLeftClick = false,
            Menu = contextMenu
        };

#pragma warning disable CS8622 // Upstream Wpf.Ui.Tray 4.3.0 RoutedNotifyIconEvent nullability metadata mismatch
        _notifyIcon.LeftClick += OnTrayLeftClick;
        _notifyIcon.LeftDoubleClick += OnTrayLeftClick;
#pragma warning restore CS8622
        _notifyIcon.Register();
    }

    private void OnTrayLeftClick(NotifyIcon sender, RoutedEventArgs e)
    {
        _onOpenRequested?.Invoke();
    }

    public void UpdateTooltip(string tooltipText)
    {
        if (_notifyIcon is null || _disposed)
        {
            return;
        }

        string safeText = string.IsNullOrWhiteSpace(tooltipText)
            ? "Local Drop"
            : (tooltipText.Length > 120 ? tooltipText[..120] : tooltipText);

        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            if (_notifyIcon is not null && !_disposed)
            {
                _notifyIcon.TooltipText = safeText;
            }
        });
    }

    public void ShowMainWindow()
    {
        if (_hostWindow is null)
        {
            return;
        }

        Application.Current?.Dispatcher.InvokeAsync(() =>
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
            _hostWindow.Topmost = true;
            _hostWindow.Topmost = false;
            _hostWindow.Focus();
        });
    }

    public void RequestExit()
    {
        _isExplicitExit = true;
        _onExitRequested?.Invoke();
    }

    private void OnHostWindowClosing(object? sender, CancelEventArgs e)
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

        try
        {
            _notifyIcon?.Unregister();
        }
        catch
        {
            // Ignore tray unregister errors during shutdown.
        }
    }
}
