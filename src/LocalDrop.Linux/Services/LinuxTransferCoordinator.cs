using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.Threading;
using LocalDrop.Core.Discovery;
using LocalDrop.Core.Models;
using LocalDrop.Core.Security;
using LocalDrop.Core.Server;
using LocalDrop.Core.Storage;
using LocalDrop.Core.Transfer;
using LocalDrop.Linux.Helpers;
using LocalDrop.Linux.ViewModels;
using LocalDrop.Linux.Views;

namespace LocalDrop.Linux.Services;

public enum LinuxNavTab
{
    Send,
    Transfers,
    Receive,
    WebShare,
    Settings
}

public sealed class LinuxTransferCoordinator : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, TransferCardViewModel> _transferCards = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string[]> _pendingPaths = new();
    private readonly SemaphoreSlim _approvalLock = new(1, 1);

    private Window? _mainWindow;
    private bool _disposed;

    public LinuxTransferCoordinator(
        SettingsService settingsService,
        CertificateService certificateService,
        LanDiscoveryService discoveryService,
        LocalTransferServer transferServer,
        AdaptiveTransferClient transferClient,
        LinuxTrayService trayService,
        LinuxDesktopIntegrationService desktopIntegrationService)
    {
        SettingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        CertificateService = certificateService ?? throw new ArgumentNullException(nameof(certificateService));
        DiscoveryService = discoveryService ?? throw new ArgumentNullException(nameof(discoveryService));
        TransferServer = transferServer ?? throw new ArgumentNullException(nameof(transferServer));
        TransferClient = transferClient ?? throw new ArgumentNullException(nameof(transferClient));
        TrayService = trayService ?? throw new ArgumentNullException(nameof(trayService));
        DesktopIntegrationService = desktopIntegrationService ?? throw new ArgumentNullException(nameof(desktopIntegrationService));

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
    public LinuxTrayService TrayService { get; }
    public LinuxDesktopIntegrationService DesktopIntegrationService { get; }

    public ObservableCollection<PeerInfo> Peers { get; } = new();
    public ObservableCollection<TransferCardViewModel> Transfers { get; } = new();
    public ObservableCollection<TransferHistoryItem> History { get; } = new();

    public bool IsServerRunning => TransferServer.IsRunning;
    public int ServerPort => TransferServer.BoundPort > 0 ? TransferServer.BoundPort : SettingsService.Current.Port;
    public string ListeningUrl => $"https://{NetworkHelper.GetPreferredLanIpAddress()}:{ServerPort}";
    public string LocalFingerprint => CertificateService.FormattedFingerprint;
    public string? ServerStartupError { get; private set; }

    public event Action? StateChanged;
    public event Action<LinuxNavTab>? NavigationRequested;
    public event Action<string[]>? PathsQueued;
    public event Action<string, string, string>? StatusNotificationRequested;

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
            Notify("Błąd serwera odbioru", ServerStartupError, "#EF4444");
        }

        try
        {
            await DiscoveryService.StartAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Notify("Ostrzeżenie wykrywania LAN", $"Wykrywanie UDP napotkało problem: {ex.Message}", "#F59E0B");
        }

        RefreshPeersSnapshot(DiscoveryService.GetPeers());
        TrayService.UpdateTooltip($"Local Drop — {SettingsService.Current.Alias} (:{ServerPort})");
        RaiseStateChanged();
    }

    public void QueueIncomingPaths(string[] paths)
    {
        if (paths is null || paths.Length == 0)
        {
            RunOnUi(() => TrayService.ShowMainWindow());
            return;
        }

        _pendingPaths.Enqueue(paths);
        RunOnUi(() =>
        {
            TrayService.ShowMainWindow();
            NavigationRequested?.Invoke(LinuxNavTab.Send);
            PathsQueued?.Invoke(paths);
        });
    }

    public string[][] DrainQueuedPaths()
    {
        var items = new List<string[]>();
        while (_pendingPaths.TryDequeue(out string[]? batch))
        {
            items.Add(batch);
        }

        return [.. items];
    }

    public void RequestNavigate(LinuxNavTab tab)
    {
        RunOnUi(() => NavigationRequested?.Invoke(tab));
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
            Notify("Błąd odświeżania LAN", ex.Message, "#F59E0B");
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
            Notify("Brak plików", "Dodaj co najmniej jeden plik lub folder do wysłania.", "#F59E0B");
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
            Notify("Błąd przygotowania plików", ex.Message, "#EF4444");
            return;
        }

        TransferSessionState session = TransferClient.CreateOutgoingSession(manifest, fileMap);
        var card = new TransferCardViewModel(
            session,
            TransferDirection.Sending,
            targetPeer.Alias,
            clampedWorkers);
        _transferCards[session.SessionId] = card;

        RunOnUi(() =>
        {
            Transfers.Insert(0, card);
            NavigationRequested?.Invoke(LinuxNavTab.Transfers);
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

            Notify(
                "Transfer zakończony",
                $"Wysłano {manifest.Files.Count} plik(ów) do {targetPeer.Alias} (SHA-256 zweryfikowany).",
                "#10B981");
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

            Notify("Transfer anulowany", $"Anulowano wysyłanie do {targetPeer.Alias}.", "#F59E0B");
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

            Notify("Błąd transferu", ex.Message, "#EF4444");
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
            TrayService.UpdateTooltip($"Local Drop — {SettingsService.Current.Alias} (:{ServerPort})");
            RaiseStateChanged();
            return true;
        }
        catch (Exception ex)
        {
            ServerStartupError = $"Nie udało się uruchomić serwera na porcie {newPort}: {ex.Message}";
            Notify("Błąd restartu serwera", ex.Message, "#EF4444");
            RaiseStateChanged();
            return false;
        }
    }

    public void ApplyTheme(string theme)
    {
        RunOnUi(() =>
        {
            if (Application.Current is not null)
            {
                Application.Current.RequestedThemeVariant =
                    string.Equals(theme, "Light", StringComparison.OrdinalIgnoreCase)
                        ? ThemeVariant.Light
                        : ThemeVariant.Dark;
            }
        });
    }

    public void Notify(string title, string message, string accentHex = "#3B82F6")
    {
        RunOnUi(() => StatusNotificationRequested?.Invoke(title, message, accentHex));
    }

    private async Task<IncomingTransferDecision> HandleIncomingTransferApprovalAsync(
        IncomingTransferRequest request,
        CancellationToken ct)
    {
        await _approvalLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ct.IsCancellationRequested)
            {
                return new IncomingTransferDecision(false, false, "Żądanie anulowane.");
            }

            IncomingTransferDecision decision = await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (ct.IsCancellationRequested)
                {
                    return new IncomingTransferDecision(false, false, "Żądanie anulowane.");
                }

                TrayService.ShowMainWindow();
                var dialog = new IncomingTransferWindow(request, SettingsService.Current.RequirePin);

                using CancellationTokenRegistration reg = ct.Register(() =>
                    Dispatcher.UIThread.Post(() =>
                    {
                        try
                        {
                            dialog.Close(false);
                        }
                        catch
                        {
                            // Ignore close race.
                        }
                    }));

                bool? result = _mainWindow is not null
                    ? await dialog.ShowDialog<bool?>(_mainWindow)
                    : null;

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
            _approvalLock.Release();
        }
    }

    private async Task<string?> PromptPinOnUiAsync(PeerInfo targetPeer, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return null;
        }

        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (ct.IsCancellationRequested || _mainWindow is null)
            {
                return null;
            }

            var dialog = new PinPromptWindow(targetPeer);
            using CancellationTokenRegistration reg = ct.Register(() =>
                Dispatcher.UIThread.Post(() =>
                {
                    try
                    {
                        dialog.Close(false);
                    }
                    catch
                    {
                        // Ignore close race.
                    }
                }));

            bool? ok = await dialog.ShowDialog<bool?>(_mainWindow);
            return ok == true ? dialog.EnteredPin : null;
        });
    }

    private void OnPeersChanged(IReadOnlyList<PeerInfo> peers) => RefreshPeersSnapshot(peers);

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
                Notify(
                    "Odebrano pliki",
                    $"{item.PeerAlias}: {item.FileCount} plik(ów) ({ByteFormatHelper.FormatBytes(item.TotalBytes)})",
                    "#10B981");
            }
            else
            {
                Notify(
                    "Błąd odbioru",
                    item.ErrorMessage ?? "Weryfikacja odebranego transferu nie powiodła się.",
                    "#EF4444");
            }
        });
    }

    private void RaiseStateChanged() => RunOnUi(() => StateChanged?.Invoke());

    private static void RunOnUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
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
        TrayService.Dispose();
        _approvalLock.Dispose();
    }
}
