using System.Windows.Controls;
using BetterLocalSend.App.ViewModels;

namespace BetterLocalSend.App.Views;

public partial class ReceiveView : Page
{
    public ReceiveView(ReceiveViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
    }
}
