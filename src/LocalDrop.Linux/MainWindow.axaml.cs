using Avalonia.Controls;
using LocalDrop.Linux.Services;
using LocalDrop.Linux.ViewModels;

namespace LocalDrop.Linux;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        Icon = LinuxTrayService.LoadWindowIcon();
    }

    public MainWindow(MainWindowViewModel viewModel) : this()
    {
        DataContext = viewModel;
    }
}
