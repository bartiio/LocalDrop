using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using BetterLocalSend.Core.Models;
using BetterLocalSend.Core.Security;
using BetterLocalSend.Core.Storage;
using Xunit;

namespace BetterLocalSend.Core.Tests;

public sealed class SecurityAndCollisionTests
{
    [Theory]
    [InlineData("../../evil")]
    [InlineData(@"..\evil.txt")]
    [InlineData("/etc/passwd")]
    [InlineData(@"C:\evil.txt")]
    [InlineData(@"\\host\share\a")]
    [InlineData("bad\0name")]
    [InlineData("folder/../../escape.txt")]
    [InlineData("")]
    [InlineData("   ")]
    public void FileEntry_RejectsPathTraversalAndInvalidPaths(string maliciousPath)
    {
        bool valid = FileEntry.TryValidateRelativePath(maliciousPath, out _, out string? error);

        Assert.False(valid);
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Throws<ArgumentException>(() => FileEntry.ValidateAndNormalizeRelativePath(maliciousPath));

        var entry = new FileEntry { RelativePath = maliciousPath };
        Assert.Throws<ArgumentException>(() => entry.EnsureValidRelativePath());
    }

    [Theory]
    [InlineData("file.txt", "file.txt")]
    [InlineData(@"nested\sub\file.txt", "nested/sub/file.txt")]
    [InlineData("Photos/2026/img.jpg", "Photos/2026/img.jpg")]
    public void FileEntry_AcceptsAndNormalizesValidRelativePaths(string input, string expectedNormalized)
    {
        Assert.True(FileEntry.TryValidateRelativePath(input, out string normalized, out string? error));
        Assert.Null(error);
        Assert.Equal(expectedNormalized, normalized);
    }

    [Theory]
    [InlineData("../../evil")]
    [InlineData(@"..\evil.txt")]
    [InlineData("/etc/passwd")]
    [InlineData(@"C:\evil.txt")]
    [InlineData(@"\\host\share\a")]
    [InlineData("bad\0name")]
    public async Task TransferInit_RejectsPathTraversalWith400BadRequest(string maliciousPath)
    {
        await using var sandbox = new TestSandbox();
        (var server, _, var serverCerts, _) = await sandbox.StartServerAsync();
        (_, var clientCerts) = sandbox.CreateClient();

        using HttpClient httpClient = TestSandbox.CreatePinnedHttpClient(server.BoundPort, clientCerts, serverCerts.Fingerprint);

        var manifest = new TransferManifest
        {
            SessionId = "pathtraversaltest",
            SenderDeviceId = "attacker",
            SenderAlias = "Attacker",
            SenderFingerprint = clientCerts.Fingerprint,
            TotalBytes = 10,
            ChunkSize = 64 * 1024,
            Files =
            [
                new FileEntry
                {
                    FileId = "f0",
                    RelativePath = maliciousPath,
                    Size = 10,
                    TotalChunks = 1,
                    FullSha256 = new string('A', 64)
                }
            ]
        };

        using HttpResponseMessage response = await httpClient.PostAsJsonAsync(
            "/api/v1/transfer/init",
            new TransferInitRequest(manifest));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        TransferInitResponse? payload = await response.Content.ReadFromJsonAsync<TransferInitResponse>();
        Assert.NotNull(payload);
        Assert.False(payload!.Accepted);

        await server.StopAsync();
    }

    [Fact]
    public async Task SettingsService_PinHashingAndServerInitEnforcement_WorksEndToEnd()
    {
        await using var sandbox = new TestSandbox();
        (var server, var settings, var serverCerts, _) = await sandbox.StartServerAsync(s =>
        {
            s.Current.RequirePin = true;
            s.SetPin("4321");
        });

        Assert.False(string.IsNullOrWhiteSpace(settings.Current.PinHash));
        Assert.Contains(':', settings.Current.PinHash);
        Assert.True(settings.VerifyPin("4321"));
        Assert.False(settings.VerifyPin("0000"));
        Assert.False(settings.VerifyPin(string.Empty));
        Assert.False(settings.VerifyPin(null));

        // Reload from disk and verify PIN verification persists
        var reloaded = new SettingsService(sandbox.ServerAppDataDir);
        Assert.True(reloaded.Current.RequirePin);
        Assert.True(reloaded.VerifyPin("4321"));
        Assert.False(reloaded.VerifyPin("9999"));

        (_, var clientCerts) = sandbox.CreateClient();
        using HttpClient httpClient = TestSandbox.CreatePinnedHttpClient(server.BoundPort, clientCerts, serverCerts.Fingerprint);

        TransferManifest MakeManifest(string sessionId) => new()
        {
            SessionId = sessionId,
            SenderDeviceId = "untrusted-sender",
            SenderAlias = "Guest",
            SenderFingerprint = clientCerts.Fingerprint,
            TotalBytes = 4,
            ChunkSize = 64 * 1024,
            Files =
            [
                new FileEntry
                {
                    FileId = "f0",
                    RelativePath = "hello.txt",
                    Size = 4,
                    TotalChunks = 1,
                    FullSha256 = new string('B', 64)
                }
            ]
        };

        // 1. Missing PIN -> 401
        using HttpResponseMessage missingPinResp = await httpClient.PostAsJsonAsync(
            "/api/v1/transfer/init",
            new TransferInitRequest(MakeManifest("pinmissing"), Pin: null));
        Assert.Equal(HttpStatusCode.Unauthorized, missingPinResp.StatusCode);
        TransferInitResponse? missingBody = await missingPinResp.Content.ReadFromJsonAsync<TransferInitResponse>();
        Assert.NotNull(missingBody);
        Assert.False(missingBody!.Accepted);
        Assert.True(missingBody.RequiresPin);

        // 2. Wrong PIN -> 401
        using HttpResponseMessage wrongPinResp = await httpClient.PostAsJsonAsync(
            "/api/v1/transfer/init",
            new TransferInitRequest(MakeManifest("pinwrong"), Pin: "0000"));
        Assert.Equal(HttpStatusCode.Unauthorized, wrongPinResp.StatusCode);

        // 3. Correct PIN -> 200 OK
        using HttpResponseMessage validPinResp = await httpClient.PostAsJsonAsync(
            "/api/v1/transfer/init",
            new TransferInitRequest(MakeManifest("pinok"), Pin: "4321"));
        Assert.Equal(HttpStatusCode.OK, validPinResp.StatusCode);
        TransferInitResponse? validBody = await validPinResp.Content.ReadFromJsonAsync<TransferInitResponse>();
        Assert.NotNull(validBody);
        Assert.True(validBody!.Accepted);
        Assert.False(validBody.RequiresPin);

        await server.StopAsync();
    }

    [Fact]
    public async Task TrustedDeviceIds_ManagementAndAutoAcceptOnInit_BypassApprovalAndPin()
    {
        await using var sandbox = new TestSandbox();
        (var server, var settings, var serverCerts, _) = await sandbox.StartServerAsync(s =>
        {
            s.Current.RequirePin = true;
            s.SetPin("7777");
        });

        (_, var clientCerts) = sandbox.CreateClient();

        const string trustedId = "trusted-device-123";
        Assert.False(settings.IsDeviceTrusted(trustedId));

        settings.TrustDevice(trustedId, "MyPhone", clientCerts.Fingerprint);
        Assert.True(settings.IsDeviceTrusted(trustedId));
        Assert.Contains(trustedId, settings.Current.TrustedDeviceIds);

        // Persisted across reload
        var reloaded = new SettingsService(sandbox.ServerAppDataDir);
        Assert.True(reloaded.IsDeviceTrusted(trustedId));

        int approvalCallbackCalls = 0;
        server.OnIncomingTransferApprovalAsync = (_, _) =>
        {
            Interlocked.Increment(ref approvalCallbackCalls);
            return Task.FromResult(new IncomingTransferDecision(Accepted: false, RejectReason: "Denied by user"));
        };

        using HttpClient httpClient = TestSandbox.CreatePinnedHttpClient(server.BoundPort, clientCerts, serverCerts.Fingerprint);

        TransferManifest MakeManifest(string sessionId, string deviceId) => new()
        {
            SessionId = sessionId,
            SenderDeviceId = deviceId,
            SenderAlias = "Sender",
            SenderFingerprint = clientCerts.Fingerprint,
            TotalBytes = 4,
            ChunkSize = 64 * 1024,
            Files =
            [
                new FileEntry
                {
                    FileId = "f0",
                    RelativePath = "note.txt",
                    Size = 4,
                    TotalChunks = 1,
                    FullSha256 = new string('C', 64)
                }
            ]
        };

        // Untrusted device with valid PIN reaches approval delegate and gets 403
        using HttpResponseMessage untrustedResp = await httpClient.PostAsJsonAsync(
            "/api/v1/transfer/init",
            new TransferInitRequest(MakeManifest("untrusted01", "stranger-device"), Pin: "7777"));
        Assert.Equal(HttpStatusCode.Forbidden, untrustedResp.StatusCode);
        Assert.Equal(1, approvalCallbackCalls);

        // Trusted device without PIN auto-accepts and does not invoke approval delegate
        using HttpResponseMessage trustedResp = await httpClient.PostAsJsonAsync(
            "/api/v1/transfer/init",
            new TransferInitRequest(MakeManifest("trusted01", trustedId), Pin: null));
        Assert.Equal(HttpStatusCode.OK, trustedResp.StatusCode);
        TransferInitResponse? trustedBody = await trustedResp.Content.ReadFromJsonAsync<TransferInitResponse>();
        Assert.NotNull(trustedBody);
        Assert.True(trustedBody!.Accepted);
        Assert.True(trustedBody.Trusted);
        Assert.Equal(1, approvalCallbackCalls);

        // Untrusting removes access
        settings.UntrustDevice(trustedId);
        Assert.False(settings.IsDeviceTrusted(trustedId));

        using HttpResponseMessage afterUntrustResp = await httpClient.PostAsJsonAsync(
            "/api/v1/transfer/init",
            new TransferInitRequest(MakeManifest("untrusted02", trustedId), Pin: null));
        Assert.Equal(HttpStatusCode.Unauthorized, afterUntrustResp.StatusCode);

        await server.StopAsync();
    }

    [Fact]
    public async Task FileCollisionResolver_AppendsIncrementingSuffixes()
    {
        await using var sandbox = new TestSandbox();

        string baseTxt = Path.Combine(sandbox.DownloadDir, "plik.txt");
        Assert.Equal(baseTxt, FileCollisionResolver.Resolve(baseTxt));

        File.WriteAllText(baseTxt, "v0");
        string firstCollision = FileCollisionResolver.Resolve(baseTxt);
        Assert.Equal(Path.Combine(sandbox.DownloadDir, "plik (1).txt"), firstCollision);

        File.WriteAllText(firstCollision, "v1");
        string secondCollision = FileCollisionResolver.Resolve(baseTxt);
        Assert.Equal(Path.Combine(sandbox.DownloadDir, "plik (2).txt"), secondCollision);

        // Extensionless file
        string readme = Path.Combine(sandbox.DownloadDir, "readme");
        Assert.Equal(readme, FileCollisionResolver.Resolve(readme));
        File.WriteAllText(readme, "r0");
        string readme1 = FileCollisionResolver.Resolve(readme);
        Assert.Equal(Path.Combine(sandbox.DownloadDir, "readme (1)"), readme1);
        File.WriteAllText(readme1, "r1");
        Assert.Equal(Path.Combine(sandbox.DownloadDir, "readme (2)"), FileCollisionResolver.Resolve(readme));
    }

    [Fact]
    public async Task CertificateService_EcdsaP256PersistenceAndTofuVerification_RejectsChangedPeerCert()
    {
        await using var sandbox = new TestSandbox();

        var serviceA1 = new CertificateService(sandbox.ServerAppDataDir);
        Assert.True(File.Exists(serviceA1.CertificatePath));
        Assert.Equal(64, serviceA1.Fingerprint.Length);
        Assert.Equal(serviceA1.Fingerprint, serviceA1.Fingerprint.ToUpperInvariant());

        using ECDsa? ecdsaKey = serviceA1.Certificate.GetECDsaPublicKey();
        Assert.NotNull(ecdsaKey);
        Assert.Equal(256, ecdsaKey!.KeySize);

        // Reload from same directory -> identical certificate & fingerprint
        var serviceA2 = new CertificateService(sandbox.ServerAppDataDir);
        Assert.Equal(serviceA1.Fingerprint, serviceA2.Fingerprint);
        Assert.Equal(serviceA1.Certificate.Thumbprint, serviceA2.Certificate.Thumbprint);

        // Second independent peer certificate
        var otherPeerCertService = new CertificateService(sandbox.ClientAppDataDir);
        Assert.NotEqual(serviceA1.Fingerprint, otherPeerCertService.Fingerprint);

        // Null cert rejected
        Assert.False(serviceA1.VerifyPeerCertificate("peer-1", null));

        // Expected fingerprint mismatch rejected
        Assert.False(serviceA1.VerifyPeerCertificate(null, otherPeerCertService.Certificate, expectedFingerprint: serviceA1.Fingerprint));
        Assert.True(serviceA1.VerifyPeerCertificate(null, otherPeerCertService.Certificate, expectedFingerprint: otherPeerCertService.FormattedFingerprint.ToLowerInvariant()));

        // TOFU: first connection pins peer-1 to otherPeerCertService.Certificate
        Assert.True(serviceA1.VerifyPeerCertificate("peer-1", otherPeerCertService.Certificate));
        Assert.True(serviceA1.TryGetPinnedFingerprint("peer-1", out string? pinned));
        Assert.Equal(otherPeerCertService.Fingerprint, pinned);

        // Same cert continues to pass
        Assert.True(serviceA1.VerifyPeerCertificate("peer-1", otherPeerCertService.Certificate));

        // Different cert for same peer-1 is rejected (MITM / impersonation)
        Assert.False(serviceA1.VerifyPeerCertificate("peer-1", serviceA1.Certificate));
    }

    [Fact]
    public async Task WebShare_EnforcesTokenAndPin_StreamsZipAndRejectsUploadTraversal()
    {
        await using var sandbox = new TestSandbox();
        (var server, _, var serverCerts, _) = await sandbox.StartServerAsync();
        (_, var clientCerts) = sandbox.CreateClient();

        string sharedFolder = Path.Combine(sandbox.SourceDir, "WebShared");
        string sharedFile1 = Path.Combine(sharedFolder, "alpha.txt");
        string sharedFile2 = Path.Combine(sharedFolder, "nested", "beta.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(sharedFile2)!);
        await File.WriteAllTextAsync(sharedFile1, "Hello Web Share!");
        TestSandbox.WriteRandomFile(sharedFile2, 64 * 1024, seed: 8080);

        string inboxDir = Path.Combine(sandbox.RootDir, "WebInbox");
        Directory.CreateDirectory(inboxDir);

        server.WebShare.IsActive = true;
        server.WebShare.Token = "tok-12345";
        server.WebShare.Pin = "2468";
        server.WebShare.Mode = WebShareMode.Both;
        server.WebShare.SharedPaths.Add(sharedFolder);
        server.WebShare.InboxDirectory = inboxDir;

        using HttpClient httpClient = TestSandbox.CreatePinnedHttpClient(server.BoundPort, clientCerts, serverCerts.Fingerprint);

        // 1. Missing token -> 401
        using HttpResponseMessage noTokenResp = await httpClient.GetAsync("/api/v1/web/files");
        Assert.Equal(HttpStatusCode.Unauthorized, noTokenResp.StatusCode);

        // 2. Valid token, missing PIN auth -> 401 on /files and /download-zip
        using HttpResponseMessage noPinFilesResp = await httpClient.GetAsync("/api/v1/web/files?token=tok-12345");
        Assert.Equal(HttpStatusCode.Unauthorized, noPinFilesResp.StatusCode);

        using HttpResponseMessage noPinZipResp = await httpClient.GetAsync("/api/v1/web/download-zip?token=tok-12345");
        Assert.Equal(HttpStatusCode.Unauthorized, noPinZipResp.StatusCode);

        // 3. Wrong PIN -> 401
        using var wrongAuthReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/web/auth?token=tok-12345")
        {
            Content = JsonContent.Create(new { pin = "0000" })
        };
        using HttpResponseMessage wrongAuthResp = await httpClient.SendAsync(wrongAuthReq);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongAuthResp.StatusCode);

        // 4. Valid PIN -> 200 + authToken
        using var okAuthReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/web/auth?token=tok-12345")
        {
            Content = JsonContent.Create(new { pin = "2468" })
        };
        using HttpResponseMessage okAuthResp = await httpClient.SendAsync(okAuthReq);
        Assert.Equal(HttpStatusCode.OK, okAuthResp.StatusCode);
        using JsonDocument authDoc = JsonDocument.Parse(await okAuthResp.Content.ReadAsStringAsync());
        string authToken = authDoc.RootElement.GetProperty("authToken").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(authToken));

        // 5. List files with token + authToken -> 200
        using var listReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/web/files");
        listReq.Headers.Add("X-Web-Token", "tok-12345");
        listReq.Headers.Add("X-Web-Auth", authToken);
        using HttpResponseMessage listResp = await httpClient.SendAsync(listReq);
        Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
        using JsonDocument filesDoc = JsonDocument.Parse(await listResp.Content.ReadAsStringAsync());
        Assert.Equal(2, filesDoc.RootElement.GetArrayLength());

        // 6. Streamed ZIP download contains exact entries & content
        using var zipReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/web/download-zip");
        zipReq.Headers.Add("X-Web-Token", "tok-12345");
        zipReq.Headers.Add("X-Web-Auth", authToken);
        using HttpResponseMessage zipResp = await httpClient.SendAsync(zipReq);
        Assert.Equal(HttpStatusCode.OK, zipResp.StatusCode);

        await using MemoryStream zipStream = new();
        await zipResp.Content.CopyToAsync(zipStream);
        zipStream.Position = 0;

        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Read))
        {
            Assert.Equal(2, archive.Entries.Count);
            ZipArchiveEntry? alphaEntry = archive.GetEntry("WebShared/alpha.txt");
            ZipArchiveEntry? betaEntry = archive.GetEntry("WebShared/nested/beta.bin");
            Assert.NotNull(alphaEntry);
            Assert.NotNull(betaEntry);

            using var reader = new StreamReader(alphaEntry!.Open());
            Assert.Equal("Hello Web Share!", await reader.ReadToEndAsync());
            Assert.Equal(64 * 1024, betaEntry!.Length);
        }

        // 7. Web upload rejects path traversal with 400
        using var badUploadReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/web/upload")
        {
            Content = new ByteArrayContent("evil"u8.ToArray())
        };
        badUploadReq.Headers.Add("X-Web-Token", "tok-12345");
        badUploadReq.Headers.Add("X-Web-Auth", authToken);
        badUploadReq.Headers.Add("X-File-Name", Uri.EscapeDataString("../evil.txt"));

        using HttpResponseMessage badUploadResp = await httpClient.SendAsync(badUploadReq);
        Assert.Equal(HttpStatusCode.BadRequest, badUploadResp.StatusCode);

        await server.StopAsync();
    }
}
