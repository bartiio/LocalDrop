using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalDrop.Core.Models;
using LocalDrop.Core.Storage;
using LocalDrop.Linux.Helpers;
using LocalDrop.Linux.Services;

namespace LocalDrop.Linux.ViewModels;

public sealed partial class SendItemDisplay : ObservableObject
{
    public SendItemDisplay(string fullPath)
    {
        FullPath = fullPath;
        IsDirectory = Directory.Exists(fullPath);
        Name = Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(Name))
        {
            Name = fullPath;
        }

        if (IsDirectory)
        {
            try
            {
                string[] files = Directory.GetFiles(fullPath, "*", SearchOption.AllDirectories);
                long size = 0;
                foreach (string f in files)
                {
                    try
                    {
                        size += new FileInfo(f).Length;
                    }
                    catch
                    {
                        // Ignore inaccessible file.
                    }
                }

                SizeBytes = size;
                Summary = $"Folder • {files.Length} plik(ów) • {ByteFormatHelper.FormatBytes(size)}";
            }
            catch
            {
                Summary = "Folder";
            }
        }
        else if (File.Exists(fullPath))
        {
            try
            {
                SizeBytes = new FileInfo(fullPath).Length;
                Summary = ByteFormatHelper.FormatBytes(SizeBytes);
            }
            catch
            {
                Summary = "Plik";
            }
        }
    }

    public string FullPath { get; }
    public string Name { get; }
    public bool IsDirectory { get; }
    public long SizeBytes { get; }
    public string Summary { get; } = string.Empty;
    public string KindBadge => IsDirectory ? "DIR" : "FILE";
}

public sealed partial class SendViewModel : ObservableObject
{
    private readonly LinuxTransferCoordinator _coordinator;

    public SendViewModel(LinuxTransferCoordinator coordinator)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        Peers = _coordinator.Peers;
        Peers.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasNoPeers));
            if (SelectedPeer is not null && !Peers.Any(p => p.DeviceId == SelectedPeer.DeviceId))
            {
                SelectedPeer = Peers.FirstOrDefault();
            }
            else if (SelectedPeer is null && Peers.Count > 0)
            {
                SelectedPeer = Peers[0];
            }
        };

        _coordinator.PathsQueued += AddPaths;

        AppSettings settings = _coordinator.SettingsService.Current;
        _threadCount = settings.DefaultThreadCount;
        _chunkSizeMb = Math.Clamp(settings.DefaultChunkSizeMb, 1, 16);

        foreach (string[] batch in _coordinator.DrainQueuedPaths())
        {
            AddPaths(batch);
        }
    }

    public ObservableCollection<PeerInfo> Peers { get; }
    public ObservableCollection<SendItemDisplay> SelectedItems { get; } = new();

    [ObservableProperty]
    private PeerInfo? _selectedPeer;

    [ObservableProperty]
    private int _threadCount = 8;

    [ObservableProperty]
    private int _chunkSizeMb = 4;

    [ObservableProperty]
    private string _pin = string.Empty;

    [ObservableProperty]
    private bool _isSending;

    public bool HasNoPeers => Peers.Count == 0;
    public bool HasNoItems => SelectedItems.Count == 0;

    public string SelectionSummary
    {
        get
        {
            if (SelectedItems.Count == 0)
            {
                return "Przeciągnij pliki lub foldery tutaj, albo użyj przycisków poniżej.";
            }

            long total = SelectedItems.Sum(i => i.SizeBytes);
            return $"{SelectedItems.Count} element(ów) • Łącznie: {ByteFormatHelper.FormatBytes(total)}";
        }
    }

    public void AddPaths(IEnumerable<string> paths)
    {
        bool added = false;
        foreach (string path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            string normalized = Path.GetFullPath(path);
            if (!File.Exists(normalized) && !Directory.Exists(normalized))
            {
                continue;
            }

            if (SelectedItems.Any(i => string.Equals(i.FullPath, normalized, StringComparison.Ordinal)))
            {
                continue;
            }

            SelectedItems.Add(new SendItemDisplay(normalized));
            added = true;
        }

        if (added)
        {
            OnPropertyChanged(nameof(HasNoItems));
            OnPropertyChanged(nameof(SelectionSummary));
        }
    }

    [RelayCommand]
    private void RemoveItem(SendItemDisplay? item)
    {
        if (item is not null && SelectedItems.Remove(item))
        {
            OnPropertyChanged(nameof(HasNoItems));
            OnPropertyChanged(nameof(SelectionSummary));
        }
    }

    [RelayCommand]
    private void ClearItems()
    {
        SelectedItems.Clear();
        OnPropertyChanged(nameof(HasNoItems));
        OnPropertyChanged(nameof(SelectionSummary));
    }

    [RelayCommand]
    private async Task RefreshPeersAsync() => await _coordinator.RefreshDiscoveryAsync();

    [RelayCommand]
    private async Task SendNowAsync()
    {
        if (IsSending)
        {
            return;
        }

        if (SelectedPeer is null)
        {
            _coordinator.Notify("Wybierz urządzenie", "Kliknij urządzenie docelowe na liście urządzeń LAN.", "#F59E0B");
            return;
        }

        if (SelectedItems.Count == 0)
        {
            _coordinator.Notify("Brak plików", "Dodaj co najmniej jeden plik lub folder.", "#F59E0B");
            return;
        }

        IsSending = true;
        try
        {
            List<string> paths = SelectedItems.Select(i => i.FullPath).ToList();
            await _coordinator.SendFilesAsync(SelectedPeer, paths, ThreadCount, ChunkSizeMb, Pin);
        }
        finally
        {
            IsSending = false;
        }
    }
}
