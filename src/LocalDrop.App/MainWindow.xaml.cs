using System.Windows;
using LocalDrop.App.Helpers;
using LocalDrop.App.Services;
using LocalDrop.App.ViewModels;
using LocalDrop.App.Views;
using Wpf.Ui.Controls;

namespace LocalDrop.App;

public partial class MainWindow : FluentWindow
{
    private readonly TransferCoordinatorService _coordinator;
    private bool _initialNavigated;

    public MainWindow(
        MainWindowViewModel viewModel,
        TransferCoordinatorService coordinator,
        AppPageProvider pageProvider)
    {
        InitializeComponent();
        Icon = IconGenerator.AppIcon;
        DataContext = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));

        RootNavigation.SetPageProviderService(pageProvider);
        _coordinator.SnackbarService.SetSnackbarPresenter(RootSnackbarPresenter);
        _coordinator.NavigationRequested += OnNavigationRequested;

        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_initialNavigated)
        {
            return;
        }

        _initialNavigated = true;
        RootNavigation.Navigate(typeof(SendView));
    }

    private void OnNavigationRequested(Type pageType)
    {
        RootNavigation.Navigate(pageType);
    }
}
