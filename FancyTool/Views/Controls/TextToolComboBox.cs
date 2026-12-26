using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace FancyToolAva.Views.Controls;

/// <summary>选项集合刷新时保持原有的有效选择，避免把临时空选改成第一个选项。</summary>
public sealed class TextToolComboBox : ComboBox
{
    protected override Type StyleKeyOverride => typeof(ComboBox);

    public TextToolComboBox() => SelectionChanged += OnSelectionChanged;

    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (SelectedIndex < 0 && Items.Count > 0)
            Dispatcher.UIThread.Post(RestoreSelection, DispatcherPriority.DataBind);
    }

    private void RestoreSelection()
    {
        if (SelectedIndex >= 0 || Items.Count == 0 || !this.IsAttachedToVisualTree()) return;
        // TwoWay 写回时，同值通知会被绑定跳过。等选项稳定后直接重读当前绑定，不能重放旧索引。
        var binding = BindingOperations.GetBindingExpressionBase(this, SelectedIndexProperty)
            ?? BindingOperations.GetBindingExpressionBase(this, SelectedItemProperty);
        binding?.UpdateTarget();
    }
}
