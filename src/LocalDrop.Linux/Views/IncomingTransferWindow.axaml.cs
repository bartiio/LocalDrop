using Avalonia.Controls;
using Avalonia.Interactivity;
using LocalDrop.Core.Models;
using LocalDrop.Linux.Helpers;

namespace LocalDrop.Linux.Views;

public partial class IncomingTransferWindow : Window
{
    public IncomingTransferWindow()
    {
        InitializeComponent();
    }

    public IncomingTransferWindow(IncomingTransferRequest request, bool requirePin) : this()
    {
        SenderText.Text = $"Od: {request.Manifest.SenderAlias} ({request.RemoteIp})";
        SummaryText.Text = $"{request.Manifest.Files.Count} plik(ów) • Łącznie: {ByteFormatHelper.FormatBytes(request.Manifest.TotalBytes)}";
        FilesListBox.ItemsSource = request.Manifest.Files
            .Select(f => $"{f.RelativePath}  ({ByteFormatHelper.FormatBytes(f.Size)})")
            .ToList();

        PinPanel.IsVisible = requirePin;
    }

    public IncomingTransferDecision BuildDecision()
    {
        return new IncomingTransferDecision(
            Accepted: true,
            TrustDevice: TrustCheckBox.IsChecked == true);
    }

    private void OnAcceptClick(object? sender, RoutedEventArgs e) => Close(true);
    private void OnDeclineClick(object? sender, RoutedEventArgs e) => Close(false);
}
