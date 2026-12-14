using System.Net;
using System.Text;
using BetterLocalSend.Core.Discovery;
using BetterLocalSend.Core.Models;
using BetterLocalSend.Core.Security;
using BetterLocalSend.Core.Storage;
using Xunit;

namespace BetterLocalSend.Core.Tests;

public sealed class DiscoveryTests
{
    [Fact]
    public void SerializeAndDeserializeAnnouncement_RoundTripsAndHandlesMalformedData()
    {
        var original = new DiscoveryAnnouncement(
            deviceId: "peer-abc-123",
            alias: "Workstation-A",
            port: 53318,
            osName: "Windows",
            fingerprint: "aa:bb:cc:dd",
            protocolVersion: "1.0",
            isLeaving: false);

        byte[] bytes = LanDiscoveryService.SerializeAnnouncement(original);
        DiscoveryAnnouncement? decoded = LanDiscoveryService.DeserializeAnnouncement(bytes);

        Assert.NotNull(decoded);
        Assert.Equal(original.DeviceId, decoded!.DeviceId);
        Assert.Equal(original.Alias, decoded.Alias);
        Assert.Equal(original.Port, decoded.Port);
        Assert.Equal(original.OsName, decoded.OsName);
        Assert.Equal(original.Fingerprint, decoded.Fingerprint);
        Assert.Equal(original.ProtocolVersion, decoded.ProtocolVersion);
        Assert.Equal(original.IsLeaving, decoded.IsLeaving);

        // Malformed / empty payloads return null without throwing
        Assert.Null(LanDiscoveryService.DeserializeAnnouncement(ReadOnlySpan<byte>.Empty));
        Assert.Null(LanDiscoveryService.DeserializeAnnouncement("{not valid json"u8));
        Assert.Null(LanDiscoveryService.DeserializeAnnouncement(Encoding.UTF8.GetBytes("null")));
        Assert.Null(LanDiscoveryService.DeserializeAnnouncement(new byte[] { 0xFF, 0x00, 0xFE }));
    }

    [Fact]
    public async Task ProcessAnnouncement_PopulatesPeerInfo_AppliesTrust_IgnoresSelf_AndRemovesOnLeaving()
    {
        await using var sandbox = new TestSandbox();
        var settings = new SettingsService(sandbox.ServerAppDataDir);
        settings.Current.DeviceId = "self-device-001";
        settings.Save();
        settings.TrustDevice("trusted-peer-01", "TrustedPhone");

        var certs = new CertificateService(sandbox.ServerAppDataDir);
        await using var discovery = new LanDiscoveryService(settings, certs, udpPort: 0);

        int peersChangedCount = 0;
        discovery.PeersChanged += _ => Interlocked.Increment(ref peersChangedCount);

        // 1. Self announcement is ignored
        PeerInfo? selfResult = discovery.ProcessAnnouncement(
            new DiscoveryAnnouncement("self-device-001", "Me", 53318, "Windows", "AABB"),
            IPAddress.Parse("192.168.1.10"));
        Assert.Null(selfResult);
        Assert.Empty(discovery.GetPeers());

        // 2. Empty DeviceId is ignored
        Assert.Null(discovery.ProcessAnnouncement(
            new DiscoveryAnnouncement("", "NoId", 53318, "Windows", "AABB"),
            IPAddress.Parse("192.168.1.11")));

        // 3. Trusted peer announcement
        DateTimeOffset seenAt = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);
        PeerInfo? trustedPeer = discovery.ProcessAnnouncement(
            new DiscoveryAnnouncement("trusted-peer-01", "Phone", 53318, "Android", "aa:bb:cc:dd"),
            IPAddress.Parse("192.168.1.25"),
            seenAt);

        Assert.NotNull(trustedPeer);
        Assert.Equal("trusted-peer-01", trustedPeer!.DeviceId);
        Assert.Equal("Phone", trustedPeer.Alias);
        Assert.Equal("192.168.1.25", trustedPeer.IpAddress);
        Assert.Equal(53318, trustedPeer.Port);
        Assert.Equal("Android", trustedPeer.OsName);
        Assert.Equal("AABBCCDD", trustedPeer.Fingerprint);
        Assert.Equal(seenAt, trustedPeer.LastSeen);
        Assert.True(trustedPeer.IsTrusted);

        // 4. Untrusted peer announcement (also checks IPv4-mapped IPv6 normalization)
        PeerInfo? untrustedPeer = discovery.ProcessAnnouncement(
            new DiscoveryAnnouncement("guest-peer-02", "GuestLaptop", 54000, "Linux", "1122"),
            IPAddress.Parse("::ffff:192.168.1.30"),
            seenAt);

        Assert.NotNull(untrustedPeer);
        Assert.False(untrustedPeer!.IsTrusted);
        Assert.Equal("192.168.1.30", untrustedPeer.IpAddress);
        Assert.Equal(2, discovery.GetPeers().Count);

        // 5. Trusting dynamically updates peer state via SettingsChanged -> RefreshTrustStates
        settings.TrustDevice("guest-peer-02", "GuestLaptop");
        PeerInfo refreshedGuest = Assert.Single(discovery.GetPeers(), p => p.DeviceId == "guest-peer-02");
        Assert.True(refreshedGuest.IsTrusted);

        // 6. Leaving packet removes peer and raises PeersChanged
        int beforeLeaveEvents = Volatile.Read(ref peersChangedCount);
        PeerInfo? leaveResult = discovery.ProcessAnnouncement(
            new DiscoveryAnnouncement("guest-peer-02", "GuestLaptop", 54000, "Linux", "1122", isLeaving: true),
            IPAddress.Parse("192.168.1.30"));

        Assert.Null(leaveResult);
        Assert.True(Volatile.Read(ref peersChangedCount) > beforeLeaveEvents);
        PeerInfo remaining = Assert.Single(discovery.GetPeers());
        Assert.Equal("trusted-peer-01", remaining.DeviceId);
    }

    [Fact]
    public async Task PruneExpiredPeers_RemovesExpiredPeersAndRetainsFreshPeers()
    {
        await using var sandbox = new TestSandbox();
        var settings = new SettingsService(sandbox.ServerAppDataDir);
        var certs = new CertificateService(sandbox.ServerAppDataDir);

        var timeout = TimeSpan.FromMilliseconds(150);
        await using var discovery = new LanDiscoveryService(settings, certs, udpPort: 0, peerTimeout: timeout);

        DateTimeOffset t0 = DateTimeOffset.UtcNow;
        discovery.ProcessAnnouncement(
            new DiscoveryAnnouncement("stale-peer", "Stale", 53318, "Windows", "AAAA"),
            IPAddress.Parse("10.0.0.1"),
            t0);

        discovery.ProcessAnnouncement(
            new DiscoveryAnnouncement("fresh-peer", "Fresh", 53318, "Windows", "BBBB"),
            IPAddress.Parse("10.0.0.2"),
            t0 + TimeSpan.FromMilliseconds(100));

        // At t0 + 200ms: stale-peer age is 200ms (> 150ms -> pruned); fresh-peer age is 100ms (<= 150ms -> kept)
        int pruned = discovery.PruneExpiredPeers(t0 + TimeSpan.FromMilliseconds(200));

        Assert.Equal(1, pruned);
        PeerInfo surviving = Assert.Single(discovery.GetPeers());
        Assert.Equal("fresh-peer", surviving.DeviceId);

        // Advance past fresh-peer timeout
        int prunedSecond = discovery.PruneExpiredPeers(t0 + TimeSpan.FromMilliseconds(300));
        Assert.Equal(1, prunedSecond);
        Assert.Empty(discovery.GetPeers());
    }
}
