using Avalonia.Controls;
using FluentAvalonia.UI.Controls;
using FancyToolAva.Models.ViewStates;
using Serilog;

namespace FancyToolAva.Services
{
    public class NavigationFactory : IFANavigationPageFactory
    {
        private readonly Dictionary<Type, Func<Control>> _map = new();
        private object? _previousDataContext;
        private readonly HashSet<Type> _retained = [];

        public void Register<TViewModel, TView>(bool keepAlive = false)
            where TViewModel : class
            where TView : Control, new()
        {
            _map[typeof(TViewModel)] = () => new TView();
            if (keepAlive) _retained.Add(typeof(TViewModel));
            else _retained.Remove(typeof(TViewModel));
        }

        public void Unregister<TViewModel>()
        {
            _map.Remove(typeof(TViewModel));
            _retained.Remove(typeof(TViewModel));
        }

        public Control GetPage(Type srcType)
        {
            throw new NotSupportedException($"GetPage(Type) is not supported. Use GetPageFromObject instead. Type={srcType?.Name}");
        }

        public Control GetPageFromObject(object target)
        {
            if (App.Current is App app && app.TryGetService<ILicenseService>() is { CanUseApplication: false })
                throw new InvalidOperationException(LocalizationRegistry.Get("License.Required"));
            if (!_map.TryGetValue(target.GetType(), out var factory))
                throw new InvalidOperationException($"No view registered for ViewModel type '{target.GetType().Name}'.");

            // 先创建视图。注册或控件构造失败时，原页仍在工作。
            var page = factory();
            var previous = _previousDataContext;
            if (ReferenceEquals(previous, target))
            {
                page.DataContext = target;
                return page;
            }

            var leaving = previous as IViewLifecycle;
            var entering = target as IViewLifecycle;
            bool started = false;
            try
            {
                leaving?.OnNavigatedFrom();
                started = true;
                entering?.OnNavigatedTo();
                page.DataContext = target;
            }
            catch
            {
                if (started && entering != null)
                {
                    try { entering.OnNavigatedFrom(); }
                    catch (Exception ex) { Log.Warning(ex, "回收打开失败的工具 {Tool} 时出错", target.GetType().Name); }
                }
                if (leaving != null)
                {
                    try { leaving.OnNavigatedTo(); }
                    catch (Exception ex) { Log.Warning(ex, "恢复原工具 {Tool} 时出错", previous!.GetType().Name); }
                }
                page.DataContext = null;
                throw;
            }

            _previousDataContext = target;
            if (previous is IDisposable disposable && !_retained.Contains(previous.GetType()))
            {
                try { disposable.Dispose(); }
                catch (Exception ex) { Log.Warning(ex, "释放临时工具 {Tool} 失败", previous.GetType().Name); }
            }
            return page;
        }
    }
}
