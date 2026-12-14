using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using BetterLocalSend.Core.Models;
using BetterLocalSend.Core.Transfer;
using Xunit;

namespace BetterLocalSend.Core.Tests;

public sealed class PauseResumeAndCleanupTests
{
    [Fact]
    public async Task PauseAndResume_CompletesWithoutResendingCompletedChunks()
    {
        await using var sandbox = new TestSandbox();
        (var server, _, var serverCerts, PeerInfo serverPeer) = await sandbox.StartServerAsync();
        (AdaptiveTransferClient client, var clientCerts) = sandbox.CreateClient();

        const int chunkSize = 1024 * 1024; // 1 MB
        const long fileSize = 16L * chunkSize; // 16 chunks
        string sourcePath = Path.Combine(sandbox.SourceDir, "pausable_16mb.bin");
        TestSandbox.WriteRandomFile(sourcePath, fileSize, seed: 3030);
        string expectedHash = TestSandbox.ComputeSha256(sourcePath);

        int serverPutCount = 0;
        server.SessionUpdated += s =>
        {
            if (s.Status is TransferSessionStatus.Active or TransferSessionStatus.Paused &&
                s.BytesTransferred > 0)
            {
                Interlocked.Increment(ref serverPutCount);
            }
        };

        (TransferManifest manifest, Dictionary<string, string> fileMap) = await AdaptiveTransferClient.BuildManifestAsync(
            "sender-pause-test",
            "PauseSender",
            clientCerts.Fingerprint,
            [sourcePath],
            chunkSize,
            requirePin: false);

        using TransferSessionState session = client.CreateOutgoingSession(manifest, fileMap);

        var pausedTriggered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allWorkersPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var progress = new Progress<TransferProgressSnapshot>(snap =>
        {
            if (snap.IsPaused &&
                snap.Workers.Count == 4 &&
                snap.Workers.All(w => w.Status == ThreadWorkerStatus.Paused))
            {
                allWorkersPaused.TrySetResult();
            }
        });

        int clientChunkSentCount = 0;
        var options = new TransferOptions
        {
            WorkerCount = 4,
            ChunkSizeBytes = chunkSize,
            SenderDeviceId = "sender-pause-test",
            SenderAlias = "PauseSender",
            OnChunkSent = (_, _) =>
            {
                if (Interlocked.Increment(ref clientChunkSentCount) == 5)
                {
                    session.PauseGate.Pause();
                    pausedTriggered.TrySetResult();
                }
            }
        };

        Task<TransferCompleteResponse> sendTask = client.SendAsync(
            serverPeer,
            [sourcePath],
            options,
            progress,
            session);

        await await Task.WhenAny(pausedTriggered.Task, sendTask).WaitAsync(TimeSpan.FromSeconds(15));
        if (sendTask.IsFaulted)
        {
            await sendTask;
        }

        await allWorkersPaused.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Let any already-dispatched HTTP PUT settle on the server while all workers are parked at PauseGate
        await Task.Delay(200);

        Assert.False(sendTask.IsCompleted);
        Assert.True(session.PauseGate.IsPaused);

        int putsWhilePaused = Volatile.Read(ref serverPutCount);
        Assert.InRange(putsWhilePaused, 5, 15);
        Assert.True(session.BytesTransferred < fileSize);

        string[] partFilesWhilePaused = Directory.GetFiles(sandbox.DownloadDir, "*.bls.part");
        Assert.NotEmpty(partFilesWhilePaused);

        // Verify GET /status reports exact completed chunks before resume
        using HttpClient rawClient = TestSandbox.CreatePinnedHttpClient(server.BoundPort, clientCerts, serverCerts.Fingerprint);
        TransferStatusResponse? status = await rawClient.GetFromJsonAsync<TransferStatusResponse>(
            $"/api/v1/transfer/{Uri.EscapeDataString(session.SessionId)}/status");
        Assert.NotNull(status);
        Assert.Equal(putsWhilePaused, status!.CompletedChunks[manifest.Files[0].FileId].Length);

        // Resume and wait for completion
        session.PauseGate.Resume();
        TransferCompleteResponse result = await sendTask.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(result.Verified);
        Assert.Equal(16, Volatile.Read(ref serverPutCount));
        Assert.Equal(16, Volatile.Read(ref clientChunkSentCount));

        string destPath = result.SavedFiles[manifest.Files[0].FileId];
        Assert.True(File.Exists(destPath));
        Assert.Equal(expectedHash, TestSandbox.ComputeSha256(destPath));
        Assert.Empty(Directory.GetFiles(sandbox.DownloadDir, "*.bls.part", SearchOption.AllDirectories));

        await server.StopAsync();
    }

    [Fact]
    public async Task Cancel_DeletesPartFilesAndThrowsOperationCanceledException()
    {
        await using var sandbox = new TestSandbox();
        (var server, _, _, PeerInfo serverPeer) = await sandbox.StartServerAsync();
        (AdaptiveTransferClient client, var clientCerts) = sandbox.CreateClient();

        const int chunkSize = 1024 * 1024;
        const long fileSize = 16L * chunkSize;
        string sourcePath = Path.Combine(sandbox.SourceDir, "cancel_16mb.bin");
        TestSandbox.WriteRandomFile(sourcePath, fileSize, seed: 4040);

        (TransferManifest manifest, Dictionary<string, string> fileMap) = await AdaptiveTransferClient.BuildManifestAsync(
            "sender-cancel-test",
            "CancelSender",
            clientCerts.Fingerprint,
            [sourcePath],
            chunkSize,
            requirePin: false);

        using TransferSessionState session = client.CreateOutgoingSession(manifest, fileMap);
        using var cts = new CancellationTokenSource();

        var pausedTriggered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allWorkersPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var progress = new Progress<TransferProgressSnapshot>(snap =>
        {
            if (snap.IsPaused &&
                snap.Workers.Count == 4 &&
                snap.Workers.All(w => w.Status == ThreadWorkerStatus.Paused))
            {
                allWorkersPaused.TrySetResult();
            }
        });

        int sent = 0;
        var options = new TransferOptions
        {
            WorkerCount = 4,
            ChunkSizeBytes = chunkSize,
            SenderDeviceId = "sender-cancel-test",
            SenderAlias = "CancelSender",
            OnChunkSent = (_, _) =>
            {
                if (Interlocked.Increment(ref sent) == 3)
                {
                    session.PauseGate.Pause();
                    pausedTriggered.TrySetResult();
                }
            }
        };

        Task<TransferCompleteResponse> sendTask = client.SendAsync(
            serverPeer,
            [sourcePath],
            options,
            progress,
            session,
            cts.Token);

        await await Task.WhenAny(pausedTriggered.Task, sendTask).WaitAsync(TimeSpan.FromSeconds(15));
        if (sendTask.IsFaulted)
        {
            await sendTask;
        }

        await allWorkersPaused.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Confirm .bls.part exists on disk before cancelling
        Assert.NotEmpty(Directory.GetFiles(sandbox.DownloadDir, "*.bls.part"));

        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sendTask);

        // Verify all .bls.part files are deleted
        string[] remainingParts = Directory.GetFiles(sandbox.DownloadDir, "*.bls.part", SearchOption.AllDirectories);
        Assert.Empty(remainingParts);

        await server.StopAsync();
    }

    [Fact]
    public async Task ServerStopAsync_DeletesUnfinishedPartFiles()
    {
        await using var sandbox = new TestSandbox();
        (var server, _, var serverCerts, _) = await sandbox.StartServerAsync();
        (_, var clientCerts) = sandbox.CreateClient();

        using HttpClient httpClient = TestSandbox.CreatePinnedHttpClient(server.BoundPort, clientCerts, serverCerts.Fingerprint);

        const int chunkSize = 1024 * 1024;
        const long fileSize = 2L * chunkSize;
        byte[] chunk0 = new byte[chunkSize];
        new Random(5050).NextBytes(chunk0);
        string chunk0Sha = Convert.ToHexString(SHA256.HashData(chunk0));

        var manifest = new TransferManifest
        {
            SessionId = "unfinishedsession01",
            SenderDeviceId = "raw-sender",
            SenderAlias = "RawSender",
            SenderFingerprint = clientCerts.Fingerprint,
            TotalBytes = fileSize,
            ChunkSize = chunkSize,
            Files =
            [
                new FileEntry
                {
                    FileId = "f000000",
                    RelativePath = "incomplete.bin",
                    Size = fileSize,
                    TotalChunks = 2,
                    FullSha256 = new string('A', 64)
                }
            ]
        };

        using HttpResponseMessage initResp = await httpClient.PostAsJsonAsync(
            "/api/v1/transfer/init",
            new TransferInitRequest(manifest));
        Assert.Equal(HttpStatusCode.OK, initResp.StatusCode);

        using var putContent = new ByteArrayContent(chunk0);
        using var putRequest = new HttpRequestMessage(
            HttpMethod.Put,
            "/api/v1/transfer/unfinishedsession01/files/f000000/chunks/0")
        {
            Content = putContent
        };
        putRequest.Headers.Add("X-Chunk-Sha256", chunk0Sha);

        using HttpResponseMessage putResp = await httpClient.SendAsync(putRequest);
        Assert.Equal(HttpStatusCode.OK, putResp.StatusCode);

        // Verify .bls.part exists on disk while session is unfinished
        Assert.NotEmpty(Directory.GetFiles(sandbox.DownloadDir, "*.bls.part"));

        // Stop server and verify shutdown hook closes handles and deletes unfinished .bls.part files
        await server.StopAsync();

        Assert.Empty(Directory.GetFiles(sandbox.DownloadDir, "*.bls.part", SearchOption.AllDirectories));
    }
}
