using BetterLocalSend.App.Helpers;
using BetterLocalSend.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace BetterLocalSend.App.ViewModels;

public sealed record IncomingFileDisplayItem(string RelativePath, string SizeText);

public sealed partial class IncomingTransferDialogViewModel : ObservableObject
{
    public IncomingTransferDialogViewModel(IncomingTransferRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        Request = request;

        SenderAlias = string.IsNullOrWhiteSpace(request.Manifest.SenderAlias)
            ? "Nieznane urządzenie"
            : request.Manifest.SenderAlias;
        RemoteIp = string.IsNullOrWhiteSpace(request.RemoteIp) ? "LAN" : request.RemoteIp;
        Fingerprint = string.IsNullOrWhiteSpace(request.PeerFingerprint)
            ? "Brak fingerprintu"
            : FormatShortFingerprint(request.PeerFingerprint);
        FullFingerprint = request.PeerFingerprint ?? string.Empty;
        FileCount = request.Manifest.Files.Count;
        TotalSizeText = ByteFormatHelper.FormatBytes(request.Manifest.TotalBytes);
        PinRequired = request.PinRequired;
        PinStatusText = request.PinRequired
            ? "PIN zweryfikowany poprawnie"
            : "PIN nie jest wymagany";

        Files = request.Manifest.Files
            .Take(100)
            .Select(f => new IncomingFileDisplayItem(f.RelativePath, ByteFormatHelper.FormatBytes(f.Size)))
            .ToArray();
        HasMoreFiles = request.Manifest.Files.Count > 100;
        ExtraFilesCount = Math.Max(0, request.Manifest.Files.Count - 100);
    }

    public IncomingTransferRequest Request { get; }
    public string SenderAlias { get; }
    public string RemoteIp { get; }
    public string Fingerprint { get; }
    public string FullFingerprint { get; }
    public int FileCount { get; }
    public string TotalSizeText { get; }
    public bool PinRequired { get; }
    public string PinStatusText { get; }
    public IReadOnlyList<IncomingFileDisplayItem> Files { get; }
    public bool HasMoreFiles { get; }
    public int ExtraFilesCount { get; }

    [ObservableProperty]
    private bool _trustDevice;

    [ObservableProperty]
    private string _pinCode = string.Empty;

    private static string FormatShortFingerprint(string fp)
    {
        string clean = fp.Replace(":", string.Empty, StringComparison.Ordinal);
        return clean.Length > 16
            ? $"{clean[..8]}...{clean[^8..]}"
            : clean;
    }
}
