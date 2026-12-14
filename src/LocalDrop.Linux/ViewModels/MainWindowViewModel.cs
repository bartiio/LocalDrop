using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalDrop.Linux.Services;

namespace LocalDrop.Linux.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly LinuxTransferCoordinator _coordinator;

    public MainWindowViewModel(LinuxTransferCoordinator coordinator)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _coordinator.StateChanged += RefreshStatus;
        _coordinator.SettingsService.SettingsChanged += _ => RefreshStatus();
        _coordinator.NavigationRequested += tab => CurrentTab = tab;
        _coordinator.StatusNotificationRequested += ShowBanner;

        LogoBitmap = LinuxTrayService.LoadLogoBitmap();
        SendVm = new SendViewModel(_coordinator);
        TransfersVm = new TransfersViewModel(_coordinator);
        ReceiveVm = new ReceiveViewModel(_coordinator);
        WebShareVm = new WebShareViewModel(_coordinator);
        SettingsVm = new SettingsViewModel(_coordinator);

        RefreshStatus();
    }

    public SendViewModel SendVm { get; }
    public TransfersViewModel TransfersVm { get; }
    public ReceiveViewModel ReceiveVm { get; }
    public WebShareViewModel WebShareVm { get; }
    public SettingsViewModel SettingsVm { get; }

    public Bitmap? LogoBitmap { get; }
    public bool HasCustomLogo => LogoBitmap is not null;

    [ObservableProperty]
    private LinuxNavTab _currentTab = LinuxNavTab.Send;

    [ObservableProperty]
    private string _deviceAlias = string.Empty;

    [ObservableProperty]
    private string _listeningEndpoint = string.Empty;

    [ObservableProperty]
    private bool _isDarkTheme = true;

    [ObservableProperty]
    private bool _hasBanner;

    [ObservableProperty]
    private string _bannerTitle = string.Empty;

    [ObservableProperty]
    private string _bannerMessage = string.Empty;

    [ObservableProperty]
    private string _bannerColor = "#3B82F6";

    public bool IsSendTab => CurrentTab == LinuxNavTab.Send;
    public bool IsTransfersTab => CurrentTab == LinuxNavTab.Transfers;
    public bool IsReceiveTab => CurrentTab == LinuxNavTab.Receive;
    public bool IsWebShareTab => CurrentTab == LinuxNavTab.WebShare;
    public bool IsSettingsTab => CurrentTab == LinuxNavTab.Settings;

    partial void OnCurrentTabChanged(LinuxNavTab value)
    {
        OnPropertyChanged(nameof(IsSendTab));
        OnPropertyChanged(nameof(IsTransfersTab));
        OnPropertyChanged(nameof(IsReceiveTab));
        OnPropertyChanged(nameof(IsWebShareTab));
        OnPropertyChanged(nameof(IsSettingsTab));
    }

    [RelayCommand]
    private void SelectTab(string tabName)
    {
        if (Enum.TryParse<LinuxNavTab>(tabName, out LinuxNavTab parsed))
        {
            CurrentTab = parsed;
        }
    }

    [RelayCommand]
    private void ToggleTheme()
    {
        string next = IsDarkTheme ? "Light" : "Dark";
        _coordinator.SettingsService.Current.Theme = next;
        _ = _coordinator.SettingsService.SaveAsync();
        _coordinator.ApplyTheme(next);
        RefreshStatus();
    }

    [RelayCommand]
    private void DismissBanner() => HasBanner = false;

    private void ShowBanner(string title, string message, string color)
    {
        BannerTitle = title;
        BannerMessage = message;
        BannerColor = color;
        HasBanner = true;
    }

    private void RefreshStatus()
    {
        DeviceAlias = _coordinator.SettingsService.Current.Alias;
        ListeningEndpoint = _coordinator.IsServerRunning
            ? _coordinator.ListeningUrl
            : $"Port {_coordinator.ServerPort} (nieaktywny)";
        IsDarkTheme = !string.Equals(_coordinator.SettingsService.Current.Theme, "Light", StringComparison.OrdinalIgnoreCase);
    }
}
