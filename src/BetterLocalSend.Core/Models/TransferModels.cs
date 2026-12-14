using System.Collections;
using System.Collections.Concurrent;
using Microsoft.Win32.SafeHandles;

namespace BetterLocalSend.Core.Models;

/// <summary>
/// Represents a discovered BetterLocalSend peer on the local area network.
/// </summary>
public sealed class PeerInfo
{
    public string DeviceId { get; set; } = string.Empty;
    public string Alias { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public int Port { get; set; }
    public string OsName { get; set; } = string.Empty;
    public string Fingerprint { get; set; } = string.Empty;
    public DateTimeOffset LastSeen { get; set; }
    public bool IsTrusted { get; set; }
}

/// <summary>
/// Metadata describing a single file included in a transfer manifest.
/// </summary>
public sealed class FileEntry
{
    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();

    public string FileId { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
    public long Size { get; set; }
    public int TotalChunks { get; set; }
    public string FullSha256 { get; set; } = string.Empty;

    /// <summary>
    /// Validates and normalizes a relative path against path-traversal and invalid path syntax.
    /// </summary>
    public static bool TryValidateRelativePath(string? relativePath, out string normalizedPath, out string? error)
    {
        normalizedPath = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(relativePath))
        {
            error = "Relative path cannot be null, empty, or whitespace.";
            return false;
        }

        if (relativePath.IndexOf('\0') >= 0)
        {
            error = "Relative path cannot contain null bytes.";
            return false;
        }

        if (Path.IsPathRooted(relativePath) ||
            relativePath.StartsWith('/') ||
            relativePath.StartsWith('\\') ||
            relativePath.IndexOf(':') >= 0)
        {
            error = "Relative path cannot be rooted, UNC, or contain drive/stream colons.";
            return false;
        }

        string[] segments = relativePath.Split(['/', '\\']);
        if (segments.Length == 0)
        {
            error = "Relative path contains no segments.";
            return false;
        }

        foreach (string segment in segments)
        {
            if (string.IsNullOrEmpty(segment) || string.IsNullOrWhiteSpace(segment))
            {
                error = "Relative path cannot contain empty or whitespace-only segments.";
                return false;
            }

            if (segment is "." or "..")
            {
                error = $"Relative path cannot contain traversal segment '{segment}'.";
                return false;
            }

            if (segment.IndexOfAny(InvalidFileNameChars) >= 0)
            {
                error = $"Relative path segment '{segment}' contains invalid filename characters.";
                return false;
            }

            foreach (char ch in segment)
            {
                if (char.IsControl(ch))
                {
                    error = $"Relative path segment '{segment}' contains control characters.";
                    return false;
                }
            }
        }

        string dummyRoot = Path.Combine(Path.GetTempPath(), "bls_containment_root");
        string rootFull = Path.GetFullPath(dummyRoot);
        if (!rootFull.EndsWith(Path.DirectorySeparatorChar))
        {
            rootFull += Path.DirectorySeparatorChar;
        }

        string combined = Path.GetFullPath(Path.Combine(rootFull, Path.Combine(segments)));
        if (!combined.StartsWith(rootFull, StringComparison.Ordinal))
        {
            error = "Relative path escapes the destination root directory.";
            return false;
        }

        normalizedPath = string.Join('/', segments);
        return true;
    }

    /// <summary>
    /// Validates and normalizes a relative path, throwing <see cref="ArgumentException"/> if invalid.
    /// </summary>
    public static string ValidateAndNormalizeRelativePath(string? relativePath)
    {
        if (!TryValidateRelativePath(relativePath, out string normalized, out string? error))
        {
            throw new ArgumentException(error ?? "Invalid relative path.", nameof(relativePath));
        }

        return normalized;
    }

    /// <summary>
    /// Validates <see cref="RelativePath"/>, updates it to normalized '/' form, and returns it.
    /// </summary>
    public string EnsureValidRelativePath()
    {
        RelativePath = ValidateAndNormalizeRelativePath(RelativePath);
        return RelativePath;
    }

    /// <summary>
    /// Converts the validated normalized path to an OS-specific relative path.
    /// </summary>
    public string ToOsRelativePath()
    {
        string normalized = ValidateAndNormalizeRelativePath(RelativePath);
        return normalized.Replace('/', Path.DirectorySeparatorChar);
    }
}

/// <summary>
/// Describes a P2P transfer session negotiated during <c>/api/v1/transfer/init</c>.
/// </summary>
public sealed class TransferManifest
{
    public string SessionId { get; set; } = string.Empty;
    public string SenderDeviceId { get; set; } = string.Empty;
    public string SenderAlias { get; set; } = string.Empty;
    public string SenderFingerprint { get; set; } = string.Empty;
    public bool RequirePin { get; set; }
    public long TotalBytes { get; set; }
    public int ChunkSize { get; set; }
    public List<FileEntry> Files { get; set; } = new();
}

/// <summary>
/// Execution state of an individual adaptive transfer worker thread.
/// </summary>
public enum ThreadWorkerStatus
{
    Idle,
    Reading,
    Sending,
    Verifying,
    Paused
}

/// <summary>
/// Live snapshot of an individual worker thread (<c>1..N</c>).
/// </summary>
public sealed class ThreadWorkerState
{
    public int ThreadIndex { get; set; }
    public string CurrentFileName { get; set; } = string.Empty;
    public int CurrentChunkIndex { get; set; }
    public double BytesPerSecond { get; set; }
    public ThreadWorkerStatus Status { get; set; } = ThreadWorkerStatus.Idle;

    public ThreadWorkerState Clone() => new()
    {
        ThreadIndex = ThreadIndex,
        CurrentFileName = CurrentFileName,
        CurrentChunkIndex = CurrentChunkIndex,
        BytesPerSecond = BytesPerSecond,
        Status = Status
    };
}

/// <summary>
/// Thread-safe asynchronous gate allowing workers to pause and resume cleanly in RAM.
/// </summary>
public sealed class PauseGate
{
    private readonly Lock _gate = new();
    private TaskCompletionSource? _tcs;
    private volatile bool _isPaused;
    private long _resumeEpoch;

    public bool IsPaused => _isPaused;
    public long ResumeEpoch => Interlocked.Read(ref _resumeEpoch);

    public event Action<bool>? StateChanged;

    public void Pause()
    {
        bool changed = false;
        lock (_gate)
        {
            if (!_isPaused)
            {
                _tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _isPaused = true;
                changed = true;
            }
        }

        if (changed)
        {
            StateChanged?.Invoke(true);
        }
    }

    public void Resume()
    {
        TaskCompletionSource? toRelease = null;
        bool changed = false;
        lock (_gate)
        {
            if (_isPaused)
            {
                Interlocked.Increment(ref _resumeEpoch);
                toRelease = _tcs;
                _tcs = null;
                _isPaused = false;
                changed = true;
            }
        }

        toRelease?.TrySetResult();

        if (changed)
        {
            StateChanged?.Invoke(false);
        }
    }

    public Task WaitAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        TaskCompletionSource? currentTcs;
        lock (_gate)
        {
            currentTcs = _tcs;
        }

        if (currentTcs is null)
        {
            return Task.CompletedTask;
        }

        return currentTcs.Task.WaitAsync(cancellationToken);
    }
}

/// <summary>
/// Lifecycle states for a transfer session.
/// </summary>
public enum TransferSessionStatus
{
    PendingApproval,
    Active,
    Paused,
    Completing,
    Completed,
    Cancelled,
    Rejected,
    Failed
}

/// <summary>
/// In-memory transfer session state shared across worker threads and HTTP handlers.
/// </summary>
public sealed class TransferSessionState : IDisposable
{
    private readonly Lock _leaseLock = new();
    private readonly ConcurrentDictionary<string, Lock> _chunkLocks = new(StringComparer.Ordinal);
    private long _bytesTransferred;
    private int _activeWrites;
    private bool _draining;
    private TaskCompletionSource? _drainedTcs;
    private int _disposed;
    private TransferSessionStatus _status = TransferSessionStatus.PendingApproval;

    public TransferSessionState(TransferManifest manifest, string destinationDirectory)
    {
        Manifest = manifest ?? throw new ArgumentNullException(nameof(manifest));
        DestinationDirectory = destinationDirectory ?? string.Empty;
        SessionId = manifest.SessionId;
        CreatedAt = DateTimeOffset.UtcNow;

        foreach (FileEntry file in manifest.Files)
        {
            int chunkCount = Math.Max(1, file.TotalChunks);
            CompletedChunks[file.FileId] = new BitArray(chunkCount);
            _chunkLocks[file.FileId] = new Lock();
        }
    }

    public string SessionId { get; set; }
    public TransferManifest Manifest { get; }
    public string DestinationDirectory { get; }

    public ConcurrentDictionary<string, string> SourceFilePaths { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, BitArray> CompletedChunks { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, string> TempPartPaths { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, SafeFileHandle> PartFileHandles { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, string> FinalPaths { get; } = new(StringComparer.Ordinal);

    public CancellationTokenSource CancellationTokenSource { get; } = new();
    public PauseGate PauseGate { get; } = new();

    public TransferSessionStatus Status
    {
        get
        {
            lock (_leaseLock)
            {
                return _status;
            }
        }
        set
        {
            lock (_leaseLock)
            {
                _status = value;
            }
        }
    }

    public long BytesTransferred => Interlocked.Read(ref _bytesTransferred);
    public bool IsTrustedSender { get; set; }
    public DateTimeOffset CreatedAt { get; }

    public bool TryBeginWriteLease()
    {
        lock (_leaseLock)
        {
            if (_draining ||
                _status is TransferSessionStatus.Completing
                    or TransferSessionStatus.Completed
                    or TransferSessionStatus.Cancelled
                    or TransferSessionStatus.Rejected
                    or TransferSessionStatus.Failed)
            {
                return false;
            }

            _activeWrites++;
            return true;
        }
    }

    public void BeginWriteLease()
    {
        if (!TryBeginWriteLease())
        {
            throw new InvalidOperationException($"Session '{SessionId}' is draining or no longer writable (status: {Status}).");
        }
    }

    public void EndWriteLease()
    {
        TaskCompletionSource? toComplete = null;
        lock (_leaseLock)
        {
            if (_activeWrites > 0)
            {
                _activeWrites--;
            }

            if (_draining && _activeWrites == 0 && _drainedTcs is not null)
            {
                toComplete = _drainedTcs;
                _drainedTcs = null;
            }
        }

        toComplete?.TrySetResult();
    }

    public bool TryBeginCompleting(out TransferSessionStatus currentStatus, out bool allChunksCompleted)
    {
        lock (_leaseLock)
        {
            currentStatus = _status;
            if (_draining || _status is not (TransferSessionStatus.Active or TransferSessionStatus.Paused))
            {
                allChunksCompleted = false;
                return false;
            }

            if (!AreAllChunksCompleted())
            {
                allChunksCompleted = false;
                return false;
            }

            _status = TransferSessionStatus.Completing;
            _draining = true;
            currentStatus = TransferSessionStatus.Completing;
            allChunksCompleted = true;
            return true;
        }
    }

    public async Task DrainWritesAndCloseHandlesAsync(TransferSessionStatus? transitionStatus = null)
    {
        Task? waitTask = null;
        lock (_leaseLock)
        {
            if (transitionStatus.HasValue)
            {
                _status = transitionStatus.Value;
            }

            _draining = true;
            if (_activeWrites > 0)
            {
                _drainedTcs ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waitTask = _drainedTcs.Task;
            }
        }

        if (waitTask is not null)
        {
            await waitTask.ConfigureAwait(false);
        }

        CloseAllPartHandles();
    }

    public bool TryMarkChunkCompleted(string fileId, int chunkIndex, long chunkByteCount)
    {
        if (!CompletedChunks.TryGetValue(fileId, out BitArray? bits))
        {
            return false;
        }

        if (chunkIndex < 0 || chunkIndex >= bits.Length)
        {
            return false;
        }

        Lock fileLock = _chunkLocks.GetOrAdd(fileId, static _ => new Lock());
        lock (fileLock)
        {
            if (bits[chunkIndex])
            {
                return false;
            }

            bits[chunkIndex] = true;
        }

        if (chunkByteCount > 0)
        {
            Interlocked.Add(ref _bytesTransferred, chunkByteCount);
        }

        return true;
    }

    public bool IsChunkCompleted(string fileId, int chunkIndex)
    {
        if (!CompletedChunks.TryGetValue(fileId, out BitArray? bits))
        {
            return false;
        }

        if (chunkIndex < 0 || chunkIndex >= bits.Length)
        {
            return false;
        }

        Lock fileLock = _chunkLocks.GetOrAdd(fileId, static _ => new Lock());
        lock (fileLock)
        {
            return bits[chunkIndex];
        }
    }

    public int[] GetCompletedChunkIndices(string fileId)
    {
        if (!CompletedChunks.TryGetValue(fileId, out BitArray? bits))
        {
            return [];
        }

        Lock fileLock = _chunkLocks.GetOrAdd(fileId, static _ => new Lock());
        lock (fileLock)
        {
            List<int> indices = [];
            for (int i = 0; i < bits.Length; i++)
            {
                if (bits[i])
                {
                    indices.Add(i);
                }
            }

            return [.. indices];
        }
    }

    public bool AreAllChunksCompleted()
    {
        foreach (FileEntry file in Manifest.Files)
        {
            if (!CompletedChunks.TryGetValue(file.FileId, out BitArray? bits))
            {
                return false;
            }

            Lock fileLock = _chunkLocks.GetOrAdd(file.FileId, static _ => new Lock());
            lock (fileLock)
            {
                for (int i = 0; i < bits.Length; i++)
                {
                    if (!bits[i])
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    public void CloseAllPartHandles()
    {
        lock (PartFileHandles)
        {
            foreach (string key in PartFileHandles.Keys.ToArray())
            {
                if (PartFileHandles.TryRemove(key, out SafeFileHandle? handle))
                {
                    try
                    {
                        handle.Dispose();
                    }
                    catch
                    {
                        // Best-effort cleanup of file handle.
                    }
                }
            }
        }
    }

    public void CleanupTempFiles()
    {
        CloseAllPartHandles();

        foreach (string partPath in TempPartPaths.Values)
        {
            if (string.IsNullOrWhiteSpace(partPath))
            {
                continue;
            }

            try
            {
                if (File.Exists(partPath))
                {
                    File.Delete(partPath);
                }
            }
            catch
            {
                // Ignore if already deleted or unreachable during teardown.
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CloseAllPartHandles();
        CancellationTokenSource.Dispose();
    }
}

public enum WebShareMode
{
    Download,
    Upload,
    Both
}

public sealed class WebShareConfig
{
    public bool IsActive { get; set; }
    public string Token { get; set; } = string.Empty;
    public string? Pin { get; set; }
    public WebShareMode Mode { get; set; } = WebShareMode.Both;
    public List<string> SharedPaths { get; set; } = new();
    public string InboxDirectory { get; set; } = string.Empty;
}

public enum TransferDirection
{
    Sending,
    Receiving
}

public sealed record TransferInitRequest(
    TransferManifest Manifest,
    string? Pin = null);

public sealed record TransferInitResponse(
    bool Accepted,
    bool RequiresPin,
    string? SessionId,
    string? RejectReason,
    bool Trusted);

public sealed record TransferStatusResponse(
    string SessionId,
    string Status,
    Dictionary<string, int[]> CompletedChunks,
    long BytesReceived);

public sealed record TransferCompleteResponse(
    bool Verified,
    Dictionary<string, string> SavedFiles,
    string? Error = null);

public sealed record TransferProgressSnapshot(
    string SessionId,
    long BytesTransferred,
    long TotalBytes,
    double BytesPerSecond,
    TimeSpan? EstimatedTimeRemaining,
    bool IsPaused,
    IReadOnlyList<ThreadWorkerState> Workers,
    TransferSessionStatus Status);

public sealed record TransferHistoryItem(
    string SessionId,
    string PeerAlias,
    string PeerDeviceId,
    TransferDirection Direction,
    int FileCount,
    long TotalBytes,
    DateTimeOffset Timestamp,
    bool Sha256Verified,
    bool Succeeded,
    string SummaryPath,
    string? ErrorMessage = null);

public sealed record IncomingTransferRequest(
    TransferManifest Manifest,
    string RemoteIp,
    string? PeerFingerprint,
    bool IsTrusted,
    bool PinRequired,
    string? ProvidedPin);

public sealed record IncomingTransferDecision(
    bool Accepted,
    bool TrustDevice = false,
    string? RejectReason = null);
