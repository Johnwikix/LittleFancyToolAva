using Avalonia.Controls;
using Avalonia.Interactivity;
using FancyToolAva.ViewModels;

namespace FancyToolAva.Views.Controls;

public partial class TextToolEditor : UserControl
{
    public TextToolEditor() => InitializeComponent();

    private async void OnPastingFromClipboard(object? sender, RoutedEventArgs e)
    {
        if (e.Handled || sender is not TextBox box || DataContext is not TextToolEditorViewModel editor) return;
        e.Handled = true;
        int start = Math.Min(box.SelectionStart, box.SelectionEnd);
        int end = Math.Max(box.SelectionStart, box.SelectionEnd);
        await editor.PasteAsync(start, end, pasted =>
        {
            if (DataContext != editor) return;
            box.SelectionStart = start;
            box.SelectionEnd = end;
            box.SelectedText = pasted;
        });
    }
}
