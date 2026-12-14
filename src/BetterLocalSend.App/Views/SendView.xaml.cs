using System.Windows;
using System.Windows.Controls;
using BetterLocalSend.App.ViewModels;

namespace BetterLocalSend.App.Views;

public partial class SendView : Page
{
    private readonly SendViewModel _viewModel;

    public SendView(SendViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        DataContext = _viewModel;
    }

    private void OnFilesDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            DropBorder.Opacity = 0.85;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }

        e.Handled = true;
    }

    private void OnFilesDragLeave(object sender, DragEventArgs e)
    {
        DropBorder.Opacity = 1.0;
    }

    private void OnFilesDrop(object sender, DragEventArgs e)
    {
        DropBorder.Opacity = 1.0;
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] droppedPaths)
        {
            _viewModel.AddPaths(droppedPaths);
        }

        e.Handled = true;
    }
}
