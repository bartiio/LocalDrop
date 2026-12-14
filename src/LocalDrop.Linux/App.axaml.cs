using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using LocalDrop.Core.Discovery;
using LocalDrop.Core.Security;
using LocalDrop.Core.Server;
using LocalDrop.Core.Storage;
using LocalDrop.Core.Transfer;
using LocalDrop.Linux.Services;
using LocalDrop.Linux.ViewModels;

namespace LocalDrop.Linux;

public partial class App : Application
{
    private LinuxSingleInstanceService? _singleInstance;
    private LinuxTransferCoordinator? _coordinator;
    private bool _shuttingDown;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override async void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            string[] args = desktop.Args ?? [];
            _singleInstance = new LinuxSingleInstanceService();
            if (!_singleInstance.TryAcquireOrForwardArgs(args))
            {
                desktop.Shutdown(0);
                return;
            }

            var settingsService = new SettingsService();
            var certificateService = new CertificateService();
            var discoveryService = new LanDiscoveryService(settingsService, certificateService);
            var transferServer = new LocalTransferServer(settingsService, certificateService);
            var transferClient = new AdaptiveTransferClient(certificateService);
            var trayService = new LinuxTrayService(settingsService);
            var desktopIntegration = new LinuxDesktopIntegrationService();

            _coordinator = new LinuxTransferCoordinator(
                settingsService,
                certificateService,
                discoveryService,
                transferServer,
                transferClient,
                trayService,
                desktopIntegration);

            string[] startupPaths = LinuxSingleInstanceService.ParseArgsToPaths(args);
            if (startupPaths.Length > 0)
            {
                _coordinator.QueueIncomingPaths(startupPaths);
            }

            var mainVm = new MainWindowViewModel(_coordinator);
            var mainWindow = new MainWindow(mainVm);
            desktop.MainWindow = mainWindow;
            desktop.ShutdownMode = Avalonia.Controls.ShutdownMode.OnExplicitShutdown;

            _coordinator.AttachMainWindow(mainWindow);

            trayService.Initialize(
                mainWindow,
                onOpenRequested: () => trayService.ShowMainWindow(),
                onQuickWebShareRequested: () =>
                {
                    trayService.ShowMainWindow();
                    _coordinator.RequestNavigate(LinuxNavTab.WebShare);
                },
                onExitRequested: () => Avalonia.Threading.Dispatcher.UIThread.Post(async () => await ExitApplicationAsync(desktop)));

            mainWindow.Show();

            _singleInstance.StartPipeServer(paths => _coordinator.QueueIncomingPaths(paths));
            desktop.Exit += OnDesktopExit;

            await _coordinator.StartAsync();
        }

        base.OnFrameworkInitializationCompleted();
    }

    private async Task ExitApplicationAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (_shuttingDown)
        {
            return;
        }

        _shuttingDown = true;
        try
        {
            if (_coordinator is not null)
            {
                await _coordinator.DisposeAsync();
            }
        }
        catch
        {
            // Ignore shutdown errors.
        }
        finally
        {
            _singleInstance?.Dispose();
            desktop.Shutdown(0);
        }
    }

    private void OnDesktopExit(object? sender, ControlledApplicationLifetimeExitEventArgs e)
    {
        if (!_shuttingDown && _coordinator is not null)
        {
            _shuttingDown = true;
            try
            {
                _coordinator.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch
            {
                // Best-effort cleanup.
            }
        }

        _singleInstance?.Dispose();
    }
}
