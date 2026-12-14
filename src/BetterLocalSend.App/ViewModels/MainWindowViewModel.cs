using System.Windows;
using BetterLocalSend.App.Helpers;
using BetterLocalSend.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterLocalSend.App.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly TransferCoordinatorService _coordinator;

    public MainWindowViewModel(TransferCoordinatorService coordinator)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _coordinator.StateChanged += RefreshStatus;
        _coordinator.SettingsService.SettingsChanged += _ => RefreshStatus();
        RefreshStatus();
    }

    [ObservableProperty]
    private string _applicationTitle = "Local Drop";

    public bool HasCustomLogo => IconGenerator.HasCustomLogo;

    [ObservableProperty]
    private string _deviceAlias = string.Empty;

    [ObservableProperty]
    private string _listeningEndpoint = string.Empty;

    [ObservableProperty]
    private bool _isServerRunning;

    [ObservableProperty]
    private bool _isDarkTheme = true;

    [RelayCommand]
    private async Task ToggleThemeAsync()
    {
        string nextTheme = IsDarkTheme ? "Light" : "Dark";
        _coordinator.SettingsService.Current.Theme = nextTheme;
        await _coordinator.SettingsService.SaveAsync();
        _coordinator.ApplyTheme(nextTheme);
        RefreshStatus();
    }

    public void RefreshStatus()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.InvokeAsync(RefreshStatus);
            return;
        }

        DeviceAlias = _coordinator.SettingsService.Current.Alias;
        ListeningEndpoint = _coordinator.ListeningUrl;
        IsServerRunning = _coordinator.IsServerRunning;
        IsDarkTheme = !string.Equals(_coordinator.SettingsService.Current.Theme, "Light", StringComparison.OrdinalIgnoreCase);
    }
}
