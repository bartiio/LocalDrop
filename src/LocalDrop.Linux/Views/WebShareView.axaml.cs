using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using LocalDrop.Linux.ViewModels;

namespace LocalDrop.Linux.Views;

public partial class WebShareView : UserControl
{
    public WebShareView()
    {
        InitializeComponent();
    }

    private async void OnPickFilesClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not WebShareViewModel vm)
        {
            return;
        }

        TopLevel? topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null)
        {
            return;
        }

        IReadOnlyList<IStorageFile> files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Wybierz pliki do udostępnienia",
            AllowMultiple = true
        });

        vm.AddPaths(files.Select(f => f.TryGetLocalPath()).Where(p => !string.IsNullOrWhiteSpace(p))!);
    }

    private async void OnPickFolderClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not WebShareViewModel vm)
        {
            return;
        }

        TopLevel? topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null)
        {
            return;
        }

        IReadOnlyList<IStorageFolder> folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Wybierz folder do udostępnienia",
            AllowMultiple = true
        });

        vm.AddPaths(folders.Select(f => f.TryGetLocalPath()).Where(p => !string.IsNullOrWhiteSpace(p))!);
    }
}
