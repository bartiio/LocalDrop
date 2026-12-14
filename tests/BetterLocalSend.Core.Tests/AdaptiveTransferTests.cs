using BetterLocalSend.Core.Models;
using BetterLocalSend.Core.Transfer;
using Xunit;

namespace BetterLocalSend.Core.Tests;

public sealed class AdaptiveTransferTests
{
    [Fact]
    public async Task MixedDataset_50MbPlus100SmallFiles_TransfersOverHttpsWithExactSha256AndNoPartFiles()
    {
        await using var sandbox = new TestSandbox();
        (var server, _, _, PeerInfo serverPeer) = await sandbox.StartServerAsync();
        (AdaptiveTransferClient client, _) = sandbox.CreateClient();

        string datasetRoot = Path.Combine(sandbox.SourceDir, "MixedDataset");
        Directory.CreateDirectory(datasetRoot);

        var expectedHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // 1 x 50 MB random-content file
        string largeFileRel = "large_50mb.bin";
        string largeFilePath = Path.Combine(datasetRoot, largeFileRel);
        TestSandbox.WriteRandomFile(largeFilePath, 50L * 1024 * 1024, seed: 1001);
        expectedHashes[$"MixedDataset/{largeFileRel}"] = TestSandbox.ComputeSha256(largeFilePath);

        // 100 x 4 KB files distributed across nested subdirectories
        for (int i = 0; i < 100; i++)
        {
            string subDir = Path.Combine("batch_" + (i / 20), "leaf_" + (i % 5));
            string fileName = $"small_{i:D3}.bin";
            string rel = $"{subDir.Replace(Path.DirectorySeparatorChar, '/')}/{fileName}";
            string fullPath = Path.Combine(datasetRoot, subDir, fileName);

            TestSandbox.WriteRandomFile(fullPath, 4 * 1024, seed: 2000 + i);
            expectedHashes[$"MixedDataset/{rel}"] = TestSandbox.ComputeSha256(fullPath);
        }

        Assert.Equal(101, expectedHashes.Count);

        TransferProgressSnapshot? lastSnapshot = null;
        var progressGate = new Lock();
        var progress = new Progress<TransferProgressSnapshot>(snap =>
        {
            lock (progressGate)
            {
                lastSnapshot = snap;
            }
        });

        var options = new TransferOptions
        {
            WorkerCount = 8,
            ChunkSizeBytes = 4 * 1024 * 1024,
            SenderDeviceId = "sender-adaptive-test",
            SenderAlias = "AdaptiveSender"
        };

        TransferCompleteResponse result = await client.SendAsync(
            serverPeer,
            [datasetRoot],
            options,
            progress);

        Assert.True(result.Verified);
        Assert.Equal(101, result.SavedFiles.Count);

        // Ensure zero .bls.part files remain anywhere in the download directory
        string[] remainingPartFiles = Directory.GetFiles(sandbox.DownloadDir, "*.bls.part", SearchOption.AllDirectories);
        Assert.Empty(remainingPartFiles);

        // Verify every single file exists with exact relative path and exact SHA-256
        string[] receivedFiles = Directory.GetFiles(sandbox.DownloadDir, "*", SearchOption.AllDirectories);
        Assert.Equal(101, receivedFiles.Length);

        foreach ((string expectedRel, string expectedHash) in expectedHashes)
        {
            string expectedDestPath = Path.Combine(
                sandbox.DownloadDir,
                expectedRel.Replace('/', Path.DirectorySeparatorChar));

            Assert.True(File.Exists(expectedDestPath), $"Expected destination file missing: {expectedDestPath}");
            string actualHash = TestSandbox.ComputeSha256(expectedDestPath);
            Assert.Equal(expectedHash, actualHash);
        }

        // Allow Progress<T> synchronization context callback (if any) to flush
        await Task.Delay(50);
        lock (progressGate)
        {
            Assert.NotNull(lastSnapshot);
            Assert.Equal(TransferSessionStatus.Completed, lastSnapshot!.Status);
            Assert.Equal(50L * 1024 * 1024 + 100L * 4 * 1024, lastSnapshot.BytesTransferred);
            Assert.Equal(8, lastSnapshot.Workers.Count);
        }

        await server.StopAsync();
    }
}
