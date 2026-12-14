using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using LocalDrop.Linux.ViewModels;

namespace LocalDrop.Linux.Views;

public partial class SendView : UserControl
{
    public SendView()
    {
        InitializeComponent();
        AddHandler(DragDrop.DropEvent, OnDrop);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.Data.Contains(DataFormats.Files)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is not SendViewModel vm || !e.Data.Contains(DataFormats.Files))
        {
            return;
        }

        IEnumerable<IStorageItem>? items = e.Data.GetFiles();
        if (items is null)
        {
            return;
        }

        List<string> paths = items
            .Select(i => i.TryGetLocalPath())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p!)
            .ToList();

        vm.AddPaths(paths);
    }

    private async void OnPickFilesClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SendViewModel vm)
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
            Title = "Wybierz pliki do wysłania",
            AllowMultiple = true
        });

        vm.AddPaths(files.Select(f => f.TryGetLocalPath()).Where(p => !string.IsNullOrWhiteSpace(p))!);
    }

    private async void OnPickFolderClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SendViewModel vm)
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
            Title = "Wybierz folder do wysłania",
            AllowMultiple = true
        });

        vm.AddPaths(folders.Select(f => f.TryGetLocalPath()).Where(p => !string.IsNullOrWhiteSpace(p))!);
    }
}
