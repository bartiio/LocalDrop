using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BetterLocalSend.Core.Models;
using BetterLocalSend.Core.Security;
using BetterLocalSend.Core.Server;
using BetterLocalSend.Core.Storage;
using BetterLocalSend.Core.Transfer;

namespace BetterLocalSend.Core.Tests;

internal sealed class TestSandbox : IAsyncDisposable
{
    private readonly List<LocalTransferServer> _servers = [];

    public TestSandbox()
    {
        RootDir = Path.Combine(Path.GetTempPath(), "BetterLocalSend.Tests", Guid.NewGuid().ToString("N"));
        ServerAppDataDir = Path.Combine(RootDir, "ServerAppData");
        ClientAppDataDir = Path.Combine(RootDir, "ClientAppData");
        SourceDir = Path.Combine(RootDir, "Source");
        DownloadDir = Path.Combine(RootDir, "Downloads");

        Directory.CreateDirectory(ServerAppDataDir);
        Directory.CreateDirectory(ClientAppDataDir);
        Directory.CreateDirectory(SourceDir);
        Directory.CreateDirectory(DownloadDir);
    }

    public string RootDir { get; }
    public string ServerAppDataDir { get; }
    public string ClientAppDataDir { get; }
    public string SourceDir { get; }
    public string DownloadDir { get; }

    public async Task<(LocalTransferServer Server, SettingsService Settings, CertificateService Certs, PeerInfo ServerPeer)> StartServerAsync(
        Action<SettingsService>? configureSettings = null)
    {
        var settings = new SettingsService(ServerAppDataDir);
        settings.Current.DownloadDirectory = DownloadDir;
        settings.Current.Alias = "TestReceiver";
        settings.Save();

        configureSettings?.Invoke(settings);

        var certs = new CertificateService(ServerAppDataDir);
        var server = new LocalTransferServer(settings, certs);
        await server.StartAsync(portOverride: 0, listenAddress: IPAddress.Loopback);
        _servers.Add(server);

        var peer = new PeerInfo
        {
            DeviceId = settings.Current.DeviceId,
            Alias = settings.Current.Alias,
            IpAddress = "127.0.0.1",
            Port = server.BoundPort,
            OsName = "Windows",
            Fingerprint = certs.Fingerprint,
            LastSeen = DateTimeOffset.UtcNow
        };

        return (server, settings, certs, peer);
    }

    public (AdaptiveTransferClient Client, CertificateService Certs) CreateClient()
    {
        var certs = new CertificateService(ClientAppDataDir);
        return (new AdaptiveTransferClient(certs), certs);
    }

    public static HttpClient CreatePinnedHttpClient(
        int port,
        CertificateService clientCerts,
        string? expectedServerFingerprint = null,
        string peerKey = "test-server")
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = false,
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    if (certificate is null)
                    {
                        return false;
                    }

                    if (certificate is X509Certificate2 cert2)
                    {
                        return clientCerts.VerifyPeerCertificate(peerKey, cert2, expectedServerFingerprint);
                    }

                    using var converted = new X509Certificate2(certificate);
                    return clientCerts.VerifyPeerCertificate(peerKey, converted, expectedServerFingerprint);
                }
            }
        };

        return new HttpClient(handler)
        {
            BaseAddress = new Uri($"https://127.0.0.1:{port}"),
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    public static void WriteRandomFile(string path, long sizeBytes, int seed)
    {
        string? parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        var rng = new Random(seed);
        byte[] buffer = new byte[Math.Min(1024 * 1024, (int)Math.Max(1, sizeBytes))];

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
        long remaining = sizeBytes;
        while (remaining > 0)
        {
            int toWrite = (int)Math.Min(buffer.Length, remaining);
            rng.NextBytes(buffer.AsSpan(0, toWrite));
            fs.Write(buffer, 0, toWrite);
            remaining -= toWrite;
        }
    }

    public static string ComputeSha256(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (LocalTransferServer server in _servers)
        {
            try
            {
                await server.DisposeAsync();
            }
            catch
            {
                // Best-effort cleanup.
            }
        }

        _servers.Clear();

        if (Directory.Exists(RootDir))
        {
            try
            {
                Directory.Delete(RootDir, recursive: true);
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }
}
