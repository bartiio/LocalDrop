using System.Windows;
using System.Windows.Threading;
using BetterLocalSend.App.Services;
using BetterLocalSend.App.ViewModels;
using BetterLocalSend.App.Views;
using BetterLocalSend.Core.Discovery;
using BetterLocalSend.Core.Security;
using BetterLocalSend.Core.Server;
using BetterLocalSend.Core.Storage;
using BetterLocalSend.Core.Transfer;
using Wpf.Ui;
using Wpf.Ui.Controls;

namespace BetterLocalSend.App;

public partial class App : Application
{
    private SingleInstanceService? _singleInstanceService;
    private TransferCoordinatorService? _coordinator;
    private bool _shuttingDown;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceService = new SingleInstanceService();
        if (!_singleInstanceService.TryAcquireOrForwardArgs(e.Args))
        {
            Shutdown(0);
            return;
        }

        RegisterGlobalExceptionHandlers();

        var settingsService = new SettingsService();
        var certificateService = new CertificateService();
        var discoveryService = new LanDiscoveryService(settingsService, certificateService);
        var transferServer = new LocalTransferServer(settingsService, certificateService);
        var transferClient = new AdaptiveTransferClient(certificateService);
        var trayIconService = new TrayIconService(settingsService);
        var explorerContextMenuService = new ExplorerContextMenuService();
        var snackbarService = new SnackbarService();

        _coordinator = new TransferCoordinatorService(
            settingsService,
            certificateService,
            discoveryService,
            transferServer,
            transferClient,
            trayIconService,
            explorerContextMenuService,
            snackbarService);

        string[] startupPaths = SingleInstanceService.ParseArgsToPaths(e.Args);
        if (startupPaths.Length > 0)
        {
            _coordinator.QueueIncomingPaths(startupPaths);
        }

        var pageProvider = new AppPageProvider(_coordinator);
        var mainWindowVm = new MainWindowViewModel(_coordinator);
        var mainWindow = new MainWindow(mainWindowVm, _coordinator, pageProvider);

        MainWindow = mainWindow;
        _coordinator.AttachMainWindow(mainWindow);

        trayIconService.Initialize(
            mainWindow,
            onOpenRequested: () => trayIconService.ShowMainWindow(),
            onQuickWebShareRequested: () =>
            {
                trayIconService.ShowMainWindow();
                _coordinator.RequestNavigate(typeof(WebShareView));
            },
            onExitRequested: () => Dispatcher.InvokeAsync(async () => await ExitApplicationAsync()));

        mainWindow.Show();

        _singleInstanceService.StartPipeServer(paths =>
        {
            _coordinator.QueueIncomingPaths(paths);
        });

        await _coordinator.StartAsync();
    }

    private async Task ExitApplicationAsync()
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
            // Continue shutdown cleanup.
        }
        finally
        {
            _singleInstanceService?.Dispose();
            Shutdown(0);
        }
    }

    protected override void OnExit(ExitEventArgs e)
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
                // Best-effort cleanup on exit.
            }
        }

        _singleInstanceService?.Dispose();
        base.OnExit(e);
    }

    private void RegisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        if (_coordinator is not null)
        {
            _coordinator.ShowSnackbar(
                "Nieoczekiwany błąd interfejsu",
                e.Exception.Message,
                ControlAppearance.Danger);
        }
        else
        {
            System.Windows.MessageBox.Show(
                e.Exception.Message,
                "Local Drop — Błąd",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Error);
        }
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            _coordinator?.ShowSnackbar("Błąd krytyczny", ex.Message, ControlAppearance.Danger);
        }
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        e.SetObserved();
        _coordinator?.ShowSnackbar(
            "Błąd zadania w tle",
            e.Exception.GetBaseException().Message,
            ControlAppearance.Danger);
    }
}
