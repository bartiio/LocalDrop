using System.Collections.ObjectModel;
using System.Collections.Specialized;
using BetterLocalSend.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterLocalSend.App.ViewModels;

public sealed partial class TransfersViewModel : ObservableObject
{
    private readonly TransferCoordinatorService _coordinator;

    public TransfersViewModel(TransferCoordinatorService coordinator)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        Transfers.CollectionChanged += (_, _) => HasTransfers = Transfers.Count > 0;
        HasTransfers = Transfers.Count > 0;
    }

    public ObservableCollection<TransferCardViewModel> Transfers => _coordinator.Transfers;

    [ObservableProperty]
    private bool _hasTransfers;

    [RelayCommand]
    private void ClearFinished()
    {
        for (int i = Transfers.Count - 1; i >= 0; i--)
        {
            if (!Transfers[i].IsActive)
            {
                Transfers.RemoveAt(i);
            }
        }
    }
}
