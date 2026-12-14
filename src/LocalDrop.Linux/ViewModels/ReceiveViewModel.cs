using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalDrop.Core.Models;
using LocalDrop.Linux.Services;

namespace LocalDrop.Linux.ViewModels;

public sealed partial class ReceiveViewModel : ObservableObject
{
    private readonly LinuxTransferCoordinator _coordinator;

    public ReceiveViewModel(LinuxTransferCoordinator coordinator)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        History = _coordinator.History;
        History.CollectionChanged += (_, _) => OnPropertyChanged(nameof(IsHistoryEmpty));
        _coordinator.SettingsService.SettingsChanged += _ => RefreshProperties();
        RefreshProperties();
    }

    public ObservableCollection<TransferHistoryItem> History { get; }
    public bool IsHistoryEmpty => History.Count == 0;

    [ObservableProperty]
    private string _downloadDirectory = string.Empty;

    [ObservableProperty]
    private string _listeningUrl = string.Empty;

    [RelayCommand]
    private void OpenDownloadFolder()
    {
        Directory.CreateDirectory(DownloadDirectory);
        LinuxDesktopIntegrationService.OpenFolder(DownloadDirectory);
    }

    [RelayCommand]
    private void ClearHistory() => History.Clear();

    private void RefreshProperties()
    {
        DownloadDirectory = _coordinator.SettingsService.Current.DownloadDirectory;
        ListeningUrl = _coordinator.ListeningUrl;
    }
}
