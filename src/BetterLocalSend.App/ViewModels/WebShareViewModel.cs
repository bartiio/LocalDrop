using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using BetterLocalSend.App.Services;
using BetterLocalSend.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using QRCoder;
using Wpf.Ui.Controls;

namespace BetterLocalSend.App.ViewModels;

public sealed partial class WebShareViewModel : ObservableObject
{
    private readonly TransferCoordinatorService _coordinator;

    public WebShareViewModel(TransferCoordinatorService coordinator)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        SharedPaths.CollectionChanged += (_, _) => HasSharedPaths = SharedPaths.Count > 0;
    }

    public ObservableCollection<string> SharedPaths { get; } = new();

    [ObservableProperty]
    private bool _isActive;

    [ObservableProperty]
    private int _selectedModeIndex = 2; // 0 = Download, 1 = Upload (Inbox), 2 = Both

    [ObservableProperty]
    private string _pin = string.Empty;

    [ObservableProperty]
    private string _shareUrl = string.Empty;

    [ObservableProperty]
    private BitmapImage? _qrCodeImage;

    [ObservableProperty]
    private bool _hasSharedPaths;

    public string ToggleButtonText => IsActive ? "Zatrzymaj Web Share" : "Uruchom Web Share i generuj QR";

    private WebShareMode SelectedMode => SelectedModeIndex switch
    {
        0 => WebShareMode.Download,
        1 => WebShareMode.Upload,
        _ => WebShareMode.Both
    };

    [RelayCommand]
    private void AddFiles()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Wybierz pliki do udostępnienia przez WWW/QR",
            Multiselect = true,
            CheckFileExists = true
        };

        if (dialog.ShowDialog() == true)
        {
            AddUniquePaths(dialog.FileNames);
        }
    }

    [RelayCommand]
    private void AddFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Wybierz folder do udostępnienia przez WWW/QR",
            Multiselect = true
        };

        if (dialog.ShowDialog() == true)
        {
            if (dialog.FolderNames is { Length: > 0 })
            {
                AddUniquePaths(dialog.FolderNames);
            }
            else if (!string.IsNullOrWhiteSpace(dialog.FolderName))
            {
                AddUniquePaths([dialog.FolderName]);
            }
        }
    }

    [RelayCommand]
    private void RemovePath(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            SharedPaths.Remove(path);
        }
    }

    [RelayCommand]
    private void ClearPaths()
    {
        SharedPaths.Clear();
    }

    [RelayCommand]
    private void ToggleWebShare()
    {
        if (IsActive)
        {
            _coordinator.StopWebShare();
            IsActive = false;
            ShareUrl = string.Empty;
            QrCodeImage = null;
            OnPropertyChanged(nameof(ToggleButtonText));
            _coordinator.ShowSnackbar("Web Share zatrzymany", "Sesja przeglądarkowa została wyłączona.", ControlAppearance.Info);
            return;
        }

        if (SelectedMode == WebShareMode.Download && SharedPaths.Count == 0)
        {
            _coordinator.ShowSnackbar(
                "Brak udostępnionych plików",
                "Dodaj co najmniej jeden plik lub folder albo wybierz tryb Skrzynki odbiorczej.",
                ControlAppearance.Caution);
            return;
        }

        try
        {
            string url = _coordinator.StartWebShare(SelectedMode, SharedPaths, Pin);
            ShareUrl = url;
            QrCodeImage = GenerateQrBitmap(url);
            IsActive = true;
            OnPropertyChanged(nameof(ToggleButtonText));
            _coordinator.ShowSnackbar("Web Share aktywny", "Zeskanuj kod QR telefonem lub otwórz link w przeglądarce.", ControlAppearance.Success);
        }
        catch (Exception ex)
        {
            _coordinator.ShowSnackbar("Błąd Web Share", ex.Message, ControlAppearance.Danger);
        }
    }

    [RelayCommand]
    private void CopyUrl()
    {
        if (string.IsNullOrWhiteSpace(ShareUrl))
        {
            return;
        }

        try
        {
            Clipboard.SetText(ShareUrl);
            _coordinator.ShowSnackbar("Skopiowano link", "Adres Web Share skopiowany do schowka.", ControlAppearance.Success);
        }
        catch (Exception ex)
        {
            _coordinator.ShowSnackbar("Błąd schowka", ex.Message, ControlAppearance.Caution);
        }
    }

    private void AddUniquePaths(IEnumerable<string> paths)
    {
        foreach (string path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            string full = Path.GetFullPath(path);
            if (!SharedPaths.Any(p => string.Equals(p, full, StringComparison.OrdinalIgnoreCase)))
            {
                SharedPaths.Add(full);
            }
        }
    }

    private static BitmapImage GenerateQrBitmap(string url)
    {
        using var generator = new QRCodeGenerator();
        using QRCodeData qrData = generator.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
        using var pngQr = new PngByteQRCode(qrData);
        byte[] pngBytes = pngQr.GetGraphic(10);

        using var ms = new MemoryStream(pngBytes);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = ms;
        image.EndInit();
        image.Freeze();
        return image;
    }
}
