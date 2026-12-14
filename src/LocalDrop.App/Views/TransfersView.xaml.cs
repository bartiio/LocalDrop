using System.Windows.Controls;
using LocalDrop.App.ViewModels;

namespace LocalDrop.App.Views;

public partial class TransfersView : Page
{
    public TransfersView(TransfersViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
    }
}
