using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using BetterLocalSend.App.Helpers;
using BetterLocalSend.App.ViewModels;
using BetterLocalSend.App.Views;
using BetterLocalSend.Core.Discovery;
using BetterLocalSend.Core.Models;
using BetterLocalSend.Core.Security;
using BetterLocalSend.Core.Server;
using BetterLocalSend.Core.Storage;
using BetterLocalSend.Core.Transfer;
using Wpf.Ui;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace BetterLocalSend.App.Services;

/// <summary>
/// Central application coordinator connecting discovery, Kestrel HTTPS server,
/// adaptive multi-threaded P2P client, tray icon, and WPF ViewModels.
/// </summary>
public sealed class TransferCoordinatorService : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, TransferCardViewModel> _transferCards = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string[]> _pendingExplorerPaths = new();
    private readonly SemaphoreSlim _approvalDialogLock = new(1, 1);

    private Window? _mainWindow;
    private bool _disposed;

    public TransferCoordinatorService(
        SettingsService settingsService,
        CertificateService certificateService,
        LanDiscoveryService discoveryService,
        LocalTransferServer transferServer,
        AdaptiveTransferClient transferClient,
        TrayIconService trayIconService,
        ExplorerContextMenuService explorerContextMenuService,
        ISnackbarService snackbarService)
    {
        SettingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        CertificateService = certificateService ?? throw new ArgumentNullException(nameof(certificateService));
        DiscoveryService = discoveryService ?? throw new ArgumentNullException(nameof(discoveryService));
        TransferServer = transferServer ?? throw new ArgumentNullException(nameof(transferServer));
        TransferClient = transferClient ?? throw new ArgumentNullException(nameof(transferClient));
        TrayIconService = trayIconService ?? throw new ArgumentNullException(nameof(trayIconService));
        ExplorerContextMenuService = explorerContextMenuService ?? throw new ArgumentNullException(nameof(explorerContextMenuService));
        SnackbarService = snackbarService ?? throw new ArgumentNullException(nameof(snackbarService));

        DiscoveryService.PeersChanged += OnPeersChanged;
        TransferServer.OnIncomingTransferApprovalAsync = HandleIncomingTransferApprovalAsync;
        TransferServer.SessionUpdated += OnServerSessionUpdated;
        TransferServer.TransferCompleted += OnServerTransferCompleted;
    }

    public SettingsService SettingsService { get; }
    public CertificateService CertificateService { get; }
    public LanDiscoveryService DiscoveryService { get; }
    public LocalTransferServer TransferServer { get; }
    public AdaptiveTransferClient TransferClient { get; }
    public TrayIconService TrayIconService { get; }
    public ExplorerContextMenuService ExplorerContextMenuService { get; }
    public ISnackbarService SnackbarService { get; }

    public ObservableCollection<PeerInfo> Peers { get; } = new();
    public ObservableCollection<TransferCardViewModel> Transfers { get; } = new();
    public ObservableCollection<TransferHistoryItem> History { get; } = new();

    public bool IsServerRunning => TransferServer.IsRunning;
    public int ServerPort => TransferServer.BoundPort > 0 ? TransferServer.BoundPort : SettingsService.Current.Port;
    public string ListeningUrl => $"https://{NetworkHelper.GetPreferredLanIpAddress()}:{ServerPort}";
    public string LocalFingerprint => CertificateService.FormattedFingerprint;
    public string? ServerStartupError { get; private set; }

    public event Action? StateChanged;
    public event Action<Type>? NavigationRequested;
    public event Action<string[]>? PathsQueued;

    public void AttachMainWindow(Window mainWindow)
    {
        _mainWindow = mainWindow;
    }

    public async Task StartAsync()
    {
        ApplyTheme(SettingsService.Current.Theme);

        try
        {
            await TransferServer.StartAsync(SettingsService.Current.Port).ConfigureAwait(false);
            ServerStartupError = null;
        }
        catch (Exception ex)
        {
            ServerStartupError = $"Nie udało się uruchomić serwera HTTPS na porcie {SettingsService.Current.Port}: {ex.Message}";
            ShowSnackbar(
                "Błąd serwera odbioru",
                $"Port {SettingsService.Current.Port} może być zajęty lub zablokowany. Zmień port w Ustawieniach.",
                ControlAppearance.Danger);
        }

        try
        {
            await DiscoveryService.StartAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ShowSnackbar(
                "Ostrzeżenie wykrywania LAN",
                $"Wykrywanie UDP napotkało problem: {ex.Message}",
                ControlAppearance.Caution);
        }

        RefreshPeersSnapshot(DiscoveryService.GetPeers());
        TrayIconService.UpdateTooltip($"Local Drop — {SettingsService.Current.Alias} (:{ServerPort})");
        RaiseStateChanged();
    }

    public void QueueIncomingPaths(string[] paths)
    {
        if (paths is null || paths.Length == 0)
        {
            RunOnUi(() => TrayIconService.ShowMainWindow());
            return;
        }

        _pendingExplorerPaths.Enqueue(paths);
        RunOnUi(() =>
        {
            TrayIconService.ShowMainWindow();
            NavigationRequested?.Invoke(typeof(SendView));
            PathsQueued?.Invoke(paths);
        });
    }

    public string[][] DrainQueuedPaths()
    {
        var items = new List<string[]>();
        while (_pendingExplorerPaths.TryDequeue(out string[]? batch))
        {
            items.Add(batch);
        }

        return [.. items];
    }

    public void RequestNavigate(Type pageType)
    {
        RunOnUi(() => NavigationRequested?.Invoke(pageType));
    }

    public async Task RefreshDiscoveryAsync()
    {
        try
        {
            await DiscoveryService.AnnounceNowAsync().ConfigureAwait(false);
            RefreshPeersSnapshot(DiscoveryService.GetPeers());
        }
        catch (Exception ex)
        {
            ShowSnackbar("Błąd odświeżania LAN", ex.Message, ControlAppearance.Caution);
        }
    }

    public async Task SendFilesAsync(
        PeerInfo targetPeer,
        IReadOnlyList<string> sourcePaths,
        int workerCount,
        int chunkSizeMb,
        string? pin)
    {
        ArgumentNullException.ThrowIfNull(targetPeer);
        ArgumentNullException.ThrowIfNull(sourcePaths);

        if (sourcePaths.Count == 0)
        {
            ShowSnackbar("Brak plików", "Dodaj co najmniej jeden plik lub folder do wysłania.", ControlAppearance.Caution);
            return;
        }

        int clampedWorkers = Math.Clamp(workerCount, 1, 16);
        int chunkBytes = Math.Clamp(chunkSizeMb, 1, 16) * 1024 * 1024;
        AppSettings settings = SettingsService.Current;

        TransferManifest manifest;
        Dictionary<string, string> fileMap;
        try
        {
            (manifest, fileMap) = await AdaptiveTransferClient.BuildManifestAsync(
                settings.DeviceId,
                settings.Alias,
                CertificateService.Fingerprint,
                sourcePaths,
                chunkBytes,
                requirePin: !string.IsNullOrEmpty(pin)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ShowSnackbar("Błąd przygotowania plików", ex.Message, ControlAppearance.Danger);
            return;
        }

        TransferSessionState session = TransferClient.CreateOutgoingSession(manifest, fileMap);
        var card = new TransferCardViewModel(session, TransferDirection.Sending, targetPeer.Alias, clampedWorkers);
        _transferCards[session.SessionId] = card;

        RunOnUi(() =>
        {
            Transfers.Insert(0, card);
            NavigationRequested?.Invoke(typeof(TransfersView));
        });

        var options = new TransferOptions
        {
            WorkerCount = clampedWorkers,
            ChunkSizeBytes = chunkBytes,
            Pin = string.IsNullOrWhiteSpace(pin) ? null : pin,
            SenderDeviceId = settings.DeviceId,
            SenderAlias = settings.Alias,
            RequirePin = !string.IsNullOrEmpty(pin),
            OnPinRequiredAsync = PromptPinOnUiAsync
        };

        var progress = new Progress<TransferProgressSnapshot>(snapshot =>
        {
            RunOnUi(() =>
            {
                if (_transferCards.TryGetValue(session.SessionId, out TransferCardViewModel? existingCard) ||
                    _transferCards.TryGetValue(snapshot.SessionId, out existingCard))
                {
                    existingCard.ApplyProgressSnapshot(snapshot);
                }
            });
        });

        try
        {
            TransferCompleteResponse result = await TransferClient.SendAsync(
                targetPeer,
                manifest,
                fileMap,
                options,
                progress,
                session,
                session.CancellationTokenSource.Token).ConfigureAwait(false);

            RunOnUi(() =>
            {
                card.MarkCompleted(result.Verified, result.Error);
                History.Insert(0, new TransferHistoryItem(
                    session.SessionId,
                    targetPeer.Alias,
                    targetPeer.DeviceId,
                    TransferDirection.Sending,
                    manifest.Files.Count,
                    manifest.TotalBytes,
                    DateTimeOffset.UtcNow,
                    Sha256Verified: result.Verified,
                    Succeeded: result.Verified,
                    SummaryPath: sourcePaths[0],
                    ErrorMessage: result.Error));
            });

            ShowSnackbar(
                "Transfer zakończony",
                $"Wysłano {manifest.Files.Count} plik(ów) do {targetPeer.Alias} (SHA-256 zweryfikowany).",
                ControlAppearance.Success);
        }
        catch (OperationCanceledException)
        {
            RunOnUi(() =>
            {
                card.MarkCompleted(false, "Transfer anulowany przez użytkownika.");
                History.Insert(0, new TransferHistoryItem(
                    session.SessionId,
                    targetPeer.Alias,
                    targetPeer.DeviceId,
                    TransferDirection.Sending,
                    manifest.Files.Count,
                    manifest.TotalBytes,
                    DateTimeOffset.UtcNow,
                    Sha256Verified: false,
                    Succeeded: false,
                    SummaryPath: sourcePaths[0],
                    ErrorMessage: "Anulowano"));
            });

            ShowSnackbar("Transfer anulowany", $"Anulowano wysyłanie do {targetPeer.Alias}.", ControlAppearance.Caution);
        }
        catch (TransferRejectedException ex)
        {
            RunOnUi(() =>
            {
                card.MarkCompleted(false, ex.Message);
                History.Insert(0, new TransferHistoryItem(
                    session.SessionId,
                    targetPeer.Alias,
                    targetPeer.DeviceId,
                    TransferDirection.Sending,
                    manifest.Files.Count,
                    manifest.TotalBytes,
                    DateTimeOffset.UtcNow,
                    Sha256Verified: false,
                    Succeeded: false,
                    SummaryPath: sourcePaths[0],
                    ErrorMessage: ex.Message));
            });

            ShowSnackbar("Transfer odrzucony", ex.Message, ControlAppearance.Danger);
        }
        catch (Exception ex)
        {
            RunOnUi(() =>
            {
                card.MarkCompleted(false, ex.Message);
                History.Insert(0, new TransferHistoryItem(
                    session.SessionId,
                    targetPeer.Alias,
                    targetPeer.DeviceId,
                    TransferDirection.Sending,
                    manifest.Files.Count,
                    manifest.TotalBytes,
                    DateTimeOffset.UtcNow,
                    Sha256Verified: false,
                    Succeeded: false,
                    SummaryPath: sourcePaths[0],
                    ErrorMessage: ex.Message));
            });

            ShowSnackbar("Błąd transferu", ex.Message, ControlAppearance.Danger);
        }
        finally
        {
            session.Dispose();
        }
    }

    public string StartWebShare(WebShareMode mode, IReadOnlyList<string> sharedPaths, string? pin, string? inboxDirectory = null)
    {
        if (!TransferServer.IsRunning)
        {
            throw new InvalidOperationException("Serwer HTTPS nie jest uruchomiony. Sprawdź ustawienia portu.");
        }

        WebShareConfig web = TransferServer.WebShare;
        web.Mode = mode;
        web.Pin = string.IsNullOrWhiteSpace(pin) ? null : pin.Trim();
        web.Token = Guid.NewGuid().ToString("N")[..16];
        web.SharedPaths.Clear();
        web.SharedPaths.AddRange(sharedPaths.Where(p => !string.IsNullOrWhiteSpace(p)));
        web.InboxDirectory = string.IsNullOrWhiteSpace(inboxDirectory)
            ? SettingsService.Current.DownloadDirectory
            : inboxDirectory;
        web.IsActive = true;

        RaiseStateChanged();
        return $"{ListeningUrl}/?token={Uri.EscapeDataString(web.Token)}";
    }

    public void StopWebShare()
    {
        TransferServer.WebShare.IsActive = false;
        TransferServer.WebShare.Token = string.Empty;
        RaiseStateChanged();
    }

    public async Task<bool> RestartServerAsync(int newPort)
    {
        try
        {
            await TransferServer.StopAsync().ConfigureAwait(false);
            await TransferServer.StartAsync(newPort).ConfigureAwait(false);
            ServerStartupError = null;
            await DiscoveryService.AnnounceNowAsync().ConfigureAwait(false);
            TrayIconService.UpdateTooltip($"Local Drop — {SettingsService.Current.Alias} (:{ServerPort})");
            RaiseStateChanged();
            return true;
        }
        catch (Exception ex)
        {
            ServerStartupError = $"Nie udało się uruchomić serwera na porcie {newPort}: {ex.Message}";
            ShowSnackbar("Błąd zmiany portu", ServerStartupError, ControlAppearance.Danger);
            RaiseStateChanged();
            return false;
        }
    }

    public void ApplyTheme(string? themeName)
    {
        ApplicationTheme theme = string.Equals(themeName, "Light", StringComparison.OrdinalIgnoreCase)
            ? ApplicationTheme.Light
            : ApplicationTheme.Dark;

        RunOnUi(() =>
        {
            ApplicationThemeManager.Apply(theme, WindowBackdropType.Mica, updateAccent: true);
        });
    }

    public void ShowSnackbar(string title, string message, ControlAppearance appearance = ControlAppearance.Info)
    {
        RunOnUi(() =>
        {
            try
            {
                if (SnackbarService.GetSnackbarPresenter() is null)
                {
                    return;
                }

                SymbolRegular symbol = appearance switch
                {
                    ControlAppearance.Success => SymbolRegular.CheckmarkCircle24,
                    ControlAppearance.Danger => SymbolRegular.ErrorCircle24,
                    ControlAppearance.Caution => SymbolRegular.Warning24,
                    _ => SymbolRegular.Info24
                };

                SnackbarService.Show(
                    title,
                    message,
                    appearance,
                    new SymbolIcon(symbol),
                    TimeSpan.FromSeconds(4));
            }
            catch
            {
                // Avoid throwing if snackbar presenter isn't mounted yet.
            }
        });
    }

    private async Task<IncomingTransferDecision> HandleIncomingTransferApprovalAsync(
        IncomingTransferRequest request,
        CancellationToken ct)
    {
        await _approvalDialogLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null)
            {
                return new IncomingTransferDecision(false, false, "Aplikacja została zamknięta.");
            }

            IncomingTransferDecision decision = await dispatcher.InvokeAsync(() =>
            {
                if (ct.IsCancellationRequested)
                {
                    return new IncomingTransferDecision(false, false, "Żądanie anulowane.");
                }

                var dialog = new IncomingTransferDialog(request);
                if (_mainWindow is not null && _mainWindow.IsVisible)
                {
                    dialog.Owner = _mainWindow;
                }

                dialog.Loaded += (_, _) =>
                {
                    if (ct.IsCancellationRequested)
                    {
                        try
                        {
                            dialog.Close();
                        }
                        catch
                        {
                            // Ignore close race.
                        }
                    }
                };

                using CancellationTokenRegistration reg = ct.Register(() =>
                    dispatcher.InvokeAsync(() =>
                    {
                        try
                        {
                            if (dialog.IsLoaded)
                            {
                                dialog.Close();
                            }
                        }
                        catch
                        {
                            // Ignore close race.
                        }
                    }));

                if (ct.IsCancellationRequested)
                {
                    return new IncomingTransferDecision(false, false, "Żądanie anulowane.");
                }

                bool? result = dialog.ShowDialog();
                return result == true
                    ? dialog.BuildDecision()
                    : new IncomingTransferDecision(false, false, "Odrzucono przez użytkownika.");
            });

            if (decision.TrustDevice)
            {
                DiscoveryService.RefreshTrustStates();
            }

            return decision;
        }
        finally
        {
            _approvalDialogLock.Release();
        }
    }

    private async Task<string?> PromptPinOnUiAsync(PeerInfo targetPeer, CancellationToken ct)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || ct.IsCancellationRequested)
        {
            return null;
        }

        return await dispatcher.InvokeAsync(() =>
        {
            if (ct.IsCancellationRequested)
            {
                return null;
            }

            var dialog = new PinPromptDialog(targetPeer);
            if (_mainWindow is not null && _mainWindow.IsVisible)
            {
                dialog.Owner = _mainWindow;
            }

            dialog.Loaded += (_, _) =>
            {
                if (ct.IsCancellationRequested)
                {
                    try
                    {
                        dialog.Close();
                    }
                    catch
                    {
                        // Ignore close race.
                    }
                }
            };

            using CancellationTokenRegistration reg = ct.Register(() =>
                dispatcher.InvokeAsync(() =>
                {
                    try
                    {
                        if (dialog.IsLoaded)
                        {
                            dialog.Close();
                        }
                    }
                    catch
                    {
                        // Ignore close race.
                    }
                }));

            if (ct.IsCancellationRequested)
            {
                return null;
            }

            return dialog.ShowDialog() == true ? dialog.EnteredPin : null;
        });
    }

    private void OnPeersChanged(IReadOnlyList<PeerInfo> peers)
    {
        RefreshPeersSnapshot(peers);
    }

    private void RefreshPeersSnapshot(IReadOnlyList<PeerInfo> peers)
    {
        RunOnUi(() =>
        {
            Peers.Clear();
            foreach (PeerInfo peer in peers)
            {
                Peers.Add(peer);
            }
        });
    }

    private void OnServerSessionUpdated(TransferSessionState session)
    {
        RunOnUi(() =>
        {
            if (!_transferCards.TryGetValue(session.SessionId, out TransferCardViewModel? card))
            {
                card = new TransferCardViewModel(session, TransferDirection.Receiving, session.Manifest.SenderAlias);
                _transferCards[session.SessionId] = card;
                Transfers.Insert(0, card);
            }

            card.UpdateFromServerSession(session);
        });
    }

    private void OnServerTransferCompleted(TransferHistoryItem item)
    {
        RunOnUi(() =>
        {
            if (_transferCards.TryGetValue(item.SessionId, out TransferCardViewModel? card))
            {
                card.MarkCompleted(item.Succeeded, item.ErrorMessage);
            }

            History.Insert(0, item);
            RaiseStateChanged();

            if (item.Succeeded)
            {
                ShowSnackbar(
                    "Odebrano pliki",
                    $"{item.PeerAlias}: {item.FileCount} plik(ów) ({ByteFormatHelper.FormatBytes(item.TotalBytes)})",
                    ControlAppearance.Success);
            }
            else
            {
                ShowSnackbar(
                    "Błąd odbioru",
                    item.ErrorMessage ?? "Weryfikacja odebranego transferu nie powiodła się.",
                    ControlAppearance.Danger);
            }
        });
    }

    private void RaiseStateChanged()
    {
        RunOnUi(() => StateChanged?.Invoke());
    }

    private static void RunOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return;
        }

        if (dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.InvokeAsync(action);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        DiscoveryService.PeersChanged -= OnPeersChanged;
        TransferServer.SessionUpdated -= OnServerSessionUpdated;
        TransferServer.TransferCompleted -= OnServerTransferCompleted;
        TransferServer.OnIncomingTransferApprovalAsync = null;

        await DiscoveryService.DisposeAsync().ConfigureAwait(false);
        await TransferServer.DisposeAsync().ConfigureAwait(false);
        TrayIconService.Dispose();
        _approvalDialogLock.Dispose();
    }
}
