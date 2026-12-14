using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalDrop.Core.Models;
using LocalDrop.Linux.Helpers;

namespace LocalDrop.Linux.ViewModels;

public sealed partial class ThreadWorkerDisplayItem : ObservableObject
{
    public ThreadWorkerDisplayItem(int threadIndex)
    {
        ThreadIndex = threadIndex;
    }

    public int ThreadIndex { get; }
    public string ThreadLabel => $"#{ThreadIndex}";

    [ObservableProperty]
    private string _currentFileName = "Oczekuje";

    [ObservableProperty]
    private int _currentChunkIndex;

    [ObservableProperty]
    private double _bytesPerSecond;

    [ObservableProperty]
    private ThreadWorkerStatus _status = ThreadWorkerStatus.Idle;

    [ObservableProperty]
    private double _activityRatio;

    public string SpeedText => ByteFormatHelper.FormatSpeed(BytesPerSecond);

    public string ChunkText => Status is ThreadWorkerStatus.Sending or ThreadWorkerStatus.Reading or ThreadWorkerStatus.Verifying
        ? $"Chunk #{CurrentChunkIndex}"
        : Status.ToString();

    public void UpdateFrom(ThreadWorkerState state)
    {
        CurrentFileName = string.IsNullOrWhiteSpace(state.CurrentFileName) ? "—" : state.CurrentFileName;
        CurrentChunkIndex = state.CurrentChunkIndex;
        BytesPerSecond = state.BytesPerSecond;
        Status = state.Status;
        ActivityRatio = state.Status switch
        {
            ThreadWorkerStatus.Sending => Math.Clamp(state.BytesPerSecond / (50.0 * 1024 * 1024), 0.25, 1.0),
            ThreadWorkerStatus.Reading => 0.45,
            ThreadWorkerStatus.Verifying => 0.8,
            _ => 0.08
        };

        OnPropertyChanged(nameof(SpeedText));
        OnPropertyChanged(nameof(ChunkText));
    }
}

public sealed partial class TransferCardViewModel : ObservableObject
{
    private const int MaxSpeedHistoryPoints = 48;
    private readonly TransferSessionState _session;
    private readonly List<double> _speedHistory = [];
    private readonly Dictionary<int, ThreadWorkerDisplayItem> _workerMap = new();
    private readonly Func<string, Task>? _pauseAction;
    private readonly Func<string, Task>? _resumeAction;
    private readonly Func<string, Task>? _cancelAction;
    private long _lastServerSampleTickMs = Environment.TickCount64;
    private long _lastServerSampleBytes;

    public TransferCardViewModel(
        TransferSessionState session,
        TransferDirection direction,
        string peerAlias,
        int workerCount = 0,
        Func<string, Task>? pauseAction = null,
        Func<string, Task>? resumeAction = null,
        Func<string, Task>? cancelAction = null)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        Direction = direction;
        PeerAlias = peerAlias;
        _pauseAction = pauseAction;
        _resumeAction = resumeAction;
        _cancelAction = cancelAction;

        Title = direction == TransferDirection.Sending
            ? $"Wysyłanie do: {peerAlias}"
            : $"Odbieranie od: {peerAlias}";

        TotalBytes = session.Manifest.TotalBytes;
        FileCount = session.Manifest.Files.Count;

        for (int i = 1; i <= workerCount; i++)
        {
            var item = new ThreadWorkerDisplayItem(i);
            _workerMap[i] = item;
            Workers.Add(item);
        }
    }

    public string SessionId => _session.SessionId;
    public TransferDirection Direction { get; }
    public string PeerAlias { get; }
    public string Title { get; }
    public long TotalBytes { get; }
    public int FileCount { get; }

    public ObservableCollection<ThreadWorkerDisplayItem> Workers { get; } = new();

    [ObservableProperty]
    private long _bytesTransferred;

    [ObservableProperty]
    private double _progressPercent;

    [ObservableProperty]
    private double _bytesPerSecond;

    [ObservableProperty]
    private string _etaText = "—";

    [ObservableProperty]
    private TransferSessionStatus _status = TransferSessionStatus.Active;

    [ObservableProperty]
    private bool _isPaused;

    [ObservableProperty]
    private bool _isActive = true;

    [ObservableProperty]
    private bool _isCompleted;

    [ObservableProperty]
    private bool _isVerified;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private IReadOnlyList<double> _speedSamples = Array.Empty<double>();

    public bool CanPause => Direction == TransferDirection.Sending && IsActive && !IsPaused && !IsCompleted;
    public bool CanResume => Direction == TransferDirection.Sending && IsActive && IsPaused && !IsCompleted;
    public bool CanCancel => IsActive && !IsCompleted;
    public bool HasWorkers => Workers.Count > 0;

    public string ProgressSummary =>
        $"{ByteFormatHelper.FormatBytes(BytesTransferred)} / {ByteFormatHelper.FormatBytes(TotalBytes)}  ({ProgressPercent:0.0}%)";

    public string SpeedText => ByteFormatHelper.FormatSpeed(BytesPerSecond);

    public string StatusBadgeText => Status switch
    {
        TransferSessionStatus.PendingApproval => "Oczekiwanie na akceptację",
        TransferSessionStatus.Active => Direction == TransferDirection.Sending ? "Wysyłanie" : "Odbieranie",
        TransferSessionStatus.Paused => "Wstrzymano",
        TransferSessionStatus.Completing => "Weryfikacja SHA-256",
        TransferSessionStatus.Completed => IsVerified ? "SHA-256 Verified" : "Zakończono",
        TransferSessionStatus.Cancelled => "Anulowano",
        TransferSessionStatus.Rejected => "Odrzucono",
        TransferSessionStatus.Failed => "Błąd",
        _ => Status.ToString()
    };

    public void ApplyProgressSnapshot(TransferProgressSnapshot snapshot)
    {
        BytesTransferred = snapshot.BytesTransferred;
        ProgressPercent = snapshot.TotalBytes > 0
            ? Math.Clamp(snapshot.BytesTransferred * 100.0 / snapshot.TotalBytes, 0, 100)
            : 100.0;
        BytesPerSecond = snapshot.BytesPerSecond;
        EtaText = ByteFormatHelper.FormatEta(snapshot.EstimatedTimeRemaining);
        Status = snapshot.Status;
        IsPaused = snapshot.IsPaused;
        IsActive = snapshot.Status is not (TransferSessionStatus.Completed or TransferSessionStatus.Cancelled or TransferSessionStatus.Rejected or TransferSessionStatus.Failed);
        IsCompleted = snapshot.Status is TransferSessionStatus.Completed or TransferSessionStatus.Cancelled or TransferSessionStatus.Rejected or TransferSessionStatus.Failed;

        _speedHistory.Add(snapshot.BytesPerSecond);
        if (_speedHistory.Count > MaxSpeedHistoryPoints)
        {
            _speedHistory.RemoveAt(0);
        }

        SpeedSamples = [.. _speedHistory];

        foreach (ThreadWorkerState state in snapshot.Workers)
        {
            if (!_workerMap.TryGetValue(state.ThreadIndex, out ThreadWorkerDisplayItem? item))
            {
                item = new ThreadWorkerDisplayItem(state.ThreadIndex);
                _workerMap[state.ThreadIndex] = item;
                Workers.Add(item);
                OnPropertyChanged(nameof(HasWorkers));
            }

            item.UpdateFrom(state);
        }

        NotifyComputedProperties();
    }

    public void UpdateFromServerSession(TransferSessionState session)
    {
        BytesTransferred = session.BytesTransferred;
        ProgressPercent = session.Manifest.TotalBytes > 0
            ? Math.Clamp(session.BytesTransferred * 100.0 / session.Manifest.TotalBytes, 0, 100)
            : 100.0;
        Status = session.Status;

        long nowTick = Environment.TickCount64;
        double deltaSec = Math.Max(0.1, (nowTick - _lastServerSampleTickMs) / 1000.0);
        long deltaBytes = Math.Max(0, session.BytesTransferred - _lastServerSampleBytes);
        BytesPerSecond = deltaBytes / deltaSec;
        _lastServerSampleTickMs = nowTick;
        _lastServerSampleBytes = session.BytesTransferred;

        _speedHistory.Add(BytesPerSecond);
        if (_speedHistory.Count > MaxSpeedHistoryPoints)
        {
            _speedHistory.RemoveAt(0);
        }

        SpeedSamples = [.. _speedHistory];
        NotifyComputedProperties();
    }

    public void MarkCompleted(bool verified, string? error)
    {
        IsCompleted = true;
        IsActive = false;
        IsPaused = false;
        IsVerified = verified;
        ErrorMessage = error;

        if (verified)
        {
            BytesTransferred = TotalBytes;
            ProgressPercent = 100;
            Status = TransferSessionStatus.Completed;
            EtaText = "0s";
        }
        else if (!string.IsNullOrEmpty(error) && error.Contains("anulowan", StringComparison.OrdinalIgnoreCase))
        {
            Status = TransferSessionStatus.Cancelled;
        }
        else
        {
            Status = TransferSessionStatus.Failed;
        }

        foreach (ThreadWorkerDisplayItem worker in Workers)
        {
            worker.Status = ThreadWorkerStatus.Idle;
            worker.BytesPerSecond = 0;
        }

        NotifyComputedProperties();
    }

    [RelayCommand]
    private void Pause()
    {
        if (!CanPause)
        {
            return;
        }

        _session.PauseGate.Pause();
        IsPaused = true;
        Status = TransferSessionStatus.Paused;
        NotifyComputedProperties();
    }

    [RelayCommand]
    private void Resume()
    {
        if (!CanResume)
        {
            return;
        }

        _session.PauseGate.Resume();
        IsPaused = false;
        Status = TransferSessionStatus.Active;
        NotifyComputedProperties();
    }

    [RelayCommand]
    private void Cancel()
    {
        if (!CanCancel)
        {
            return;
        }

        try
        {
            _session.CancellationTokenSource.Cancel();
        }
        catch
        {
            // Ignore cancellation errors if already disposed.
        }
    }

    private void NotifyComputedProperties()
    {
        OnPropertyChanged(nameof(ProgressSummary));
        OnPropertyChanged(nameof(SpeedText));
        OnPropertyChanged(nameof(StatusBadgeText));
        OnPropertyChanged(nameof(CanPause));
        OnPropertyChanged(nameof(CanResume));
        OnPropertyChanged(nameof(CanCancel));
    }
}
