using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using BetterLocalSend.App.Helpers;
using BetterLocalSend.App.Services;
using BetterLocalSend.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Wpf.Ui.Controls;

namespace BetterLocalSend.App.ViewModels;

public sealed record QueuedSendItem(string FullPath, string DisplayName, bool IsDirectory, string SizeText);

public sealed partial class SendViewModel : ObservableObject
{
    private readonly TransferCoordinatorService _coordinator;

    public SendViewModel(TransferCoordinatorService coordinator)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        ThreadCount = _coordinator.SettingsService.Current.DefaultThreadCount;
        ChunkSizeMb = _coordinator.SettingsService.Current.DefaultChunkSizeMb;

        QueuedItems.CollectionChanged += OnCollectionStateChanged;
        Peers.CollectionChanged += OnPeersCollectionChanged;
        _coordinator.PathsQueued += OnExplorerPathsQueued;

        foreach (string[] batch in _coordinator.DrainQueuedPaths())
        {
            AddPaths(batch);
        }
    }

    public ObservableCollection<QueuedSendItem> QueuedItems { get; } = new();
    public ObservableCollection<PeerInfo> Peers => _coordinator.Peers;

    [ObservableProperty]
    private PeerInfo? _selectedPeer;

    [ObservableProperty]
    private int _threadCount = 8;

    [ObservableProperty]
    private int _chunkSizeMb = 4;

    [ObservableProperty]
    private string _pin = string.Empty;

    [ObservableProperty]
    private bool _hasQueuedItems;

    [ObservableProperty]
    private bool _hasPeers;

    [ObservableProperty]
    private bool _isSending;

    public string QueueSummary => QueuedItems.Count == 0
        ? "Przeciągnij pliki lub foldery tutaj"
        : $"Wybrano elementów: {QueuedItems.Count}";

    public void AddPaths(IEnumerable<string> paths)
    {
        int added = 0;
        foreach (string raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(raw);
            }
            catch
            {
                continue;
            }

            if (QueuedItems.Any(i => string.Equals(i.FullPath, fullPath, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (File.Exists(fullPath))
            {
                long size = new FileInfo(fullPath).Length;
                QueuedItems.Add(new QueuedSendItem(fullPath, Path.GetFileName(fullPath), false, ByteFormatHelper.FormatBytes(size)));
                added++;
            }
            else if (Directory.Exists(fullPath))
            {
                string trimmed = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string folderName = Path.GetFileName(trimmed);
                if (string.IsNullOrWhiteSpace(folderName))
                {
                    folderName = fullPath;
                }

                QueuedItems.Add(new QueuedSendItem(fullPath, $"{folderName} (folder)", true, "Folder"));
                added++;
            }
        }

        if (added > 0)
        {
            OnPropertyChanged(nameof(QueueSummary));
        }
    }

    [RelayCommand]
    private void AddFiles()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Wybierz pliki do wysłania",
            Multiselect = true,
            CheckFileExists = true
        };

        if (dialog.ShowDialog() == true)
        {
            AddPaths(dialog.FileNames);
        }
    }

    [RelayCommand]
    private void AddFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Wybierz folder do wysłania",
            Multiselect = true
        };

        if (dialog.ShowDialog() == true)
        {
            if (dialog.FolderNames is { Length: > 0 })
            {
                AddPaths(dialog.FolderNames);
            }
            else if (!string.IsNullOrWhiteSpace(dialog.FolderName))
            {
                AddPaths([dialog.FolderName]);
            }
        }
    }

    [RelayCommand]
    private void RemoveItem(QueuedSendItem? item)
    {
        if (item is not null)
        {
            QueuedItems.Remove(item);
            OnPropertyChanged(nameof(QueueSummary));
        }
    }

    [RelayCommand]
    private void ClearQueue()
    {
        QueuedItems.Clear();
        OnPropertyChanged(nameof(QueueSummary));
    }

    [RelayCommand]
    private async Task RefreshPeersAsync()
    {
        await _coordinator.RefreshDiscoveryAsync();
    }

    [RelayCommand]
    private async Task SendAsync()
    {
        if (QueuedItems.Count == 0)
        {
            _coordinator.ShowSnackbar("Brak plików", "Dodaj pliki lub foldery przed wysłaniem.", ControlAppearance.Caution);
            return;
        }

        if (SelectedPeer is null)
        {
            _coordinator.ShowSnackbar("Brak odbiorcy", "Wybierz urządzenie docelowe na radarze LAN.", ControlAppearance.Caution);
            return;
        }

        PeerInfo target = SelectedPeer;
        string[] paths = QueuedItems.Select(q => q.FullPath).ToArray();
        int workers = Math.Clamp(ThreadCount, 1, 16);
        int chunkMb = Math.Clamp(ChunkSizeMb, 1, 16);
        string? pin = string.IsNullOrWhiteSpace(Pin) ? null : Pin;

        IsSending = true;
        try
        {
            await _coordinator.SendFilesAsync(target, paths, workers, chunkMb, pin);
        }
        finally
        {
            IsSending = false;
        }
    }

    private void OnCollectionStateChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        HasQueuedItems = QueuedItems.Count > 0;
        OnPropertyChanged(nameof(QueueSummary));
    }

    private void OnPeersCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        HasPeers = Peers.Count > 0;
        if (SelectedPeer is null && Peers.Count > 0)
        {
            SelectedPeer = Peers[0];
        }
        else if (SelectedPeer is not null && Peers.All(p => !string.Equals(p.DeviceId, SelectedPeer.DeviceId, StringComparison.Ordinal)))
        {
            SelectedPeer = Peers.FirstOrDefault();
        }
    }

    private void OnExplorerPathsQueued(string[] paths)
    {
        AddPaths(paths);
    }
}
