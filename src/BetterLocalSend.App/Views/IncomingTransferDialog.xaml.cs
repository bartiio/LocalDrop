using System.Windows;
using BetterLocalSend.App.Helpers;
using BetterLocalSend.App.ViewModels;
using BetterLocalSend.Core.Models;
using Wpf.Ui.Controls;

namespace BetterLocalSend.App.Views;

public partial class IncomingTransferDialog : FluentWindow
{
    private readonly IncomingTransferDialogViewModel _viewModel;
    private bool _accepted;

    public IncomingTransferDialog(IncomingTransferRequest request)
    {
        InitializeComponent();
        Icon = IconGenerator.AppIcon;
        _viewModel = new IncomingTransferDialogViewModel(request);
        DataContext = _viewModel;
    }

    public IncomingTransferDecision BuildDecision() =>
        _accepted
            ? new IncomingTransferDecision(Accepted: true, TrustDevice: _viewModel.TrustDevice)
            : new IncomingTransferDecision(Accepted: false, TrustDevice: false, RejectReason: "Transfer odrzucony przez użytkownika.");

    private void OnAcceptClick(object sender, RoutedEventArgs e)
    {
        _accepted = true;
        DialogResult = true;
        Close();
    }

    private void OnRejectClick(object sender, RoutedEventArgs e)
    {
        _accepted = false;
        DialogResult = false;
        Close();
    }
}
