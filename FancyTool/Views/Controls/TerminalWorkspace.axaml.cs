using Avalonia.Controls;

namespace FancyToolAva.Views.Controls;

public partial class TerminalWorkspace : UserControl
{
    public TerminalWorkspace()
    {
        InitializeComponent();
        // 链路页切回时视口尺寸可能没变，隐藏期间收到的日志仍需在布局后跟进。
        PropertyChanged += (_, change) =>
        {
            if (change.Property == IsVisibleProperty && IsVisible) LogView.RequestScroll();
        };
    }
}
