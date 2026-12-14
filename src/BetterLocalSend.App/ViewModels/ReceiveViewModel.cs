using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using BetterLocalSend.App.Helpers;
using BetterLocalSend.App.Services;
using BetterLocalSend.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wpf.Ui.Controls;

namespace BetterLocalSend.App.ViewModels;

public sealed partial class ReceiveViewModel : ObservableObject
{
    private readonly TransferCoordinatorService _coordinator;

    public ReceiveViewModel(TransferCoordinatorService coordinator)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _coordinator.StateChanged += Refresh;
        _coordinator.SettingsService.SettingsChanged += _ => Refresh();
        History.CollectionChanged += (_, _) => HasHistory = History.Count > 0;
        Refresh();
    }

    public ObservableCollection<TransferHistoryItem> History => _coordinator.History;

    [ObservableProperty]
    private string _listeningUrl = string.Empty;

    [ObservableProperty]
    private bool _isServerRunning;

    [ObservableProperty]
    private string? _serverError;

    [ObservableProperty]
    private string _formattedFingerprint = string.Empty;

    [ObservableProperty]
    private string _downloadDirectory = string.Empty;

    [ObservableProperty]
    private string _deviceAlias = string.Empty;

    [ObservableProperty]
    private bool _hasHistory;

    public void Refresh()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.InvokeAsync(Refresh);
            return;
        }

        ListeningUrl = _coordinator.ListeningUrl;
        IsServerRunning = _coordinator.IsServerRunning;
        ServerError = _coordinator.ServerStartupError;
        FormattedFingerprint = _coordinator.LocalFingerprint;
        DownloadDirectory = _coordinator.SettingsService.Current.DownloadDirectory;
        DeviceAlias = _coordinator.SettingsService.Current.Alias;
        HasHistory = History.Count > 0;
    }

    [RelayCommand]
    private void OpenDownloadFolder()
    {
        try
        {
            string dir = _coordinator.SettingsService.Current.DownloadDirectory;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _coordinator.ShowSnackbar("Błąd otwierania folderu", ex.Message, ControlAppearance.Danger);
        }
    }

    [RelayCommand]
    private void CopyFingerprint()
    {
        try
        {
            Clipboard.SetText(FormattedFingerprint);
            _coordinator.ShowSnackbar("Skopiowano", "Fingerprint SHA-256 został skopiowany do schowka.", ControlAppearance.Success);
        }
        catch (Exception ex)
        {
            _coordinator.ShowSnackbar("Błąd schowka", ex.Message, ControlAppearance.Caution);
        }
    }

    [RelayCommand]
    private void ClearHistory()
    {
        History.Clear();
    }

    public static string FormatBytes(long bytes) => ByteFormatHelper.FormatBytes(bytes);
}
