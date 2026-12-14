using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalDrop.Core.Models;
using LocalDrop.Linux.Services;
using QRCoder;

namespace LocalDrop.Linux.ViewModels;

public sealed partial class WebShareViewModel : ObservableObject
{
    private readonly LinuxTransferCoordinator _coordinator;

    public WebShareViewModel(LinuxTransferCoordinator coordinator)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _coordinator.StateChanged += RefreshFromServer;
        RefreshFromServer();
    }

    public ObservableCollection<string> SharedPaths { get; } = new();

    [ObservableProperty]
    private bool _isDownloadMode = true;

    [ObservableProperty]
    private bool _isUploadMode;

    [ObservableProperty]
    private string _pin = string.Empty;

    [ObservableProperty]
    private bool _isSharingActive;

    [ObservableProperty]
    private string _shareUrl = string.Empty;

    [ObservableProperty]
    private Bitmap? _qrCodeImage;

    public bool HasNoPaths => SharedPaths.Count == 0;

    partial void OnIsDownloadModeChanged(bool value)
    {
        if (value)
        {
            IsUploadMode = false;
        }
    }

    partial void OnIsUploadModeChanged(bool value)
    {
        if (value)
        {
            IsDownloadMode = false;
        }
    }

    public void AddPaths(IEnumerable<string> paths)
    {
        bool added = false;
        foreach (string path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            string normalized = Path.GetFullPath(path);
            if ((File.Exists(normalized) || Directory.Exists(normalized)) && !SharedPaths.Contains(normalized))
            {
                SharedPaths.Add(normalized);
                added = true;
            }
        }

        if (added)
        {
            OnPropertyChanged(nameof(HasNoPaths));
        }
    }

    [RelayCommand]
    private void RemovePath(string? path)
    {
        if (path is not null && SharedPaths.Remove(path))
        {
            OnPropertyChanged(nameof(HasNoPaths));
        }
    }

    [RelayCommand]
    private void ClearPaths()
    {
        SharedPaths.Clear();
        OnPropertyChanged(nameof(HasNoPaths));
    }

    [RelayCommand]
    private void StartSharing()
    {
        WebShareMode mode = IsDownloadMode ? WebShareMode.Download : WebShareMode.Upload;
        if (mode == WebShareMode.Download && SharedPaths.Count == 0)
        {
            _coordinator.Notify("Brak plików", "Dodaj pliki lub foldery do udostępnienia albo przełącz na tryb skrzynki odbiorczej.", "#F59E0B");
            return;
        }

        try
        {
            string url = _coordinator.StartWebShare(mode, SharedPaths.ToList(), Pin);
            ShareUrl = url;
            QrCodeImage = GenerateQrBitmap(url);
            IsSharingActive = true;
            _coordinator.Notify("Web Share aktywny", "Zeskanuj kod QR telefonem lub otwórz link w przeglądarce.", "#10B981");
        }
        catch (Exception ex)
        {
            _coordinator.Notify("Błąd Web Share", ex.Message, "#EF4444");
        }
    }

    [RelayCommand]
    private void StopSharing()
    {
        _coordinator.StopWebShare();
        IsSharingActive = false;
        ShareUrl = string.Empty;
        QrCodeImage = null;
    }

    private void RefreshFromServer()
    {
        IsSharingActive = _coordinator.TransferServer.WebShare.IsActive;
    }

    private static Bitmap GenerateQrBitmap(string content)
    {
        using var generator = new QRCodeGenerator();
        using QRCodeData data = generator.CreateQrCode(content, QRCodeGenerator.ECCLevel.M);
        var pngQr = new PngByteQRCode(data);
        byte[] pngBytes = pngQr.GetGraphic(8);
        using var ms = new MemoryStream(pngBytes);
        return new Bitmap(ms);
    }
}
