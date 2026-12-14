using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;
using BetterLocalSend.App.Helpers;
using BetterLocalSend.Core.Storage;
using WinForms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace BetterLocalSend.App.Services;

/// <summary>
/// Manages the Windows system tray icon (<see cref="WinForms.NotifyIcon"/>),
/// background minimize-to-tray behavior, and context menu actions.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private readonly SettingsService _settingsService;
    private WinForms.NotifyIcon? _notifyIcon;
    private Drawing.Icon? _trayDrawingIcon;
    private Window? _hostWindow;
    private Action? _onOpenRequested;
    private Action? _onQuickWebShareRequested;
    private Action? _onExitRequested;
    private bool _isExplicitExit;
    private bool _hasShownMinimizedBalloon;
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

        _trayDrawingIcon = LoadTrayDrawingIcon();

        var contextMenu = new WinForms.ContextMenuStrip();
        var openItem = new WinForms.ToolStripMenuItem("Otwórz Local Drop");
        openItem.Click += (_, _) => _onOpenRequested?.Invoke();

        var webShareItem = new WinForms.ToolStripMenuItem("Szybkie udostępnianie QR");
        webShareItem.Click += (_, _) => _onQuickWebShareRequested?.Invoke();

        var exitItem = new WinForms.ToolStripMenuItem("Zakończ");
        exitItem.Click += (_, _) => RequestExit();

        contextMenu.Items.Add(openItem);
        contextMenu.Items.Add(webShareItem);
        contextMenu.Items.Add(new WinForms.ToolStripSeparator());
        contextMenu.Items.Add(exitItem);

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _trayDrawingIcon,
            Text = "Local Drop — Gotowy w sieci LAN",
            ContextMenuStrip = contextMenu,
            Visible = true
        };

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left)
            {
                _onOpenRequested?.Invoke();
            }
        };
        _notifyIcon.DoubleClick += (_, _) => _onOpenRequested?.Invoke();
    }

    public void UpdateTooltip(string tooltipText)
    {
        if (_notifyIcon is null || _disposed)
        {
            return;
        }

        // WinForms NotifyIcon.Text has a 127-char limit in Windows.
        string safeText = string.IsNullOrWhiteSpace(tooltipText)
            ? "Local Drop"
            : (tooltipText.Length > 120 ? tooltipText[..120] : tooltipText);

        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            if (_notifyIcon is not null && !_disposed)
            {
                _notifyIcon.Text = safeText;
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

                if (!_hasShownMinimizedBalloon && _notifyIcon is not null)
                {
                    _hasShownMinimizedBalloon = true;
                    _notifyIcon.ShowBalloonTip(
                        2500,
                        "Local Drop",
                        "Aplikacja działa w tle w zasobniku systemowym.",
                        WinForms.ToolTipIcon.Info);
                }
            }
            else
            {
                e.Cancel = true;
                RequestExit();
            }
        }
    }

    private static Drawing.Icon LoadTrayDrawingIcon()
    {
        foreach (string name in new[] { "tray.ico", "app.ico", "icon.ico" })
        {
            try
            {
                var uri = new Uri($"pack://application:,,,/Assets/{name}", UriKind.Absolute);
                var info = Application.GetResourceStream(uri);
                if (info?.Stream is not null)
                {
                    using Stream s = info.Stream;
                    return new Drawing.Icon(s, new Drawing.Size(32, 32));
                }
            }
            catch
            {
                // Try next source.
            }

            try
            {
                string diskPath = Path.Combine(AppContext.BaseDirectory, "Assets", name);
                if (File.Exists(diskPath))
                {
                    return new Drawing.Icon(diskPath, new Drawing.Size(32, 32));
                }
            }
            catch
            {
                // Try next source.
            }
        }

        // Fallback: convert WPF TrayIcon ImageSource to System.Drawing.Icon
        if (IconGenerator.TrayIcon is BitmapSource bmpSource)
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmpSource));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            ms.Position = 0;
            using var bitmap = new Drawing.Bitmap(ms);
            nint hIcon = bitmap.GetHicon();
            try
            {
                using var tempIcon = Drawing.Icon.FromHandle(hIcon);
                return (Drawing.Icon)tempIcon.Clone();
            }
            finally
            {
                _ = DestroyIcon(hIcon);
            }
        }

        return Drawing.SystemIcons.Application;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(nint hIcon);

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
            if (_notifyIcon is not null)
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Dispose();
                _notifyIcon = null;
            }
        }
        catch
        {
            // Ignore tray cleanup errors during shutdown.
        }

        _trayDrawingIcon?.Dispose();
        _trayDrawingIcon = null;
    }
}
