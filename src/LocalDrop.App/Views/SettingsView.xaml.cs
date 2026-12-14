using System.Windows.Controls;
using LocalDrop.App.ViewModels;

namespace LocalDrop.App.Views;

public partial class SettingsView : Page
{
    public SettingsView(SettingsViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
    }
}
