using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BetterLocalSend.Core.Models;
using BetterLocalSend.Core.Security;
using BetterLocalSend.Core.Storage;
using BetterLocalSend.Core.Transfer;
using Xunit;

namespace BetterLocalSend.Core.Tests;

public sealed class EmpiricalEdgeAndRaceTests
{
    [Fact]
    public async Task ZeroByteSingleFile_TransfersOverHttpsAndVerifiesSha256()
    {
        await using var sandbox = new TestSandbox();
        (var server, _, _, PeerInfo serverPeer) = await sandbox.StartServerAsync();
        (AdaptiveTransferClient client, _) = sandbox.CreateClient();

        string emptyPath = Path.Combine(sandbox.SourceDir, "pusta_zażółć.txt");
        await File.WriteAllBytesAsync(emptyPath, []);

        var options = new TransferOptions
        {
            WorkerCount = 4,
            ChunkSizeBytes = 64 * 1024,
            SenderDeviceId = "sender-zero",
            SenderAlias = "ZeroSender"
        };

        TransferCompleteResponse result = await client.SendAsync(serverPeer, [emptyPath], options);

        Assert.True(result.Verified);
        string destFile = Assert.Single(result.SavedFiles).Value;
        Assert.True(File.Exists(destFile));
        Assert.Equal(0L, new FileInfo(destFile).Length);
        Assert.Equal("pusta_zażółć.txt", Path.GetFileName(destFile));
        Assert.Empty(Directory.GetFiles(sandbox.DownloadDir, "*.bls.part", SearchOption.AllDirectories));

        await server.StopAsync();
    }

    [Fact]
    public async Task ExactChunkBoundaries_AndZeroByte_WithPolishUtf8Paths_TransferCleanly()
    {
        await using var sandbox = new TestSandbox();
        (var server, _, _, PeerInfo serverPeer) = await sandbox.StartServerAsync();
        (AdaptiveTransferClient client, _) = sandbox.CreateClient();

        const int chunkSize = 64 * 1024;
        string rootFolder = Path.Combine(sandbox.SourceDir, "Zażółć Gęślą Jaźń");
        string nestedFolder = Path.Combine(rootFolder, "Podkatalog_ąęćłńóśźż");
        Directory.CreateDirectory(nestedFolder);

        (string RelPath, long Size, int Seed)[] specs =
        [
            ("pusta_zażółć.txt", 0, 1),
            ("dokładnie_minus1.bin", chunkSize - 1, 2),
            ("dokładnie_chunk.bin", chunkSize, 3),
            ("dokładnie_plus1.bin", chunkSize + 1, 4),
            ("dwa_chunki.bin", 2L * chunkSize, 5),
            ("Podkatalog_ąęćłńóśźż/zażółć gęślą jaźń.bin", 2L * chunkSize + 1, 6),
        ];

        var expected = new Dictionary<string, (long Size, string Sha256)>(StringComparer.Ordinal);
        foreach ((string rel, long size, int seed) in specs)
        {
            string fullPath = Path.Combine(rootFolder, rel.Replace('/', Path.DirectorySeparatorChar));
            if (size == 0)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                await File.WriteAllBytesAsync(fullPath, []);
            }
            else
            {
                TestSandbox.WriteRandomFile(fullPath, size, seed);
            }

            expected[$"Zażółć Gęślą Jaźń/{rel}"] = (size, TestSandbox.ComputeSha256(fullPath));
        }

        var options = new TransferOptions
        {
            WorkerCount = 8,
            ChunkSizeBytes = chunkSize,
            SenderDeviceId = "sender-boundary",
            SenderAlias = "BoundarySender"
        };

        TransferCompleteResponse result = await client.SendAsync(serverPeer, [rootFolder], options);

        Assert.True(result.Verified);
        Assert.Equal(specs.Length, result.SavedFiles.Count);
        Assert.Empty(Directory.GetFiles(sandbox.DownloadDir, "*.bls.part", SearchOption.AllDirectories));

        foreach ((string rel, (long size, string sha)) in expected)
        {
            string destPath = Path.Combine(sandbox.DownloadDir, rel.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(destPath), $"Missing destination file: {destPath}");
            Assert.Equal(size, new FileInfo(destPath).Length);
            Assert.Equal(sha, TestSandbox.ComputeSha256(destPath));
        }

        await server.StopAsync();
    }

    [Fact]
    public async Task RapidPauseResumeCycles_With16Workers_CompletesWithoutDeadlockOrCorruption()
    {
        await using var sandbox = new TestSandbox();
        (var server, _, _, PeerInfo serverPeer) = await sandbox.StartServerAsync();
        (AdaptiveTransferClient client, var clientCerts) = sandbox.CreateClient();

        const int chunkSize = 64 * 1024;
        const long fileSize = 8L * 1024 * 1024; // 128 chunks
        string sourcePath = Path.Combine(sandbox.SourceDir, "rapid_pause_resume.bin");
        TestSandbox.WriteRandomFile(sourcePath, fileSize, seed: 7070);
        string expectedHash = TestSandbox.ComputeSha256(sourcePath);

        (TransferManifest manifest, Dictionary<string, string> fileMap) = await AdaptiveTransferClient.BuildManifestAsync(
            "sender-rapid",
            "RapidSender",
            clientCerts.Fingerprint,
            [sourcePath],
            chunkSize,
            requirePin: false);

        using TransferSessionState session = client.CreateOutgoingSession(manifest, fileMap);

        int chunksSent = 0;
        var firstChunkSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new TransferOptions
        {
            WorkerCount = 16,
            ChunkSizeBytes = chunkSize,
            SenderDeviceId = "sender-rapid",
            SenderAlias = "RapidSender",
            OnChunkSent = (_, _) =>
            {
                if (Interlocked.Increment(ref chunksSent) >= 2)
                {
                    firstChunkSent.TrySetResult();
                }
            }
        };

        Task<TransferCompleteResponse> sendTask = client.SendAsync(
            serverPeer,
            [sourcePath],
            options,
            progress: null,
            existingSession: session);

        await firstChunkSent.Task.WaitAsync(TimeSpan.FromSeconds(15));

        for (int cycle = 0; cycle < 10 && !sendTask.IsCompleted; cycle++)
        {
            session.PauseGate.Pause();
            await Task.Delay(5);
            session.PauseGate.Resume();
            await Task.Delay(5);
        }

        // Ensure unpaused at end of stress cycles
        session.PauseGate.Resume();

        TransferCompleteResponse result = await sendTask.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(result.Verified);
        Assert.Equal(fileSize, session.BytesTransferred);
        string destPath = Assert.Single(result.SavedFiles).Value;
        Assert.Equal(expectedHash, TestSandbox.ComputeSha256(destPath));
        Assert.Empty(Directory.GetFiles(sandbox.DownloadDir, "*.bls.part", SearchOption.AllDirectories));

        await server.StopAsync();
    }

    [Fact]
    public async Task CancelMidFlight_With16Workers_WithoutPriorPause_DeletesPartFilesCleanly()
    {
        await using var sandbox = new TestSandbox();
        (var server, _, _, PeerInfo serverPeer) = await sandbox.StartServerAsync();
        (AdaptiveTransferClient client, var clientCerts) = sandbox.CreateClient();

        const int chunkSize = 64 * 1024;
        const long fileSize = 24L * 1024 * 1024; // 384 chunks
        string sourcePath = Path.Combine(sandbox.SourceDir, "midflight_cancel.bin");
        TestSandbox.WriteRandomFile(sourcePath, fileSize, seed: 8081);

        (TransferManifest manifest, Dictionary<string, string> fileMap) = await AdaptiveTransferClient.BuildManifestAsync(
            "sender-midcancel",
            "MidCancelSender",
            clientCerts.Fingerprint,
            [sourcePath],
            chunkSize,
            requirePin: false);

        using TransferSessionState session = client.CreateOutgoingSession(manifest, fileMap);
        using var cts = new CancellationTokenSource();

        int sent = 0;
        var cancelTriggered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new TransferOptions
        {
            WorkerCount = 16,
            ChunkSizeBytes = chunkSize,
            SenderDeviceId = "sender-midcancel",
            SenderAlias = "MidCancelSender",
            OnChunkSent = (_, _) =>
            {
                if (Interlocked.Increment(ref sent) == 20)
                {
                    cts.Cancel();
                    cancelTriggered.TrySetResult();
                }
            }
        };

        Task<TransferCompleteResponse> sendTask = client.SendAsync(
            serverPeer,
            [sourcePath],
            options,
            progress: null,
            existingSession: session,
            cancellationToken: cts.Token);

        await cancelTriggered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sendTask.WaitAsync(TimeSpan.FromSeconds(15)));

        Assert.Empty(Directory.GetFiles(sandbox.DownloadDir, "*.bls.part", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(sandbox.DownloadDir, "*", SearchOption.AllDirectories));

        await server.StopAsync();
    }

    [Fact]
    public async Task CorruptChunkSha256_Returns400AndDoesNotPoisonPartFile_ValidRetrySucceeds()
    {
        await using var sandbox = new TestSandbox();
        (var server, _, var serverCerts, _) = await sandbox.StartServerAsync();
        (_, var clientCerts) = sandbox.CreateClient();

        byte[] payload = new byte[64 * 1024];
        new Random(9090).NextBytes(payload);
        string validSha = Convert.ToHexString(SHA256.HashData(payload));
        string badSha = new string('0', 64);

        var manifest = new TransferManifest
        {
            SessionId = "corruptchunksession",
            SenderDeviceId = "sender-corrupt-chunk",
            SenderAlias = "Sender",
            SenderFingerprint = clientCerts.Fingerprint,
            TotalBytes = payload.Length,
            ChunkSize = payload.Length,
            Files =
            [
                new FileEntry
                {
                    FileId = "f0",
                    RelativePath = "chunk_integrity.bin",
                    Size = payload.Length,
                    TotalChunks = 1,
                    FullSha256 = validSha
                }
            ]
        };

        using HttpClient httpClient = TestSandbox.CreatePinnedHttpClient(server.BoundPort, clientCerts, serverCerts.Fingerprint);

        using HttpResponseMessage initResp = await httpClient.PostAsJsonAsync("/api/v1/transfer/init", new TransferInitRequest(manifest));
        Assert.Equal(HttpStatusCode.OK, initResp.StatusCode);

        // Send chunk with corrupt X-Chunk-Sha256 -> must reject with 400
        using (var badPut = new HttpRequestMessage(HttpMethod.Put, "/api/v1/transfer/corruptchunksession/files/f0/chunks/0")
        {
            Content = new ByteArrayContent(payload)
        })
        {
            badPut.Headers.Add("X-Chunk-Sha256", badSha);
            using HttpResponseMessage badResp = await httpClient.SendAsync(badPut);
            Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);
        }

        // /complete must also reject since chunk 0 was not accepted
        using (HttpResponseMessage earlyComplete = await httpClient.PostAsync("/api/v1/transfer/corruptchunksession/complete", null))
        {
            Assert.Equal(HttpStatusCode.BadRequest, earlyComplete.StatusCode);
        }

        // Retry with valid X-Chunk-Sha256 -> succeeds
        using (var goodPut = new HttpRequestMessage(HttpMethod.Put, "/api/v1/transfer/corruptchunksession/files/f0/chunks/0")
        {
            Content = new ByteArrayContent(payload)
        })
        {
            goodPut.Headers.Add("X-Chunk-Sha256", validSha);
            using HttpResponseMessage goodResp = await httpClient.SendAsync(goodPut);
            Assert.Equal(HttpStatusCode.OK, goodResp.StatusCode);
        }

        using HttpResponseMessage completeResp = await httpClient.PostAsync("/api/v1/transfer/corruptchunksession/complete", null);
        Assert.Equal(HttpStatusCode.OK, completeResp.StatusCode);
        TransferCompleteResponse? completeBody = await completeResp.Content.ReadFromJsonAsync<TransferCompleteResponse>();
        Assert.NotNull(completeBody);
        Assert.True(completeBody!.Verified);

        string destPath = completeBody.SavedFiles["f0"];
        Assert.Equal(validSha, TestSandbox.ComputeSha256(destPath));

        await server.StopAsync();
    }

    [Fact]
    public async Task CorruptFullFileSha256_OnComplete_Returns400AndDeletesPartFile()
    {
        await using var sandbox = new TestSandbox();
        (var server, _, var serverCerts, _) = await sandbox.StartServerAsync();
        (_, var clientCerts) = sandbox.CreateClient();

        TransferHistoryItem? recordedHistory = null;
        server.TransferCompleted += item => recordedHistory = item;

        byte[] payload = new byte[64 * 1024];
        new Random(9191).NextBytes(payload);
        string chunkSha = Convert.ToHexString(SHA256.HashData(payload));
        string wrongFullSha = new string('F', 64);

        var manifest = new TransferManifest
        {
            SessionId = "corruptfullshasession",
            SenderDeviceId = "sender-corrupt-full",
            SenderAlias = "Sender",
            SenderFingerprint = clientCerts.Fingerprint,
            TotalBytes = payload.Length,
            ChunkSize = payload.Length,
            Files =
            [
                new FileEntry
                {
                    FileId = "f0",
                    RelativePath = "corrupt_full.bin",
                    Size = payload.Length,
                    TotalChunks = 1,
                    FullSha256 = wrongFullSha
                }
            ]
        };

        using HttpClient httpClient = TestSandbox.CreatePinnedHttpClient(server.BoundPort, clientCerts, serverCerts.Fingerprint);

        using HttpResponseMessage initResp = await httpClient.PostAsJsonAsync("/api/v1/transfer/init", new TransferInitRequest(manifest));
        Assert.Equal(HttpStatusCode.OK, initResp.StatusCode);

        using var putReq = new HttpRequestMessage(HttpMethod.Put, "/api/v1/transfer/corruptfullshasession/files/f0/chunks/0")
        {
            Content = new ByteArrayContent(payload)
        };
        putReq.Headers.Add("X-Chunk-Sha256", chunkSha);
        using HttpResponseMessage putResp = await httpClient.SendAsync(putReq);
        Assert.Equal(HttpStatusCode.OK, putResp.StatusCode);

        // .bls.part must exist before /complete
        Assert.NotEmpty(Directory.GetFiles(sandbox.DownloadDir, "*.bls.part"));

        using HttpResponseMessage completeResp = await httpClient.PostAsync("/api/v1/transfer/corruptfullshasession/complete", null);
        Assert.Equal(HttpStatusCode.BadRequest, completeResp.StatusCode);
        TransferCompleteResponse? completeBody = await completeResp.Content.ReadFromJsonAsync<TransferCompleteResponse>();
        Assert.NotNull(completeBody);
        Assert.False(completeBody!.Verified);

        // .bls.part and final file must NOT exist
        Assert.Empty(Directory.GetFiles(sandbox.DownloadDir, "*.bls.part", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(sandbox.DownloadDir, "*", SearchOption.AllDirectories));
        Assert.NotNull(recordedHistory);
        Assert.False(recordedHistory!.Succeeded);
        Assert.False(recordedHistory.Sha256Verified);

        await server.StopAsync();
    }

    [Fact]
    public async Task WebShare_ModeEnforcement_DownloadVsUpload_Returns403ForDisallowedEndpoints()
    {
        await using var sandbox = new TestSandbox();
        (var server, _, var serverCerts, _) = await sandbox.StartServerAsync();
        (_, var clientCerts) = sandbox.CreateClient();

        string sharedFile = Path.Combine(sandbox.SourceDir, "shared_item.txt");
        await File.WriteAllTextAsync(sharedFile, "Download only content");
        string inboxDir = Path.Combine(sandbox.RootDir, "Inbox");
        Directory.CreateDirectory(inboxDir);

        server.WebShare.IsActive = true;
        server.WebShare.Token = "mode-tok";
        server.WebShare.Pin = null;
        server.WebShare.SharedPaths.Add(sharedFile);
        server.WebShare.InboxDirectory = inboxDir;

        using HttpClient httpClient = TestSandbox.CreatePinnedHttpClient(server.BoundPort, clientCerts, serverCerts.Fingerprint);

        // 1. Download mode: /files + /download/{id} + /download-zip OK; /upload -> 403
        server.WebShare.Mode = WebShareMode.Download;

        using HttpResponseMessage listResp = await httpClient.GetAsync("/api/v1/web/files?token=mode-tok");
        Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
        using JsonDocument doc = JsonDocument.Parse(await listResp.Content.ReadAsStringAsync());
        string fileId = doc.RootElement[0].GetProperty("id").GetString()!;

        using HttpResponseMessage dlResp = await httpClient.GetAsync($"/api/v1/web/download/{fileId}?token=mode-tok");
        Assert.Equal(HttpStatusCode.OK, dlResp.StatusCode);
        Assert.Equal("Download only content", await dlResp.Content.ReadAsStringAsync());

        using var uploadInDownloadMode = new HttpRequestMessage(HttpMethod.Post, "/api/v1/web/upload?token=mode-tok")
        {
            Content = new ByteArrayContent("blocked"u8.ToArray())
        };
        uploadInDownloadMode.Headers.Add("X-File-Name", "blocked.txt");
        using HttpResponseMessage uploadDenied = await httpClient.SendAsync(uploadInDownloadMode);
        Assert.Equal(HttpStatusCode.Forbidden, uploadDenied.StatusCode);

        // 2. Upload mode: /upload OK; /download/{id} + /download-zip -> 403; /files -> []
        server.WebShare.Mode = WebShareMode.Upload;

        using HttpResponseMessage listInUpload = await httpClient.GetAsync("/api/v1/web/files?token=mode-tok");
        Assert.Equal(HttpStatusCode.OK, listInUpload.StatusCode);
        using JsonDocument emptyDoc = JsonDocument.Parse(await listInUpload.Content.ReadAsStringAsync());
        Assert.Equal(0, emptyDoc.RootElement.GetArrayLength());

        using HttpResponseMessage dlDenied = await httpClient.GetAsync($"/api/v1/web/download/{fileId}?token=mode-tok");
        Assert.Equal(HttpStatusCode.Forbidden, dlDenied.StatusCode);

        using HttpResponseMessage zipDenied = await httpClient.GetAsync("/api/v1/web/download-zip?token=mode-tok");
        Assert.Equal(HttpStatusCode.Forbidden, zipDenied.StatusCode);

        using var uploadInUploadMode = new HttpRequestMessage(HttpMethod.Post, "/api/v1/web/upload?token=mode-tok")
        {
            Content = new ByteArrayContent("accepted"u8.ToArray())
        };
        uploadInUploadMode.Headers.Add("X-File-Name", "accepted.txt");
        using HttpResponseMessage uploadOk = await httpClient.SendAsync(uploadInUploadMode);
        Assert.Equal(HttpStatusCode.OK, uploadOk.StatusCode);
        Assert.Equal("accepted", await File.ReadAllTextAsync(Path.Combine(inboxDir, "accepted.txt")));

        await server.StopAsync();
    }

    [Fact]
    public async Task WebShare_PolishUtf8UploadAndDownload_MultiFileConcurrentAndZipExtraction()
    {
        await using var sandbox = new TestSandbox();
        (var server, _, var serverCerts, _) = await sandbox.StartServerAsync();
        (_, var clientCerts) = sandbox.CreateClient();

        string sharedRoot = Path.Combine(sandbox.SourceDir, "FolderZażółć");
        Directory.CreateDirectory(Path.Combine(sharedRoot, "Podfolder"));
        string f1 = Path.Combine(sharedRoot, "zażółć gęślą jaźń.txt");
        string f2 = Path.Combine(sharedRoot, "Podfolder", "pusta.txt");
        string f3 = Path.Combine(sharedRoot, "Podfolder", "dane_512kb.bin");
        await File.WriteAllTextAsync(f1, "Zażółć gęślą jaźń 12345", Encoding.UTF8);
        await File.WriteAllBytesAsync(f2, []);
        TestSandbox.WriteRandomFile(f3, 512 * 1024, seed: 4242);
        string f3Sha = TestSandbox.ComputeSha256(f3);

        string inboxDir = Path.Combine(sandbox.RootDir, "WebInboxUtf8");
        Directory.CreateDirectory(inboxDir);

        server.WebShare.IsActive = true;
        server.WebShare.Token = "utf8-tok";
        server.WebShare.Pin = "9876";
        server.WebShare.Mode = WebShareMode.Both;
        server.WebShare.SharedPaths.Add(sharedRoot);
        server.WebShare.InboxDirectory = inboxDir;

        using HttpClient httpClient = TestSandbox.CreatePinnedHttpClient(server.BoundPort, clientCerts, serverCerts.Fingerprint);

        // Authenticate
        using var authReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/web/auth?token=utf8-tok")
        {
            Content = JsonContent.Create(new { pin = "9876" })
        };
        using HttpResponseMessage authResp = await httpClient.SendAsync(authReq);
        Assert.Equal(HttpStatusCode.OK, authResp.StatusCode);
        using JsonDocument authDoc = JsonDocument.Parse(await authResp.Content.ReadAsStringAsync());
        string authToken = authDoc.RootElement.GetProperty("authToken").GetString()!;

        // 1. Download individual Polish UTF-8 file
        using var filesReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/web/files");
        filesReq.Headers.Add("X-Web-Token", "utf8-tok");
        filesReq.Headers.Add("X-Web-Auth", authToken);
        using HttpResponseMessage filesResp = await httpClient.SendAsync(filesReq);
        Assert.Equal(HttpStatusCode.OK, filesResp.StatusCode);
        using JsonDocument filesDoc = JsonDocument.Parse(await filesResp.Content.ReadAsStringAsync());
        string polishFileId = filesDoc.RootElement.EnumerateArray()
            .First(e => e.GetProperty("relativePath").GetString()!.EndsWith("zażółć gęślą jaźń.txt", StringComparison.Ordinal))
            .GetProperty("id").GetString()!;

        using var dlPolishReq = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/web/download/{polishFileId}");
        dlPolishReq.Headers.Add("X-Web-Token", "utf8-tok");
        dlPolishReq.Headers.Add("X-Web-Auth", authToken);
        using HttpResponseMessage dlPolishResp = await httpClient.SendAsync(dlPolishReq);
        Assert.Equal(HttpStatusCode.OK, dlPolishResp.StatusCode);
        Assert.Equal("Zażółć gęślą jaźń 12345", await dlPolishResp.Content.ReadAsStringAsync());

        // 2. Download streaming ZIP, extract to disk, and verify contents
        using var zipReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/web/download-zip");
        zipReq.Headers.Add("X-Web-Token", "utf8-tok");
        zipReq.Headers.Add("X-Web-Auth", authToken);
        using HttpResponseMessage zipResp = await httpClient.SendAsync(zipReq);
        Assert.Equal(HttpStatusCode.OK, zipResp.StatusCode);

        string extractDir = Path.Combine(sandbox.RootDir, "ExtractedZip");
        await using (Stream zipNetStream = await zipResp.Content.ReadAsStreamAsync())
        using (var archive = new ZipArchive(zipNetStream, ZipArchiveMode.Read))
        {
            Assert.Equal(3, archive.Entries.Count);
            archive.ExtractToDirectory(extractDir);
        }

        Assert.Equal(
            "Zażółć gęślą jaźń 12345",
            await File.ReadAllTextAsync(Path.Combine(extractDir, "FolderZażółć", "zażółć gęślą jaźń.txt"), Encoding.UTF8));
        Assert.Equal(0L, new FileInfo(Path.Combine(extractDir, "FolderZażółć", "Podfolder", "pusta.txt")).Length);
        Assert.Equal(f3Sha, TestSandbox.ComputeSha256(Path.Combine(extractDir, "FolderZażółć", "Podfolder", "dane_512kb.bin")));

        // 3. Concurrent multi-file Web uploads (including 2 MB binary + Polish UTF-8 X-File-Name + collision)
        byte[] largeUpload = new byte[2 * 1024 * 1024];
        new Random(5555).NextBytes(largeUpload);
        string largeUploadSha = Convert.ToHexString(SHA256.HashData(largeUpload));

        async Task UploadRawAsync(string relName, byte[] data)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/web/upload")
            {
                Content = new ByteArrayContent(data)
            };
            req.Headers.Add("X-Web-Token", "utf8-tok");
            req.Headers.Add("X-Web-Auth", authToken);
            req.Headers.Add("X-File-Name", Uri.EscapeDataString(relName));
            using HttpResponseMessage resp = await httpClient.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        await Task.WhenAll(
            UploadRawAsync("zażółć/gęślą jaźń.txt", Encoding.UTF8.GetBytes("Treść UTF-8")),
            UploadRawAsync("duży_plik_ąęć.bin", largeUpload),
            UploadRawAsync("kolizja.txt", "first"u8.ToArray()),
            UploadRawAsync("kolizja.txt", "second"u8.ToArray()));

        Assert.Equal("Treść UTF-8", await File.ReadAllTextAsync(Path.Combine(inboxDir, "zażółć", "gęślą jaźń.txt"), Encoding.UTF8));
        Assert.Equal(largeUploadSha, TestSandbox.ComputeSha256(Path.Combine(inboxDir, "duży_plik_ąęć.bin")));
        Assert.True(File.Exists(Path.Combine(inboxDir, "kolizja.txt")));
        Assert.True(File.Exists(Path.Combine(inboxDir, "kolizja (1).txt")));
        Assert.Empty(Directory.GetFiles(inboxDir, "*.bls.part", SearchOption.AllDirectories));

        // 4. Multipart form-data upload with Polish UTF-8 filename
        using var mp = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(Encoding.UTF8.GetBytes("Multipart UTF-8 content"));
        fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        mp.Add(fileContent, "file", "zażółć_multipart.txt");
        using var mpReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/web/upload") { Content = mp };
        mpReq.Headers.Add("X-Web-Token", "utf8-tok");
        mpReq.Headers.Add("X-Web-Auth", authToken);
        using HttpResponseMessage mpResp = await httpClient.SendAsync(mpReq);
        Assert.Equal(HttpStatusCode.OK, mpResp.StatusCode);
        Assert.Equal("Multipart UTF-8 content", await File.ReadAllTextAsync(Path.Combine(inboxDir, "zażółć_multipart.txt"), Encoding.UTF8));

        await server.StopAsync();
    }

    [Fact]
    public async Task SettingsService_CorruptSettingsJson_RecoversToDefaults()
    {
        await using var sandbox = new TestSandbox();
        string corruptDir = Path.Combine(sandbox.RootDir, "CorruptSettings");
        Directory.CreateDirectory(corruptDir);
        await File.WriteAllTextAsync(Path.Combine(corruptDir, "settings.json"), "{ invalid truncated json !!!");

        var settings = new SettingsService(corruptDir);

        Assert.False(string.IsNullOrWhiteSpace(settings.Current.DeviceId));
        Assert.Equal(53318, settings.Current.Port);
        Assert.Equal(8, settings.Current.DefaultThreadCount);

        await File.WriteAllTextAsync(Path.Combine(corruptDir, "settings.json"), "{ still broken");
        AppSettings reloaded = await settings.LoadAsync();
        Assert.Equal(53318, reloaded.Port);
    }

    [Fact]
    public async Task ConcurrentCompleteRequests_OnlyOneCompletesAndNoSpuriousFailureEvent()
    {
        await using var sandbox = new TestSandbox();
        (var server, _, var serverCerts, _) = await sandbox.StartServerAsync();
        (_, var clientCerts) = sandbox.CreateClient();

        int succeededEvents = 0;
        int failedEvents = 0;
        server.TransferCompleted += item =>
        {
            if (item.Succeeded)
            {
                Interlocked.Increment(ref succeededEvents);
            }
            else
            {
                Interlocked.Increment(ref failedEvents);
            }
        };

        byte[] data = "concurrent complete probe payload"u8.ToArray();
        string sha = Convert.ToHexString(SHA256.HashData(data));
        var manifest = new TransferManifest
        {
            SessionId = "concurrentcomplete01",
            SenderDeviceId = "sender-race",
            SenderAlias = "RaceSender",
            SenderFingerprint = clientCerts.Fingerprint,
            TotalBytes = data.Length,
            ChunkSize = 64 * 1024,
            Files =
            [
                new FileEntry
                {
                    FileId = "f0",
                    RelativePath = "race_complete.txt",
                    Size = data.Length,
                    TotalChunks = 1,
                    FullSha256 = sha
                }
            ]
        };

        using HttpClient httpClient = TestSandbox.CreatePinnedHttpClient(server.BoundPort, clientCerts, serverCerts.Fingerprint);

        using HttpResponseMessage initResp = await httpClient.PostAsJsonAsync("/api/v1/transfer/init", new TransferInitRequest(manifest));
        Assert.Equal(HttpStatusCode.OK, initResp.StatusCode);

        using var putReq = new HttpRequestMessage(HttpMethod.Put, "/api/v1/transfer/concurrentcomplete01/files/f0/chunks/0")
        {
            Content = new ByteArrayContent(data)
        };
        putReq.Headers.Add("X-Chunk-Sha256", sha);
        using HttpResponseMessage putResp = await httpClient.SendAsync(putReq);
        Assert.Equal(HttpStatusCode.OK, putResp.StatusCode);

        Task<HttpResponseMessage> req1 = httpClient.PostAsync("/api/v1/transfer/concurrentcomplete01/complete", null);
        Task<HttpResponseMessage> req2 = httpClient.PostAsync("/api/v1/transfer/concurrentcomplete01/complete", null);
        HttpResponseMessage[] responses = await Task.WhenAll(req1, req2);

        try
        {
            Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
            Assert.All(responses, r => Assert.True(
                r.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict or HttpStatusCode.NotFound,
                $"Unexpected status code {(int)r.StatusCode}"));
            Assert.Equal(1, Volatile.Read(ref succeededEvents));
            Assert.Equal(0, Volatile.Read(ref failedEvents));
            Assert.Equal(sha, TestSandbox.ComputeSha256(Path.Combine(sandbox.DownloadDir, "race_complete.txt")));
        }
        finally
        {
            foreach (HttpResponseMessage resp in responses)
            {
                resp.Dispose();
            }
        }

        await server.StopAsync();
    }
}
