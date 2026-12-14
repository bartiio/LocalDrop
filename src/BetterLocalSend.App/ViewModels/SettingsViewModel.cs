using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using BetterLocalSend.App.Services;
using BetterLocalSend.Core.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Wpf.Ui.Controls;

namespace BetterLocalSend.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly TransferCoordinatorService _coordinator;

    public SettingsViewModel(TransferCoordinatorService coordinator)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        LoadFromSettings();
    }

    public ObservableCollection<TrustedDeviceEntry> TrustedDevices { get; } = new();

    [ObservableProperty]
    private string _alias = string.Empty;

    [ObservableProperty]
    private string _downloadDirectory = string.Empty;

    [ObservableProperty]
    private string _portText = "53318";

    [ObservableProperty]
    private int _defaultThreadCount = 8;

    [ObservableProperty]
    private int _defaultChunkSizeMb = 4;

    [ObservableProperty]
    private bool _requirePin;

    [ObservableProperty]
    private string _newPin = string.Empty;

    [ObservableProperty]
    private bool _hasPinConfigured;

    [ObservableProperty]
    private bool _isDarkTheme = true;

    [ObservableProperty]
    private bool _registerContextMenu;

    [ObservableProperty]
    private bool _minimizeToTray = true;

    [ObservableProperty]
    private bool _hasTrustedDevices;

    public void LoadFromSettings()
    {
        AppSettings s = _coordinator.SettingsService.Current;
        Alias = s.Alias;
        DownloadDirectory = s.DownloadDirectory;
        PortText = s.Port.ToString(CultureInfo.InvariantCulture);
        DefaultThreadCount = s.DefaultThreadCount;
        DefaultChunkSizeMb = s.DefaultChunkSizeMb;
        RequirePin = s.RequirePin;
        HasPinConfigured = !string.IsNullOrEmpty(s.PinHash);
        NewPin = string.Empty;
        IsDarkTheme = !string.Equals(s.Theme, "Light", StringComparison.OrdinalIgnoreCase);
        RegisterContextMenu = _coordinator.ExplorerContextMenuService.IsRegistered() || s.RegisterContextMenu;
        MinimizeToTray = s.MinimizeToTray;

        TrustedDevices.Clear();
        foreach (TrustedDeviceEntry entry in s.TrustedDevices)
        {
            TrustedDevices.Add(entry);
        }

        HasTrustedDevices = TrustedDevices.Count > 0;
    }

    [RelayCommand]
    private void BrowseDownloadFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Wybierz domyślny folder pobierania",
            InitialDirectory = Directory.Exists(DownloadDirectory) ? DownloadDirectory : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };

        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            DownloadDirectory = dialog.FolderName;
        }
    }

    [RelayCommand]
    private void UntrustDevice(TrustedDeviceEntry? entry)
    {
        if (entry is null)
        {
            return;
        }

        _coordinator.SettingsService.UntrustDevice(entry.DeviceId);
        _coordinator.DiscoveryService.RefreshTrustStates();
        TrustedDevices.Remove(entry);
        HasTrustedDevices = TrustedDevices.Count > 0;
        _coordinator.ShowSnackbar("Usunięto zaufanie", $"Urządzenie {entry.Alias} zostało usunięte z listy zaufanych.", ControlAppearance.Info);
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (string.IsNullOrWhiteSpace(Alias))
        {
            _coordinator.ShowSnackbar("Nieprawidłowy alias", "Nazwa urządzenia nie może być pusta.", ControlAppearance.Caution);
            return;
        }

        if (!int.TryParse(PortText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedPort) ||
            parsedPort is < 1 or > 65535)
        {
            _coordinator.ShowSnackbar("Nieprawidłowy port", "Port musi być liczbą całkowitą z zakresu 1–65535.", ControlAppearance.Caution);
            return;
        }

        if (string.IsNullOrWhiteSpace(DownloadDirectory))
        {
            _coordinator.ShowSnackbar("Nieprawidłowy folder", "Wybierz poprawny folder pobierania.", ControlAppearance.Caution);
            return;
        }

        try
        {
            Directory.CreateDirectory(DownloadDirectory);
        }
        catch (Exception ex)
        {
            _coordinator.ShowSnackbar("Błąd folderu pobierania", ex.Message, ControlAppearance.Danger);
            return;
        }

        if (RequirePin && string.IsNullOrEmpty(NewPin) && !HasPinConfigured)
        {
            _coordinator.ShowSnackbar("Brak kodu PIN", "Wpisz kod PIN przed włączeniem wymogu PIN.", ControlAppearance.Caution);
            return;
        }

        (bool menuOk, string? menuError) = _coordinator.ExplorerContextMenuService.SetEnabled(RegisterContextMenu);
        if (!menuOk)
        {
            _coordinator.ShowSnackbar("Menu kontekstowe", menuError ?? "Nie udało się zapisać wpisów rejestru.", ControlAppearance.Caution);
        }

        AppSettings current = _coordinator.SettingsService.Current;
        int oldPort = current.Port;

        current.Alias = Alias.Trim();
        current.DownloadDirectory = Path.GetFullPath(DownloadDirectory.Trim());
        current.Port = parsedPort;
        current.DefaultThreadCount = Math.Clamp(DefaultThreadCount, 1, 16);
        current.DefaultChunkSizeMb = Math.Clamp(DefaultChunkSizeMb, 1, 16);
        current.RequirePin = RequirePin;
        current.Theme = IsDarkTheme ? "Dark" : "Light";
        current.RegisterContextMenu = menuOk ? RegisterContextMenu : current.RegisterContextMenu;
        current.MinimizeToTray = MinimizeToTray;

        if (!string.IsNullOrEmpty(NewPin))
        {
            _coordinator.SettingsService.SetPin(NewPin);
            HasPinConfigured = true;
            NewPin = string.Empty;
        }
        else
        {
            await _coordinator.SettingsService.SaveAsync();
        }

        _coordinator.ApplyTheme(current.Theme);

        bool serverRestarted = true;
        if (oldPort != parsedPort)
        {
            serverRestarted = await _coordinator.RestartServerAsync(parsedPort);
        }
        else
        {
            await _coordinator.DiscoveryService.AnnounceNowAsync();
        }

        if (serverRestarted)
        {
            _coordinator.ShowSnackbar("Zapisano ustawienia", "Konfiguracja została zapisana i zastosowana.", ControlAppearance.Success);
        }
    }
}
