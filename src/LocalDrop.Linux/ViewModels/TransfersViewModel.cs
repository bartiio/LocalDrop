using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalDrop.Linux.Services;

namespace LocalDrop.Linux.ViewModels;

public sealed partial class TransfersViewModel : ObservableObject
{
    private readonly LinuxTransferCoordinator _coordinator;

    public TransfersViewModel(LinuxTransferCoordinator coordinator)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        Transfers = _coordinator.Transfers;
        Transfers.CollectionChanged += (_, _) => OnPropertyChanged(nameof(IsEmpty));
    }

    public ObservableCollection<TransferCardViewModel> Transfers { get; }
    public bool IsEmpty => Transfers.Count == 0;

    [RelayCommand]
    private void ClearCompleted()
    {
        for (int i = Transfers.Count - 1; i >= 0; i--)
        {
            if (Transfers[i].IsCompleted)
            {
                Transfers.RemoveAt(i);
            }
        }
    }
}
