using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using FancyToolAva.ViewModels;

namespace FancyToolAva.Views.Controls;

public partial class BatchFileQueueView : UserControl
{
    public BatchFileQueueView() => InitializeComponent();

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = DragDropEffects.None;
        if (DataContext is not IBatchFileQueue { IsBusy: false } queue) return;
        foreach (var item in e.DataTransfer.Items)
        {
            if (!item.Contains(DataFormat.File)) continue;
            var file = item.TryGetFile();
            if (file?.TryGetLocalPath() is not { } path || !queue.AcceptPath(path, file is IStorageFolder)) continue;
            e.DragEffects = DragDropEffects.Copy;
            break;
        }
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is not IBatchFileQueue { IsBusy: false } queue) return;
        var paths = new List<string>();
        foreach (var item in e.DataTransfer.Items)
        {
            if (!item.Contains(DataFormat.File)) continue;
            var file = item.TryGetFile();
            if (file?.TryGetLocalPath() is { } path && queue.AcceptPath(path, file is IStorageFolder))
                paths.Add(path);
        }
        if (paths.Count != 0) queue.AddDroppedPaths(paths);
    }
}
