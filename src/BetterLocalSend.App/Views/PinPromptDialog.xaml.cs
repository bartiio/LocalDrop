using System.Windows;
using BetterLocalSend.App.Helpers;
using BetterLocalSend.Core.Models;
using Wpf.Ui.Controls;

namespace BetterLocalSend.App.Views;

public partial class PinPromptDialog : FluentWindow
{
    public PinPromptDialog(PeerInfo targetPeer)
    {
        InitializeComponent();
        Icon = IconGenerator.AppIcon;
        PromptDescription.Text = $"Urządzenie {targetPeer.Alias} ({targetPeer.IpAddress}) wymaga podania kodu PIN, aby zaakceptować transfer.";
        Loaded += (_, _) => PinInput.Focus();
    }

    public string? EnteredPin { get; private set; }

    private void OnSubmitClick(object sender, RoutedEventArgs e)
    {
        EnteredPin = PinInput.Password;
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        EnteredPin = null;
        DialogResult = false;
        Close();
    }
}
