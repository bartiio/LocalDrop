using System.Windows.Controls;
using BetterLocalSend.App.ViewModels;

namespace BetterLocalSend.App.Views;

public partial class TransfersView : Page
{
    public TransfersView(TransfersViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
    }
}
