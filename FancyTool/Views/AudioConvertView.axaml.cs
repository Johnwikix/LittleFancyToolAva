using Avalonia.Controls;
using Avalonia.Input;
using FancyToolAva.ViewModels;

namespace FancyToolAva.Views;

public partial class AudioConvertView : UserControl
{
    public AudioConvertView()
    {
        InitializeComponent();
    }

    private void OnDragEnter(object? sender, DragEventArgs e)
    {
        e.DragEffects = CanAccept(e) ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = CanAccept(e) ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is not AudioConvertViewModel { IsBusy: false } vm) return;
        var paths = MediaDrop.LocalPaths(e);
        if (paths.Count > 0) vm.AddDroppedPaths(paths);
    }

    private bool CanAccept(DragEventArgs e) =>
        DataContext is AudioConvertViewModel { IsBusy: false } && MediaDrop.HasFiles(e);
}
