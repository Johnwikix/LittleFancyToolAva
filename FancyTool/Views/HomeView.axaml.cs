using Avalonia.Controls;
using Avalonia.Controls.Primitives;

namespace FancyToolAva.Views;

public partial class HomeView : UserControl
{
    public HomeView() => InitializeComponent();

    private void OnToolGridSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        // 按导航栏占用后的实际内容宽度排版，较窄时为英文工具名称留出换行空间。
        if (sender is UniformGrid panel)
            panel.Columns = Math.Clamp((int)(e.NewSize.Width / 268), 1, 4);
    }
}
