using System.Windows.Controls;
using BetterLocalSend.App.ViewModels;

namespace BetterLocalSend.App.Views;

public partial class SettingsView : Page
{
    public SettingsView(SettingsViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
    }
}
