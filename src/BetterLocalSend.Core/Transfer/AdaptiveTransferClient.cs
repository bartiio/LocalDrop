using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.Channels;
using BetterLocalSend.Core.Models;
using BetterLocalSend.Core.Security;
using Microsoft.Win32.SafeHandles;

namespace BetterLocalSend.Core.Transfer;

public sealed class TransferOptions
{
    public int WorkerCount { get; set; } = 8;
    public int ChunkSizeBytes { get; set; } = 4 * 1024 * 1024;
    public string? Pin { get; set; }
    public string SenderDeviceId { get; set; } = string.Empty;
    public string SenderAlias { get; set; } = string.Empty;
    public bool RequirePin { get; set; }
    public Func<PeerInfo, CancellationToken, Task<string?>>? OnPinRequiredAsync { get; set; }
    public Action<string, int>? OnChunkSent { get; set; }
}

public sealed class TransferRejectedException : Exception
{
    public TransferRejectedException(string message, int statusCode, bool pinRequired = false)
        : base(message)
    {
        StatusCode = statusCode;
        PinRequired = pinRequired;
    }

    public int StatusCode { get; }
    public bool PinRequired { get; }
}

/// <summary>
/// Adaptive multi-threaded HTTPS P2P transfer client using persistent HTTP/2 connections,
/// <see cref="ArrayPool{T}"/> buffers, <see cref="RandomAccess.ReadAsync"/>, and <see cref="PauseGate"/>.
/// </summary>
public sealed class AdaptiveTransferClient
{
    private const int MinChunkSizeBytes = 64 * 1024;
    private const int HashReadBufferSize = 128 * 1024;
    private const int ProgressThrottleMs = 75;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly CertificateService _certificateService;

    public AdaptiveTransferClient(CertificateService certificateService)
    {
        _certificateService = certificateService ?? throw new ArgumentNullException(nameof(certificateService));
    }

    private sealed record ChunkTask(
        FileEntry File,
        string LocalPath,
        int ChunkIndex,
        long Offset,
        int Length,
        bool IsSingleChunkFile);

    public static async Task<(TransferManifest Manifest, Dictionary<string, string> FileMap)> BuildManifestAsync(
        string senderDeviceId,
        string senderAlias,
        string senderFingerprint,
        IReadOnlyList<string> sourcePaths,
        int chunkSizeBytes,
        bool requirePin,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourcePaths);

        int effectiveChunkSize = chunkSizeBytes <= 0
            ? 4 * 1024 * 1024
            : Math.Max(MinChunkSizeBytes, chunkSizeBytes);

        var itemsToHash = new List<(string LocalPath, string RelativePath)>();
        var usedRelativePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string rawPath in sourcePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(rawPath))
            {
                continue;
            }

            string fullPath = Path.GetFullPath(rawPath);

            if (File.Exists(fullPath))
            {
                string rel = FileEntry.ValidateAndNormalizeRelativePath(Path.GetFileName(fullPath));
                rel = EnsureUniqueRelativePath(rel, usedRelativePaths);
                itemsToHash.Add((fullPath, rel));
            }
            else if (Directory.Exists(fullPath))
            {
                string trimmed = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string rootFolderName = Path.GetFileName(trimmed);
                if (string.IsNullOrWhiteSpace(rootFolderName))
                {
                    rootFolderName = "Folder";
                }

                foreach (string filePath in Directory.EnumerateFiles(trimmed, "*", SearchOption.AllDirectories))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string subRel = Path.GetRelativePath(trimmed, filePath);
                    string combinedRel = Path.Combine(rootFolderName, subRel);
                    string rel = FileEntry.ValidateAndNormalizeRelativePath(combinedRel);
                    rel = EnsureUniqueRelativePath(rel, usedRelativePaths);
                    itemsToHash.Add((filePath, rel));
                }
            }
            else
            {
                throw new FileNotFoundException($"Source path does not exist: {rawPath}", rawPath);
            }
        }

        if (itemsToHash.Count == 0)
        {
            throw new InvalidOperationException("No files found in the selected source paths.");
        }

        var files = new List<FileEntry>(itemsToHash.Count);
        var fileMap = new Dictionary<string, string>(itemsToHash.Count, StringComparer.Ordinal);
        long totalBytes = 0;

        byte[] buffer = ArrayPool<byte>.Shared.Rent(HashReadBufferSize);
        try
        {
            for (int i = 0; i < itemsToHash.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                (string localPath, string relativePath) = itemsToHash[i];

                var fileInfo = new FileInfo(localPath);
                long size = fileInfo.Length;
                int totalChunks = size == 0
                    ? 1
                    : (int)((size + effectiveChunkSize - 1) / effectiveChunkSize);

                string fullSha256;
                using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                await using (var fs = new FileStream(
                    localPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    HashReadBufferSize,
                    FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    int read;
                    while ((read = await fs.ReadAsync(buffer.AsMemory(0, HashReadBufferSize), cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        hasher.AppendData(buffer.AsSpan(0, read));
                    }

                    fullSha256 = Convert.ToHexString(hasher.GetHashAndReset());
                }

                string fileId = $"f{i:D6}";
                files.Add(new FileEntry
                {
                    FileId = fileId,
                    RelativePath = relativePath,
                    Size = size,
                    TotalChunks = totalChunks,
                    FullSha256 = fullSha256
                });

                fileMap[fileId] = localPath;
                totalBytes += size;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        var manifest = new TransferManifest
        {
            SessionId = Guid.NewGuid().ToString("N"),
            SenderDeviceId = senderDeviceId,
            SenderAlias = senderAlias,
            SenderFingerprint = CertificateService.NormalizeFingerprint(senderFingerprint),
            RequirePin = requirePin,
            TotalBytes = totalBytes,
            ChunkSize = effectiveChunkSize,
            Files = files
        };

        return (manifest, fileMap);
    }

    public TransferSessionState CreateOutgoingSession(
        TransferManifest manifest,
        IReadOnlyDictionary<string, string>? fileIdToLocalPath = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        var session = new TransferSessionState(manifest, string.Empty)
        {
            Status = TransferSessionStatus.PendingApproval
        };

        if (fileIdToLocalPath is not null)
        {
            foreach (KeyValuePair<string, string> kvp in fileIdToLocalPath)
            {
                session.SourceFilePaths[kvp.Key] = kvp.Value;
            }
        }

        return session;
    }

    public async Task<TransferCompleteResponse> SendAsync(
        PeerInfo targetPeer,
        IReadOnlyList<string> sourcePaths,
        TransferOptions options,
        IProgress<TransferProgressSnapshot>? progress = null,
        TransferSessionState? existingSession = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targetPeer);
        ArgumentNullException.ThrowIfNull(options);

        if (existingSession is not null && existingSession.SourceFilePaths.Count > 0)
        {
            return await SendAsync(
                targetPeer,
                existingSession.Manifest,
                existingSession.SourceFilePaths,
                options,
                progress,
                existingSession,
                cancellationToken).ConfigureAwait(false);
        }

        string senderDeviceId = string.IsNullOrWhiteSpace(options.SenderDeviceId)
            ? Environment.MachineName
            : options.SenderDeviceId;
        string senderAlias = string.IsNullOrWhiteSpace(options.SenderAlias)
            ? Environment.MachineName
            : options.SenderAlias;

        (TransferManifest manifest, Dictionary<string, string> fileMap) = await BuildManifestAsync(
            senderDeviceId,
            senderAlias,
            _certificateService.Fingerprint,
            sourcePaths,
            options.ChunkSizeBytes,
            options.RequirePin,
            cancellationToken).ConfigureAwait(false);

        TransferSessionState session = existingSession ?? CreateOutgoingSession(manifest, fileMap);
        if (existingSession is not null)
        {
            foreach (KeyValuePair<string, string> kvp in fileMap)
            {
                existingSession.SourceFilePaths[kvp.Key] = kvp.Value;
            }
        }

        return await SendAsync(
            targetPeer,
            manifest,
            fileMap,
            options,
            progress,
            session,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<TransferCompleteResponse> SendAsync(
        PeerInfo targetPeer,
        TransferManifest manifest,
        IReadOnlyDictionary<string, string> fileIdToLocalPath,
        TransferOptions options,
        IProgress<TransferProgressSnapshot>? progress = null,
        TransferSessionState? existingSession = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targetPeer);
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(fileIdToLocalPath);
        ArgumentNullException.ThrowIfNull(options);

        int workerCount = Math.Clamp(options.WorkerCount, 1, 16);
        TransferSessionState session = existingSession ?? CreateOutgoingSession(manifest, fileIdToLocalPath);
        bool ownsSession = existingSession is null;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            session.CancellationTokenSource.Token);
        CancellationToken linkedCt = linkedCts.Token;

        string baseUri = BuildBaseUri(targetPeer);
        string peerKey = !string.IsNullOrWhiteSpace(targetPeer.DeviceId)
            ? targetPeer.DeviceId
            : $"{targetPeer.IpAddress}:{targetPeer.Port}";

        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            MaxConnectionsPerServer = workerCount,
            EnableMultipleHttp2Connections = true,
            KeepAlivePingDelay = TimeSpan.FromSeconds(15),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(5),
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
                        return _certificateService.VerifyPeerCertificate(peerKey, cert2, targetPeer.Fingerprint);
                    }

                    using var converted = new X509Certificate2(certificate);
                    return _certificateService.VerifyPeerCertificate(peerKey, converted, targetPeer.Fingerprint);
                }
            }
        };

        using var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri(baseUri, UriKind.Absolute),
            Timeout = Timeout.InfiniteTimeSpan
        };

        ThreadWorkerState[] workerStates = Enumerable.Range(1, workerCount)
            .Select(i => new ThreadWorkerState { ThreadIndex = i })
            .ToArray();
        var workerStateLock = new Lock();
        long lastProgressTickMs = 0;

        long activeElapsedMs = 0;
        long activeWindowStartMs = Environment.TickCount64;
        var timingLock = new Lock();

        void EmitProgress(bool force)
        {
            if (progress is null)
            {
                return;
            }

            long nowTick = Environment.TickCount64;
            if (!force)
            {
                long prev = Interlocked.Read(ref lastProgressTickMs);
                if (nowTick - prev < ProgressThrottleMs)
                {
                    return;
                }

                if (Interlocked.CompareExchange(ref lastProgressTickMs, nowTick, prev) != prev)
                {
                    return;
                }
            }
            else
            {
                Interlocked.Exchange(ref lastProgressTickMs, nowTick);
            }

            long transferred = session.BytesTransferred;
            long total = manifest.TotalBytes;
            bool isPaused = session.PauseGate.IsPaused;

            double elapsedSeconds;
            lock (timingLock)
            {
                long totalActiveMs = activeElapsedMs;
                if (!isPaused)
                {
                    totalActiveMs += Math.Max(0, nowTick - activeWindowStartMs);
                }

                elapsedSeconds = totalActiveMs / 1000.0;
            }

            double overallBps = elapsedSeconds > 0.05 ? transferred / elapsedSeconds : 0.0;
            TimeSpan? eta = null;
            if (overallBps > 1.0 && total > transferred)
            {
                eta = TimeSpan.FromSeconds((total - transferred) / overallBps);
            }
            else if (transferred >= total && total > 0)
            {
                eta = TimeSpan.Zero;
            }

            ThreadWorkerState[] clonedWorkers;
            lock (workerStateLock)
            {
                clonedWorkers = workerStates.Select(w => w.Clone()).ToArray();
            }

            progress.Report(new TransferProgressSnapshot(
                session.SessionId,
                transferred,
                total,
                overallBps,
                eta,
                isPaused,
                clonedWorkers,
                session.Status));
        }

        void OnPauseStateChanged(bool paused)
        {
            long nowTick = Environment.TickCount64;
            lock (timingLock)
            {
                if (paused)
                {
                    activeElapsedMs += Math.Max(0, nowTick - activeWindowStartMs);
                }
                else
                {
                    activeWindowStartMs = nowTick;
                }
            }

            if (session.Status is TransferSessionStatus.Active or TransferSessionStatus.Paused)
            {
                session.Status = paused ? TransferSessionStatus.Paused : TransferSessionStatus.Active;
            }

            EmitProgress(force: true);
        }

        long syncedEpoch = session.PauseGate.ResumeEpoch;
        session.PauseGate.StateChanged += OnPauseStateChanged;
        string? activeSessionId = null;
        var sourceHandles = new ConcurrentDictionary<string, SafeFileHandle>(StringComparer.Ordinal);

        try
        {
            // Step 1: Negotiate /api/v1/transfer/init
            TransferInitResponse initResponse = await InitializeTransferAsync(
                httpClient,
                targetPeer,
                manifest,
                options,
                linkedCt).ConfigureAwait(false);

            activeSessionId = string.IsNullOrWhiteSpace(initResponse.SessionId)
                ? manifest.SessionId
                : initResponse.SessionId;
            session.SessionId = activeSessionId;
            session.Status = session.PauseGate.IsPaused
                ? TransferSessionStatus.Paused
                : TransferSessionStatus.Active;

            lock (timingLock)
            {
                activeWindowStartMs = Environment.TickCount64;
            }

            EmitProgress(force: true);

            // Step 2: Enqueue chunks (single-chunk for files <= ChunkSize, multi-chunk for larger files)
            var channel = Channel.CreateUnbounded<ChunkTask>(new UnboundedChannelOptions
            {
                SingleWriter = true,
                SingleReader = false
            });

            foreach (FileEntry file in manifest.Files)
            {
                if (!fileIdToLocalPath.TryGetValue(file.FileId, out string? localPath))
                {
                    throw new KeyNotFoundException($"Missing local file path for FileId '{file.FileId}'.");
                }

                if (file.Size <= manifest.ChunkSize || file.TotalChunks <= 1)
                {
                    channel.Writer.TryWrite(new ChunkTask(file, localPath, 0, 0, (int)file.Size, true));
                }
                else
                {
                    for (int chunkIndex = 0; chunkIndex < file.TotalChunks; chunkIndex++)
                    {
                        long offset = (long)chunkIndex * manifest.ChunkSize;
                        int length = (int)Math.Min(manifest.ChunkSize, file.Size - offset);
                        channel.Writer.TryWrite(new ChunkTask(file, localPath, chunkIndex, offset, length, false));
                    }
                }
            }

            channel.Writer.Complete();

            // Step 3: Run N adaptive workers
            var serverCompleted = new ConcurrentDictionary<(string FileId, int ChunkIndex), byte>();
            using var syncLock = new SemaphoreSlim(1, 1);
            using var workerCts = CancellationTokenSource.CreateLinkedTokenSource(linkedCt);
            CancellationToken workerCt = workerCts.Token;
            Exception? firstWorkerFault = null;

            async Task ReconcileWithServerIfResumedAsync(CancellationToken ct)
            {
                long targetEpoch = session.PauseGate.ResumeEpoch;
                if (Volatile.Read(ref syncedEpoch) >= targetEpoch)
                {
                    return;
                }

                await syncLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    targetEpoch = session.PauseGate.ResumeEpoch;
                    if (Volatile.Read(ref syncedEpoch) >= targetEpoch)
                    {
                        return;
                    }

                    using var statusReq = new HttpRequestMessage(
                        HttpMethod.Get,
                        $"/api/v1/transfer/{Uri.EscapeDataString(activeSessionId)}/status")
                    {
                        Version = HttpVersion.Version20,
                        VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
                    };

                    using HttpResponseMessage statusResp = await httpClient.SendAsync(statusReq, ct).ConfigureAwait(false);
                    statusResp.EnsureSuccessStatusCode();

                    TransferStatusResponse? status = await statusResp.Content
                        .ReadFromJsonAsync<TransferStatusResponse>(JsonOptions, ct)
                        .ConfigureAwait(false);

                    if (status?.CompletedChunks is not null)
                    {
                        foreach (KeyValuePair<string, int[]> kvp in status.CompletedChunks)
                        {
                            foreach (int idx in kvp.Value)
                            {
                                serverCompleted[(kvp.Key, idx)] = 1;
                            }
                        }
                    }

                    Volatile.Write(ref syncedEpoch, targetEpoch);
                }
                finally
                {
                    syncLock.Release();
                }
            }

            Task[] workerTasks = Enumerable.Range(0, workerCount).Select(workerIdx => Task.Run(async () =>
            {
                ThreadWorkerState worker = workerStates[workerIdx];

                try
                {
                    while (true)
                    {
                        if (session.PauseGate.IsPaused)
                        {
                            lock (workerStateLock)
                            {
                                worker.Status = ThreadWorkerStatus.Paused;
                                worker.BytesPerSecond = 0;
                            }

                            EmitProgress(force: true);
                            await session.PauseGate.WaitAsync(workerCt).ConfigureAwait(false);
                        }

                        await ReconcileWithServerIfResumedAsync(workerCt).ConfigureAwait(false);

                        if (!await channel.Reader.WaitToReadAsync(workerCt).ConfigureAwait(false))
                        {
                            break;
                        }

                        if (!channel.Reader.TryRead(out ChunkTask? task))
                        {
                            continue;
                        }

                        if (session.PauseGate.IsPaused)
                        {
                            lock (workerStateLock)
                            {
                                worker.Status = ThreadWorkerStatus.Paused;
                                worker.BytesPerSecond = 0;
                            }

                            EmitProgress(force: true);
                            await session.PauseGate.WaitAsync(workerCt).ConfigureAwait(false);
                            await ReconcileWithServerIfResumedAsync(workerCt).ConfigureAwait(false);
                        }

                        if (serverCompleted.ContainsKey((task.File.FileId, task.ChunkIndex)) ||
                            session.IsChunkCompleted(task.File.FileId, task.ChunkIndex))
                        {
                            continue;
                        }

                        byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Max(1, task.Length));
                        try
                        {
                            lock (workerStateLock)
                            {
                                worker.Status = ThreadWorkerStatus.Reading;
                                worker.CurrentFileName = task.File.RelativePath;
                                worker.CurrentChunkIndex = task.ChunkIndex;
                            }

                            EmitProgress(force: false);

                            if (task.Length > 0)
                            {
                                SafeFileHandle fileHandle = GetOrOpenReadHandle(sourceHandles, task.File.FileId, task.LocalPath);
                                int totalRead = 0;
                                while (totalRead < task.Length)
                                {
                                    int read = await RandomAccess.ReadAsync(
                                        fileHandle,
                                        buffer.AsMemory(totalRead, task.Length - totalRead),
                                        task.Offset + totalRead,
                                        workerCt).ConfigureAwait(false);
                                    if (read == 0)
                                    {
                                        throw new EndOfStreamException($"Unexpected EOF while reading '{task.LocalPath}' at offset {task.Offset + totalRead}.");
                                    }

                                    totalRead += read;
                                }
                            }

                            string chunkSha256 = Convert.ToHexString(SHA256.HashData(buffer.AsSpan(0, task.Length)));

                            lock (workerStateLock)
                            {
                                worker.Status = ThreadWorkerStatus.Sending;
                            }

                            EmitProgress(force: false);

                            long sendStartTick = Stopwatch.GetTimestamp();

                            using var content = new ReadOnlyMemoryContent(buffer.AsMemory(0, task.Length));
                            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

                            using var putRequest = new HttpRequestMessage(
                                HttpMethod.Put,
                                $"/api/v1/transfer/{Uri.EscapeDataString(activeSessionId)}/files/{Uri.EscapeDataString(task.File.FileId)}/chunks/{task.ChunkIndex}")
                            {
                                Version = HttpVersion.Version20,
                                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
                                Content = content
                            };
                            putRequest.Headers.Add("X-Chunk-Sha256", chunkSha256);

                            using HttpResponseMessage putResponse = await httpClient.SendAsync(putRequest, workerCt).ConfigureAwait(false);
                            if (!putResponse.IsSuccessStatusCode)
                            {
                                string errorBody = await putResponse.Content.ReadAsStringAsync(workerCt).ConfigureAwait(false);
                                throw new HttpRequestException(
                                    $"Chunk PUT failed ({(int)putResponse.StatusCode}) for {task.File.RelativePath}#{task.ChunkIndex}: {errorBody}",
                                    null,
                                    putResponse.StatusCode);
                            }

                            double elapsedSec = Stopwatch.GetElapsedTime(sendStartTick).TotalSeconds;
                            double workerBps = elapsedSec > 0.0001 ? task.Length / elapsedSec : task.Length * 1000.0;

                            session.TryMarkChunkCompleted(task.File.FileId, task.ChunkIndex, task.Length);
                            serverCompleted[(task.File.FileId, task.ChunkIndex)] = 1;

                            lock (workerStateLock)
                            {
                                worker.BytesPerSecond = workerBps;
                            }

                            EmitProgress(force: false);
                            options.OnChunkSent?.Invoke(task.File.FileId, task.ChunkIndex);
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(buffer);
                        }
                    }
                }
                catch (OperationCanceledException) when (workerCts.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref firstWorkerFault, ex, null);
                    workerCts.Cancel();
                    throw;
                }
                finally
                {
                    lock (workerStateLock)
                    {
                        worker.Status = ThreadWorkerStatus.Idle;
                        worker.CurrentFileName = string.Empty;
                        worker.CurrentChunkIndex = 0;
                        worker.BytesPerSecond = 0;
                    }
                }
            }, workerCt)).ToArray();

            try
            {
                await Task.WhenAll(workerTasks).ConfigureAwait(false);
            }
            catch (Exception) when (firstWorkerFault is not null && !linkedCt.IsCancellationRequested)
            {
                ExceptionDispatchInfo.Capture(firstWorkerFault).Throw();
            }

            // Step 4: Finalize & verify full SHA-256 on receiver
            session.Status = TransferSessionStatus.Completing;
            lock (workerStateLock)
            {
                foreach (ThreadWorkerState worker in workerStates)
                {
                    worker.Status = ThreadWorkerStatus.Verifying;
                    worker.BytesPerSecond = 0;
                }
            }

            EmitProgress(force: true);

            using var completeRequest = new HttpRequestMessage(
                HttpMethod.Post,
                $"/api/v1/transfer/{Uri.EscapeDataString(activeSessionId)}/complete")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
            };

            using HttpResponseMessage completeResponse = await httpClient.SendAsync(completeRequest, linkedCt).ConfigureAwait(false);
            TransferCompleteResponse? completePayload = await completeResponse.Content
                .ReadFromJsonAsync<TransferCompleteResponse>(JsonOptions, linkedCt)
                .ConfigureAwait(false);

            if (!completeResponse.IsSuccessStatusCode || completePayload is null || !completePayload.Verified)
            {
                string msg = completePayload?.Error ?? $"Receiver verification failed with status {(int)completeResponse.StatusCode}.";
                throw new InvalidOperationException(msg);
            }

            session.Status = TransferSessionStatus.Completed;
            lock (workerStateLock)
            {
                foreach (ThreadWorkerState worker in workerStates)
                {
                    worker.Status = ThreadWorkerStatus.Idle;
                    worker.CurrentFileName = string.Empty;
                    worker.CurrentChunkIndex = 0;
                    worker.BytesPerSecond = 0;
                }
            }

            EmitProgress(force: true);
            return completePayload;
        }
        catch (OperationCanceledException)
        {
            session.Status = TransferSessionStatus.Cancelled;
            if (!string.IsNullOrEmpty(activeSessionId))
            {
                await SendBestEffortCancelAsync(httpClient, activeSessionId).ConfigureAwait(false);
            }

            EmitProgress(force: true);
            throw;
        }
        catch
        {
            session.Status = TransferSessionStatus.Failed;
            if (!string.IsNullOrEmpty(activeSessionId))
            {
                await SendBestEffortCancelAsync(httpClient, activeSessionId).ConfigureAwait(false);
            }

            EmitProgress(force: true);
            throw;
        }
        finally
        {
            session.PauseGate.StateChanged -= OnPauseStateChanged;
            CloseSourceHandles(sourceHandles);
            if (ownsSession)
            {
                session.Dispose();
            }
        }
    }

    private static async Task<TransferInitResponse> InitializeTransferAsync(
        HttpClient httpClient,
        PeerInfo targetPeer,
        TransferManifest manifest,
        TransferOptions options,
        CancellationToken ct)
    {
        string? pin = options.Pin;

        for (int attempt = 0; attempt < 2; attempt++)
        {
            var reqPayload = new TransferInitRequest(manifest, pin);
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/transfer/init")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
                Content = JsonContent.Create(reqPayload, options: JsonOptions)
            };

            using HttpResponseMessage response = await httpClient.SendAsync(request, ct).ConfigureAwait(false);
            TransferInitResponse? initResp = null;
            try
            {
                initResp = await response.Content.ReadFromJsonAsync<TransferInitResponse>(JsonOptions, ct).ConfigureAwait(false);
            }
            catch
            {
                // Non-JSON error response.
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized &&
                initResp?.RequiresPin == true &&
                attempt == 0 &&
                options.OnPinRequiredAsync is not null)
            {
                pin = await options.OnPinRequiredAsync(targetPeer, ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(pin))
                {
                    continue;
                }
            }

            if (!response.IsSuccessStatusCode || initResp is null || !initResp.Accepted)
            {
                string reason = initResp?.RejectReason ?? $"Transfer init rejected with HTTP {(int)response.StatusCode}.";
                throw new TransferRejectedException(reason, (int)response.StatusCode, initResp?.RequiresPin ?? false);
            }

            return initResp;
        }

        throw new TransferRejectedException("Transfer rejected due to missing or invalid PIN.", (int)HttpStatusCode.Unauthorized, true);
    }

    private static async Task SendBestEffortCancelAsync(HttpClient httpClient, string sessionId)
    {
        try
        {
            using var cancelTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var deleteReq = new HttpRequestMessage(
                HttpMethod.Delete,
                $"/api/v1/transfer/{Uri.EscapeDataString(sessionId)}")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
            };

            using HttpResponseMessage _ = await httpClient.SendAsync(deleteReq, cancelTimeout.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort cleanup notification.
        }
    }

    private static SafeFileHandle GetOrOpenReadHandle(
        ConcurrentDictionary<string, SafeFileHandle> sourceHandles,
        string fileId,
        string localPath)
    {
        if (sourceHandles.TryGetValue(fileId, out SafeFileHandle? existing))
        {
            return existing;
        }

        lock (sourceHandles)
        {
            if (sourceHandles.TryGetValue(fileId, out existing))
            {
                return existing;
            }

            SafeFileHandle handle = File.OpenHandle(
                localPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                FileOptions.Asynchronous);

            sourceHandles[fileId] = handle;
            return handle;
        }
    }

    private static void CloseSourceHandles(ConcurrentDictionary<string, SafeFileHandle> sourceHandles)
    {
        lock (sourceHandles)
        {
            foreach (string key in sourceHandles.Keys.ToArray())
            {
                if (sourceHandles.TryRemove(key, out SafeFileHandle? handle))
                {
                    try
                    {
                        handle.Dispose();
                    }
                    catch
                    {
                        // Ignore handle dispose errors.
                    }
                }
            }
        }
    }

    private static string BuildBaseUri(PeerInfo targetPeer)
    {
        string host = targetPeer.IpAddress;
        if (IPAddress.TryParse(host, out IPAddress? ip) && ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            host = $"[{ip}]";
        }

        return $"https://{host}:{targetPeer.Port}";
    }

    private static string EnsureUniqueRelativePath(string normalizedPath, HashSet<string> usedPaths)
    {
        if (usedPaths.Add(normalizedPath))
        {
            return normalizedPath;
        }

        int lastSlash = normalizedPath.LastIndexOf('/');
        string dir = lastSlash >= 0 ? normalizedPath[..(lastSlash + 1)] : string.Empty;
        string fileName = lastSlash >= 0 ? normalizedPath[(lastSlash + 1)..] : normalizedPath;
        string stem = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);

        for (int i = 1; ; i++)
        {
            string candidate = $"{dir}{stem} ({i}){ext}";
            if (usedPaths.Add(candidate))
            {
                return candidate;
            }
        }
    }
}
