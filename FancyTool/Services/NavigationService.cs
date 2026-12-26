using Avalonia.Threading;
using FancyToolAva.ViewModels;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Media.Animation;
using FluentAvalonia.UI.Navigation;

namespace FancyToolAva.Services
{
    public class NavigationService
    {
        public static NavigationService Instance { get; } = new();

        private FAFrame? _frame;
        private FANavigationView? _sidebar;

        public void SetFrame(FAFrame frame, FANavigationView sidebar)
        {
            _frame = frame;
            _sidebar = sidebar;
        }

        public void ClearFrame(FAFrame frame)
        {
            if (!ReferenceEquals(_frame, frame)) return;
            _frame = null;
            _sidebar = null;
        }

        internal void RestoreSelection(object rejected)
        {
            var sidebar = _sidebar;
            if (sidebar == null) return;
            // 绑定源的值没有变化，单发属性通知会被去重。等侧栏完成回写后，只撤回失败的那次选择。
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_sidebar, sidebar) && ReferenceEquals(sidebar.SelectedItem, rejected) &&
                    sidebar.DataContext is MainWindowViewModel { IsStopping: false } main)
                    sidebar.SetCurrentValue(FANavigationView.SelectedItemProperty, main.SelectedPage);
            });
        }

        public bool NavigateFromContext(object dataContext, FANavigationTransitionInfo? transition = null)
        {
            if (App.Current is App app && app.TryGetService<ILicenseService>() is { CanUseApplication: false })
                return false;
            // 主窗口在 Loaded 时会应用先于 Frame 创建的选择。
            if (_frame == null) return true;

            return _frame.NavigateFromObject(dataContext, new FAFrameNavigationOptions
            {
                IsNavigationStackEnabled = false,
                TransitionInfoOverride = transition ?? new FAEntranceNavigationTransitionInfo()
            });
        }
    }
}
