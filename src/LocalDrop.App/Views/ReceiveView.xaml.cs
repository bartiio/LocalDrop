using System.Windows.Controls;
using LocalDrop.App.ViewModels;

namespace LocalDrop.App.Views;

public partial class ReceiveView : Page
{
    public ReceiveView(ReceiveViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
    }
}
