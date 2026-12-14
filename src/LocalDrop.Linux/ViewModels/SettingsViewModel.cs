using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalDrop.Core.Models;
using LocalDrop.Core.Storage;
using LocalDrop.Linux.Services;

namespace LocalDrop.Linux.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly LinuxTransferCoordinator _coordinator;

    public SettingsViewModel(LinuxTransferCoordinator coordinator)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        LoadFromSettings();
    }

    public ObservableCollection<string> TrustedDeviceIds { get; } = new();

    [ObservableProperty]
    private string _alias = string.Empty;

    [ObservableProperty]
    private string _downloadDirectory = string.Empty;

    [ObservableProperty]
    private int _port = 53318;

    [ObservableProperty]
    private int _defaultThreadCount = 8;

    [ObservableProperty]
    private int _defaultChunkSizeMb = 4;

    [ObservableProperty]
    private bool _requirePin;

    [ObservableProperty]
    private string _newPin = string.Empty;

    [ObservableProperty]
    private bool _minimizeToTray = true;

    [ObservableProperty]
    private bool _isDarkTheme = true;

    [ObservableProperty]
    private bool _desktopIntegrationEnabled;

    [ObservableProperty]
    private string _fingerprint = string.Empty;

    public bool HasNoTrustedDevices => TrustedDeviceIds.Count == 0;

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        AppSettings current = _coordinator.SettingsService.Current;
        int oldPort = current.Port;
        int targetPort = Math.Clamp(Port, 1024, 65535);
        int threads = Math.Clamp(DefaultThreadCount, 1, 16);
        int chunkMb = Math.Clamp(DefaultChunkSizeMb, 1, 16);
        string theme = IsDarkTheme ? "Dark" : "Light";

        if (RequirePin && string.IsNullOrWhiteSpace(NewPin) && string.IsNullOrWhiteSpace(current.PinHash))
        {
            _coordinator.Notify("Wymagany PIN", "Wpisz kod PIN przed włączeniem ochrony PIN-em.", "#F59E0B");
            return;
        }

        current.Alias = string.IsNullOrWhiteSpace(Alias) ? Environment.MachineName : Alias.Trim();
        current.DownloadDirectory = string.IsNullOrWhiteSpace(DownloadDirectory) ? current.DownloadDirectory : DownloadDirectory.Trim();
        current.Port = targetPort;
        current.DefaultThreadCount = threads;
        current.DefaultChunkSizeMb = chunkMb;
        current.RequirePin = RequirePin;
        current.MinimizeToTray = MinimizeToTray;
        current.Theme = theme;

        if (!string.IsNullOrWhiteSpace(NewPin))
        {
            _coordinator.SettingsService.SetPin(NewPin.Trim());
            NewPin = string.Empty;
        }
        else
        {
            if (!RequirePin)
            {
                _coordinator.SettingsService.SetPin(null);
            }
            else
            {
                await _coordinator.SettingsService.SaveAsync();
            }
        }

        _coordinator.ApplyTheme(theme);

        if (targetPort != oldPort)
        {
            await _coordinator.RestartServerAsync(targetPort);
        }
        else
        {
            await _coordinator.RefreshDiscoveryAsync();
        }

        _coordinator.Notify("Zapisano ustawienia", "Konfiguracja Local Drop została zapisana.", "#10B981");
    }

    [RelayCommand]
    private void ToggleDesktopIntegration()
    {
        (bool ok, string msg) = _coordinator.DesktopIntegrationService.SetEnabled(DesktopIntegrationEnabled);
        if (!ok)
        {
            DesktopIntegrationEnabled = _coordinator.DesktopIntegrationService.IsRegistered();
            _coordinator.Notify("Integracja Linux Mint", msg, "#F59E0B");
        }
        else
        {
            _coordinator.Notify("Integracja Linux Mint", msg, "#10B981");
        }
    }

    [RelayCommand]
    private void RemoveTrustedDevice(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return;
        }

        _coordinator.SettingsService.UntrustDevice(deviceId);
        _coordinator.DiscoveryService.RefreshTrustStates();
        TrustedDeviceIds.Remove(deviceId);
        OnPropertyChanged(nameof(HasNoTrustedDevices));
    }

    private void LoadFromSettings()
    {
        AppSettings s = _coordinator.SettingsService.Current;
        Alias = s.Alias;
        DownloadDirectory = s.DownloadDirectory;
        Port = s.Port;
        DefaultThreadCount = s.DefaultThreadCount;
        DefaultChunkSizeMb = Math.Clamp(s.DefaultChunkSizeMb, 1, 16);
        RequirePin = s.RequirePin;
        MinimizeToTray = s.MinimizeToTray;
        IsDarkTheme = !string.Equals(s.Theme, "Light", StringComparison.OrdinalIgnoreCase);
        DesktopIntegrationEnabled = _coordinator.DesktopIntegrationService.IsRegistered();
        Fingerprint = _coordinator.LocalFingerprint;

        TrustedDeviceIds.Clear();
        foreach (TrustedDeviceEntry entry in s.TrustedDevices)
        {
            TrustedDeviceIds.Add(entry.DeviceId);
        }

        OnPropertyChanged(nameof(HasNoTrustedDevices));
    }
}
