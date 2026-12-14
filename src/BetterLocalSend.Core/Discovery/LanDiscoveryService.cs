using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using BetterLocalSend.Core.Models;
using BetterLocalSend.Core.Security;
using BetterLocalSend.Core.Storage;

namespace BetterLocalSend.Core.Discovery;

public sealed class DiscoveryAnnouncement
{
    public DiscoveryAnnouncement()
    {
    }

    public DiscoveryAnnouncement(
        string deviceId,
        string alias,
        int port,
        string osName,
        string fingerprint,
        string protocolVersion = "1.0",
        bool isLeaving = false)
    {
        DeviceId = deviceId;
        Alias = alias;
        Port = port;
        OsName = osName;
        Fingerprint = fingerprint;
        ProtocolVersion = protocolVersion;
        IsLeaving = isLeaving;
    }

    public string DeviceId { get; set; } = string.Empty;
    public string Alias { get; set; } = string.Empty;
    public int Port { get; set; }
    public string OsName { get; set; } = string.Empty;
    public string Fingerprint { get; set; } = string.Empty;
    public string ProtocolVersion { get; set; } = "1.0";
    public bool IsLeaving { get; set; }
}

/// <summary>
/// Discovers BetterLocalSend peers on the LAN via UDP Multicast (<c>239.255.77.77:53317</c>) and subnet broadcast.
/// </summary>
public sealed class LanDiscoveryService : IAsyncDisposable
{
    public const string MulticastAddress = "239.255.77.77";
    public const int DefaultUdpPort = 53317;
    public static readonly TimeSpan DefaultPeerTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultAnnounceInterval = TimeSpan.FromSeconds(3);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly SettingsService _settingsService;
    private readonly CertificateService _certificateService;
    private readonly int _udpPort;
    private readonly TimeSpan _peerTimeout;
    private readonly TimeSpan _announceInterval;
    private readonly ConcurrentDictionary<string, PeerInfo> _peers = new(StringComparer.Ordinal);
    private readonly Lock _lifecycleLock = new();

    private UdpClient? _udpClient;
    private CancellationTokenSource? _cts;
    private Task? _receiveTask;
    private Task? _announceTask;
    private Task? _pruneTask;
    private int _boundPort;
    private bool _started;

    public LanDiscoveryService(
        SettingsService settingsService,
        CertificateService certificateService,
        int udpPort = DefaultUdpPort,
        TimeSpan? peerTimeout = null,
        TimeSpan? announceInterval = null)
    {
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _certificateService = certificateService ?? throw new ArgumentNullException(nameof(certificateService));
        _udpPort = udpPort;
        _peerTimeout = peerTimeout ?? DefaultPeerTimeout;
        _announceInterval = announceInterval ?? DefaultAnnounceInterval;

        _settingsService.SettingsChanged += OnSettingsChanged;
    }

    public event Action<IReadOnlyList<PeerInfo>>? PeersChanged;

    public static byte[] SerializeAnnouncement(DiscoveryAnnouncement announcement)
    {
        ArgumentNullException.ThrowIfNull(announcement);
        return JsonSerializer.SerializeToUtf8Bytes(announcement, JsonOptions);
    }

    public static DiscoveryAnnouncement? DeserializeAnnouncement(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<DiscoveryAnnouncement>(data, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    public PeerInfo? ProcessAnnouncement(DiscoveryAnnouncement announcement, IPAddress senderIp, DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(announcement);
        ArgumentNullException.ThrowIfNull(senderIp);

        if (string.IsNullOrWhiteSpace(announcement.DeviceId))
        {
            return null;
        }

        string selfDeviceId = _settingsService.Current.DeviceId;
        if (string.Equals(announcement.DeviceId, selfDeviceId, StringComparison.Ordinal))
        {
            return null;
        }

        if (announcement.IsLeaving)
        {
            if (_peers.TryRemove(announcement.DeviceId, out _))
            {
                RaisePeersChanged();
            }

            return null;
        }

        IPAddress normalizedIp = senderIp.IsIPv4MappedToIPv6 ? senderIp.MapToIPv4() : senderIp;
        DateTimeOffset timestamp = now ?? DateTimeOffset.UtcNow;
        bool isTrusted = _settingsService.IsDeviceTrusted(announcement.DeviceId);
        string normalizedFingerprint = CertificateService.NormalizeFingerprint(announcement.Fingerprint);

        PeerInfo peer = _peers.AddOrUpdate(
            announcement.DeviceId,
            _ => new PeerInfo
            {
                DeviceId = announcement.DeviceId,
                Alias = string.IsNullOrWhiteSpace(announcement.Alias) ? normalizedIp.ToString() : announcement.Alias,
                IpAddress = normalizedIp.ToString(),
                Port = announcement.Port,
                OsName = announcement.OsName,
                Fingerprint = normalizedFingerprint,
                LastSeen = timestamp,
                IsTrusted = isTrusted
            },
            (_, existing) =>
            {
                existing.Alias = string.IsNullOrWhiteSpace(announcement.Alias) ? normalizedIp.ToString() : announcement.Alias;
                existing.IpAddress = normalizedIp.ToString();
                existing.Port = announcement.Port;
                existing.OsName = announcement.OsName;
                existing.Fingerprint = normalizedFingerprint;
                existing.LastSeen = timestamp;
                existing.IsTrusted = isTrusted;
                return existing;
            });

        RaisePeersChanged();
        return ClonePeer(peer);
    }

    public int PruneExpiredPeers(DateTimeOffset? now = null)
    {
        DateTimeOffset referenceTime = now ?? DateTimeOffset.UtcNow;
        int removedCount = 0;

        foreach (KeyValuePair<string, PeerInfo> kvp in _peers.ToArray())
        {
            if (referenceTime - kvp.Value.LastSeen > _peerTimeout)
            {
                if (_peers.TryRemove(kvp.Key, out _))
                {
                    removedCount++;
                }
            }
        }

        if (removedCount > 0)
        {
            RaisePeersChanged();
        }

        return removedCount;
    }

    public void RefreshTrustStates()
    {
        bool anyChanged = false;
        foreach (PeerInfo peer in _peers.Values)
        {
            bool trusted = _settingsService.IsDeviceTrusted(peer.DeviceId);
            if (peer.IsTrusted != trusted)
            {
                peer.IsTrusted = trusted;
                anyChanged = true;
            }
        }

        if (anyChanged)
        {
            RaisePeersChanged();
        }
    }

    public IReadOnlyList<PeerInfo> GetPeers()
    {
        return _peers.Values
            .Select(ClonePeer)
            .OrderByDescending(p => p.IsTrusted)
            .ThenBy(p => p.Alias, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.DeviceId, StringComparer.Ordinal)
            .ToArray();
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        UdpClient udpClient;
        CancellationTokenSource cts;

        lock (_lifecycleLock)
        {
            if (_started)
            {
                return;
            }

            udpClient = new UdpClient(AddressFamily.InterNetwork);
            udpClient.Client.ExclusiveAddressUse = false;
            udpClient.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udpClient.Client.Bind(new IPEndPoint(IPAddress.Any, _udpPort));
            udpClient.EnableBroadcast = true;

            _boundPort = ((IPEndPoint)udpClient.Client.LocalEndPoint!).Port;
            JoinMulticastGroups(udpClient);

            cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _udpClient = udpClient;
            _cts = cts;
            _started = true;

            _receiveTask = Task.Run(() => ReceiveLoopAsync(udpClient, cts.Token), CancellationToken.None);
            _announceTask = Task.Run(() => AnnounceLoopAsync(cts.Token), CancellationToken.None);
            _pruneTask = Task.Run(() => PruneLoopAsync(cts.Token), CancellationToken.None);
        }

        try
        {
            await AnnounceNowAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation during startup.
        }
        catch (SocketException)
        {
            // Continue gracefully when offline or without active multicast route.
        }
    }

    public async Task AnnounceNowAsync(CancellationToken cancellationToken = default)
    {
        await SendAnnouncementPacketAsync(isLeaving: false, cancellationToken).ConfigureAwait(false);
    }

    public async Task StopAsync()
    {
        UdpClient? udpClient;
        CancellationTokenSource? cts;
        Task? receiveTask;
        Task? announceTask;
        Task? pruneTask;

        lock (_lifecycleLock)
        {
            if (!_started)
            {
                return;
            }

            _started = false;
            udpClient = _udpClient;
            cts = _cts;
            receiveTask = _receiveTask;
            announceTask = _announceTask;
            pruneTask = _pruneTask;

            _udpClient = null;
            _cts = null;
            _receiveTask = null;
            _announceTask = null;
            _pruneTask = null;
        }

        if (udpClient is not null)
        {
            try
            {
                using var leaveCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                await SendPacketWithClientAsync(udpClient, isLeaving: true, leaveCts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort goodbye packet.
            }
        }

        try
        {
            cts?.Cancel();
        }
        catch
        {
            // Ignore CTS cancel error.
        }

        try
        {
            udpClient?.Dispose();
        }
        catch
        {
            // Ignore socket dispose error.
        }

        var tasks = new List<Task>(3);
        if (receiveTask is not null) tasks.Add(receiveTask);
        if (announceTask is not null) tasks.Add(announceTask);
        if (pruneTask is not null) tasks.Add(pruneTask);

        if (tasks.Count > 0)
        {
            try
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch
            {
                // Background loops already stopped/cancelled.
            }
        }

        cts?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        _settingsService.SettingsChanged -= OnSettingsChanged;
        await StopAsync().ConfigureAwait(false);
    }

    private void OnSettingsChanged(AppSettings _)
    {
        RefreshTrustStates();
    }

    private async Task ReceiveLoopAsync(UdpClient udpClient, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                UdpReceiveResult result = await udpClient.ReceiveAsync(ct).ConfigureAwait(false);
                DiscoveryAnnouncement? announcement = DeserializeAnnouncement(result.Buffer);
                if (announcement is not null)
                {
                    ProcessAnnouncement(announcement, result.RemoteEndPoint.Address);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }
            }
            catch
            {
                // Keep receive loop resilient to malformed datagrams.
            }
        }
    }

    private async Task AnnounceLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_announceInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await AnnounceNowAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private async Task PruneLoopAsync(CancellationToken ct)
    {
        TimeSpan interval = _peerTimeout < TimeSpan.FromSeconds(1)
            ? TimeSpan.FromMilliseconds(Math.Max(50, _peerTimeout.TotalMilliseconds / 2))
            : TimeSpan.FromSeconds(1);

        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                PruneExpiredPeers();
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private Task SendAnnouncementPacketAsync(bool isLeaving, CancellationToken cancellationToken)
    {
        UdpClient? udpClient;
        lock (_lifecycleLock)
        {
            udpClient = _udpClient;
        }

        if (udpClient is null)
        {
            return Task.CompletedTask;
        }

        return SendPacketWithClientAsync(udpClient, isLeaving, cancellationToken);
    }

    private async Task SendPacketWithClientAsync(UdpClient udpClient, bool isLeaving, CancellationToken cancellationToken)
    {
        AppSettings settings = _settingsService.Current;
        var announcement = new DiscoveryAnnouncement
        {
            DeviceId = settings.DeviceId,
            Alias = settings.Alias,
            Port = settings.Port,
            OsName = GetOsDisplayName(),
            Fingerprint = _certificateService.Fingerprint,
            ProtocolVersion = "1.0",
            IsLeaving = isLeaving
        };

        byte[] payload = SerializeAnnouncement(announcement);
        int targetPort = _udpPort == 0 ? _boundPort : _udpPort;
        if (targetPort <= 0)
        {
            return;
        }

        var targets = new HashSet<IPEndPoint>
        {
            new(IPAddress.Parse(MulticastAddress), targetPort),
            new(IPAddress.Broadcast, targetPort)
        };

        foreach (IPAddress broadcastIp in GetDirectedBroadcastAddresses())
        {
            targets.Add(new IPEndPoint(broadcastIp, targetPort));
        }

        foreach (IPEndPoint endpoint in targets)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                await udpClient.SendAsync(payload, endpoint, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                // Ignore interface-specific send errors (e.g., offline NICs).
            }
        }
    }

    private static void JoinMulticastGroups(UdpClient udpClient)
    {
        IPAddress multicastIp = IPAddress.Parse(MulticastAddress);
        bool joinedAny = false;

        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || !ni.SupportsMulticast)
                {
                    continue;
                }

                IPInterfaceProperties props = ni.GetIPProperties();
                foreach (UnicastIPAddressInformation unicast in props.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }

                    try
                    {
                        udpClient.JoinMulticastGroup(multicastIp, unicast.Address);
                        joinedAny = true;
                    }
                    catch (SocketException)
                    {
                        // Ignore per-interface join failures.
                    }
                }
            }
        }
        catch
        {
            // Fallback below.
        }

        if (!joinedAny)
        {
            try
            {
                udpClient.JoinMulticastGroup(multicastIp);
            }
            catch (SocketException)
            {
                // Allow localhost/offline operation without multicast group.
            }
        }
    }

    private static IEnumerable<IPAddress> GetDirectedBroadcastAddresses()
    {
        var results = new List<IPAddress>();
        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                IPInterfaceProperties props = ni.GetIPProperties();
                foreach (UnicastIPAddressInformation unicast in props.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || unicast.IPv4Mask is null)
                    {
                        continue;
                    }

                    byte[] ipBytes = unicast.Address.GetAddressBytes();
                    byte[] maskBytes = unicast.IPv4Mask.GetAddressBytes();
                    if (ipBytes.Length != 4 || maskBytes.Length != 4)
                    {
                        continue;
                    }

                    byte[] broadcastBytes = new byte[4];
                    for (int i = 0; i < 4; i++)
                    {
                        broadcastBytes[i] = (byte)(ipBytes[i] | ~maskBytes[i]);
                    }

                    results.Add(new IPAddress(broadcastBytes));
                }
            }
        }
        catch
        {
            // Ignore enumeration failure.
        }

        return results;
    }

    private static string GetOsDisplayName()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return "Windows";
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            return "Linux";
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return "macOS";
        }

        return RuntimeInformation.OSDescription;
    }

    private static PeerInfo ClonePeer(PeerInfo peer) => new()
    {
        DeviceId = peer.DeviceId,
        Alias = peer.Alias,
        IpAddress = peer.IpAddress,
        Port = peer.Port,
        OsName = peer.OsName,
        Fingerprint = peer.Fingerprint,
        LastSeen = peer.LastSeen,
        IsTrusted = peer.IsTrusted
    };

    private void RaisePeersChanged()
    {
        PeersChanged?.Invoke(GetPeers());
    }
}
