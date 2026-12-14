using Avalonia.Controls;
using Avalonia.Interactivity;
using LocalDrop.Core.Models;

namespace LocalDrop.Linux.Views;

public partial class PinPromptWindow : Window
{
    public PinPromptWindow()
    {
        InitializeComponent();
    }

    public PinPromptWindow(PeerInfo targetPeer) : this()
    {
        TargetText.Text = $"Urządzenie: {targetPeer.Alias} ({targetPeer.IpAddress})";
    }

    public string? EnteredPin => PinBox.Text?.Trim();

    private void OnOkClick(object? sender, RoutedEventArgs e) => Close(true);
    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(false);
}
