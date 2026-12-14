using System.Windows.Controls;
using BetterLocalSend.App.ViewModels;

namespace BetterLocalSend.App.Views;

public partial class WebShareView : Page
{
    public WebShareView(WebShareViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
    }
}
