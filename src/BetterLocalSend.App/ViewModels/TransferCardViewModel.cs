using System.Collections.ObjectModel;
using System.IO;
using BetterLocalSend.App.Helpers;
using BetterLocalSend.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterLocalSend.App.ViewModels;

public sealed partial class ThreadWorkerItemViewModel : ObservableObject
{
    public ThreadWorkerItemViewModel(int threadIndex)
    {
        ThreadIndex = threadIndex;
    }

    public int ThreadIndex { get; }
    public string ThreadLabel => $"#{ThreadIndex}";

    [ObservableProperty]
    private ThreadWorkerStatus _status = ThreadWorkerStatus.Idle;

    [ObservableProperty]
    private string _statusDisplay = "Bezczynny";

    [ObservableProperty]
    private string _currentFileName = "—";

    [ObservableProperty]
    private int _currentChunkIndex;

    [ObservableProperty]
    private string _chunkDisplay = "—";

    [ObservableProperty]
    private double _bytesPerSecond;

    [ObservableProperty]
    private string _speedText = "0.0 MB/s";

    public void UpdateFrom(ThreadWorkerState state)
    {
        Status = state.Status;
        StatusDisplay = state.Status switch
        {
            ThreadWorkerStatus.Idle => "Bezczynny",
            ThreadWorkerStatus.Reading => "Odczyt",
            ThreadWorkerStatus.Sending => "Wysyłanie",
            ThreadWorkerStatus.Verifying => "Weryfikacja",
            ThreadWorkerStatus.Paused => "Wstrzymany",
            _ => state.Status.ToString()
        };

        string fileName = string.IsNullOrWhiteSpace(state.CurrentFileName)
            ? "—"
            : Path.GetFileName(state.CurrentFileName);
        CurrentFileName = fileName;
        CurrentChunkIndex = state.CurrentChunkIndex;
        ChunkDisplay = string.IsNullOrWhiteSpace(state.CurrentFileName)
            ? "—"
            : $"Chunk #{state.CurrentChunkIndex}";
        BytesPerSecond = state.BytesPerSecond;
        SpeedText = ByteFormatHelper.FormatSpeed(state.BytesPerSecond);
    }
}

public sealed partial class TransferCardViewModel : ObservableObject
{
    private const int MaxSparklineSamples = 60;
    private readonly TransferSessionState _session;
    private long _lastSpeedSampleBytes;
    private long _lastSpeedSampleTickMs;

    public TransferCardViewModel(
        TransferSessionState session,
        TransferDirection direction,
        string peerAlias,
        int workerCount = 0)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        Direction = direction;
        PeerAlias = string.IsNullOrWhiteSpace(peerAlias) ? "Nieznane urządzenie" : peerAlias;
        TotalBytes = session.Manifest.TotalBytes;
        FileCount = session.Manifest.Files.Count;
        Title = FileCount == 1
            ? Path.GetFileName(session.Manifest.Files[0].RelativePath)
            : $"{FileCount} plików";
        DirectionText = direction == TransferDirection.Sending ? "Wysyłanie do" : "Odbieranie od";
        CanControlPause = direction == TransferDirection.Sending;
        _lastSpeedSampleTickMs = Environment.TickCount64;

        for (int i = 1; i <= workerCount; i++)
        {
            ThreadWorkers.Add(new ThreadWorkerItemViewModel(i));
        }

        UpdateStatusMetadata(session.Status, session.PauseGate.IsPaused);
        UpdateBytesDisplay(0, TotalBytes, 0, null);
    }

    public string SessionId => _session.SessionId;
    public TransferSessionState Session => _session;
    public TransferDirection Direction { get; }
    public string DirectionText { get; }
    public string PeerAlias { get; }
    public string Title { get; }
    public int FileCount { get; }
    public bool CanControlPause { get; }

    public ObservableCollection<double> SpeedSamples { get; } = new();
    public ObservableCollection<ThreadWorkerItemViewModel> ThreadWorkers { get; } = new();

    [ObservableProperty]
    private long _bytesTransferred;

    [ObservableProperty]
    private long _totalBytes;

    [ObservableProperty]
    private double _progressPercent;

    [ObservableProperty]
    private string _progressPercentText = "0%";

    [ObservableProperty]
    private string _bytesProgressText = "0 B / 0 B";

    [ObservableProperty]
    private double _speedBytesPerSecond;

    [ObservableProperty]
    private string _speedText = "0.0 MB/s";

    [ObservableProperty]
    private string _etaText = "--:--";

    [ObservableProperty]
    private TransferSessionStatus _status;

    [ObservableProperty]
    private string _statusText = "Oczekiwanie...";

    [ObservableProperty]
    private bool _isPaused;

    [ObservableProperty]
    private bool _isActive = true;

    [ObservableProperty]
    private string _pauseButtonText = "Pauza";

    [ObservableProperty]
    private string? _errorMessage;

    public void ApplyProgressSnapshot(TransferProgressSnapshot snapshot)
    {
        UpdateStatusMetadata(snapshot.Status, snapshot.IsPaused);
        UpdateBytesDisplay(snapshot.BytesTransferred, snapshot.TotalBytes, snapshot.BytesPerSecond, snapshot.EstimatedTimeRemaining);

        double sample = snapshot.IsPaused ? 0 : snapshot.BytesPerSecond;
        AppendSpeedSample(sample);

        if (snapshot.Workers.Count > 0)
        {
            while (ThreadWorkers.Count < snapshot.Workers.Count)
            {
                ThreadWorkers.Add(new ThreadWorkerItemViewModel(ThreadWorkers.Count + 1));
            }

            for (int i = 0; i < snapshot.Workers.Count; i++)
            {
                ThreadWorkers[i].UpdateFrom(snapshot.Workers[i]);
            }
        }
    }

    public void UpdateFromServerSession(TransferSessionState session)
    {
        long transferred = session.BytesTransferred;
        long total = session.Manifest.TotalBytes;
        long nowTick = Environment.TickCount64;
        double deltaSec = Math.Max(0.05, (nowTick - _lastSpeedSampleTickMs) / 1000.0);
        long deltaBytes = Math.Max(0, transferred - _lastSpeedSampleBytes);

        double instantBps = SpeedBytesPerSecond;
        if (deltaSec >= 0.2 || session.Status == TransferSessionStatus.Completed)
        {
            instantBps = deltaBytes / deltaSec;
            _lastSpeedSampleBytes = transferred;
            _lastSpeedSampleTickMs = nowTick;
            AppendSpeedSample(session.Status == TransferSessionStatus.Active ? instantBps : 0);
        }

        TimeSpan? eta = instantBps > 1 && total > transferred
            ? TimeSpan.FromSeconds((total - transferred) / instantBps)
            : (transferred >= total && total > 0 ? TimeSpan.Zero : null);

        UpdateStatusMetadata(session.Status, session.PauseGate.IsPaused);
        UpdateBytesDisplay(transferred, total, instantBps, eta);
    }

    public void MarkCompleted(bool succeeded, string? error = null)
    {
        ErrorMessage = error;
        TransferSessionStatus finalStatus = succeeded
            ? TransferSessionStatus.Completed
            : (Status == TransferSessionStatus.Cancelled ? TransferSessionStatus.Cancelled : TransferSessionStatus.Failed);

        UpdateStatusMetadata(finalStatus, isPaused: false);

        if (succeeded)
        {
            UpdateBytesDisplay(TotalBytes, TotalBytes, 0, TimeSpan.Zero);
        }
        else
        {
            SpeedText = "0.0 MB/s";
            EtaText = "--:--";
        }

        foreach (ThreadWorkerItemViewModel worker in ThreadWorkers)
        {
            worker.Status = ThreadWorkerStatus.Idle;
            worker.StatusDisplay = "Bezczynny";
            worker.CurrentFileName = "—";
            worker.ChunkDisplay = "—";
            worker.BytesPerSecond = 0;
            worker.SpeedText = "0.0 MB/s";
        }
    }

    [RelayCommand]
    private void TogglePause()
    {
        if (!CanControlPause || !IsActive)
        {
            return;
        }

        if (_session.PauseGate.IsPaused)
        {
            _session.PauseGate.Resume();
            UpdateStatusMetadata(TransferSessionStatus.Active, isPaused: false);
        }
        else
        {
            _session.PauseGate.Pause();
            UpdateStatusMetadata(TransferSessionStatus.Paused, isPaused: true);
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        if (!IsActive)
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

    private void AppendSpeedSample(double bytesPerSecond)
    {
        SpeedSamples.Add(Math.Max(0, bytesPerSecond));
        while (SpeedSamples.Count > MaxSparklineSamples)
        {
            SpeedSamples.RemoveAt(0);
        }
    }

    private void UpdateBytesDisplay(long transferred, long total, double bytesPerSecond, TimeSpan? eta)
    {
        BytesTransferred = transferred;
        TotalBytes = total;

        double pct = total > 0
            ? Math.Clamp((transferred / (double)total) * 100.0, 0.0, 100.0)
            : (Status == TransferSessionStatus.Completed ? 100.0 : 0.0);

        ProgressPercent = pct;
        ProgressPercentText = $"{pct:0.#}%";
        BytesProgressText = $"{ByteFormatHelper.FormatBytes(transferred)} / {ByteFormatHelper.FormatBytes(total)}";
        SpeedBytesPerSecond = bytesPerSecond;
        SpeedText = ByteFormatHelper.FormatSpeed(bytesPerSecond);
        EtaText = ByteFormatHelper.FormatEta(eta);
    }

    private void UpdateStatusMetadata(TransferSessionStatus status, bool isPaused)
    {
        Status = status;
        IsPaused = isPaused || status == TransferSessionStatus.Paused;
        PauseButtonText = IsPaused ? "Wznów" : "Pauza";
        IsActive = status is TransferSessionStatus.PendingApproval
            or TransferSessionStatus.Active
            or TransferSessionStatus.Paused
            or TransferSessionStatus.Completing;

        StatusText = status switch
        {
            TransferSessionStatus.PendingApproval => "Oczekiwanie na akceptację...",
            TransferSessionStatus.Active => Direction == TransferDirection.Sending ? "Wysyłanie..." : "Odbieranie...",
            TransferSessionStatus.Paused => "Wstrzymano",
            TransferSessionStatus.Completing => "Weryfikacja SHA-256...",
            TransferSessionStatus.Completed => "Zakończono (SHA-256 OK)",
            TransferSessionStatus.Cancelled => "Anulowano",
            TransferSessionStatus.Rejected => "Odrzucono",
            TransferSessionStatus.Failed => "Błąd transferu",
            _ => status.ToString()
        };
    }
}
