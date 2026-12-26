using System.Collections;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace FancyToolAva.Views.Controls;

public partial class LogBufferView : UserControl
{
    public static readonly StyledProperty<IEnumerable?> EntriesProperty =
        AvaloniaProperty.Register<LogBufferView, IEnumerable?>(nameof(Entries));

    public static readonly StyledProperty<bool> AutoScrollToEndProperty =
        AvaloniaProperty.Register<LogBufferView, bool>(nameof(AutoScrollToEnd), true);

    private readonly Action _scrollCallback;
    private ScrollViewer? _scrollViewer;
    private bool _scrollPending;
    private bool _attached;
    private bool _pointerDown;

    public IEnumerable? Entries
    {
        get => GetValue(EntriesProperty);
        set => SetValue(EntriesProperty, value);
    }

    public bool AutoScrollToEnd
    {
        get => GetValue(AutoScrollToEndProperty);
        set => SetValue(AutoScrollToEndProperty, value);
    }

    public LogBufferView()
    {
        _scrollCallback = ScrollToNewest;
        InitializeComponent();
        AttachedToVisualTree += OnAttached;
        DetachedFromVisualTree += OnDetached;
        EffectiveViewportChanged += (_, _) => QueueScroll();
        AddHandler(PointerWheelChangedEvent, OnWheel, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyDownEvent, OnLogKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerPressedEvent, (_, _) => _pointerDown = true, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, (_, _) => _pointerDown = false, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (!_attached) return;
        if (change.Property == EntriesProperty)
        {
            if (change.OldValue is INotifyCollectionChanged oldEntries) oldEntries.CollectionChanged -= OnEntriesChanged;
            if (change.NewValue is INotifyCollectionChanged newEntries) newEntries.CollectionChanged += OnEntriesChanged;
        }
        if (change.Property == EntriesProperty || change.Property == AutoScrollToEndProperty) QueueScroll();
    }

    private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _attached = true;
        if (Entries is INotifyCollectionChanged entries) entries.CollectionChanged += OnEntriesChanged;
        QueueScroll();
    }

    private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        if (Entries is INotifyCollectionChanged entries) entries.CollectionChanged -= OnEntriesChanged;
        if (_scrollViewer != null) _scrollViewer.ScrollChanged -= OnScrolled;
        _scrollViewer = null;
        _pointerDown = false;
    }

    // 只有用户主动回看时暂停跟随。悬停、接收新行和虚拟化重新测量不应改变用户选择。
    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (e.Delta.Y > 0 && _scrollViewer is { Offset.Y: > 0 })
            SetCurrentValue(AutoScrollToEndProperty, false);
    }

    private void OnScrolled(object? sender, ScrollChangedEventArgs e)
    {
        if (_pointerDown && e.OffsetDelta.Y < 0 && e.ExtentDelta.Y == 0 && e.ViewportDelta.Y == 0)
            SetCurrentValue(AutoScrollToEndProperty, false);
    }

    private void OnLogKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Up or Key.PageUp or Key.Home)
            SetCurrentValue(AutoScrollToEndProperty, false);
        else if (e.Key == Key.End)
            SetCurrentValue(AutoScrollToEndProperty, true);
    }

    private void OnEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e) => QueueScroll();

    private void QueueScroll()
    {
        if (IsEffectivelyVisible) RequestScroll();
    }

    internal void RequestScroll()
    {
        if (!_attached || !AutoScrollToEnd || _scrollPending) return;
        _scrollPending = true;
        // 同一批可能既淘汰旧行又添加新行。在布局后合并为一次滚动，避免滚到上一批的末尾。
        Dispatcher.UIThread.Post(_scrollCallback, DispatcherPriority.Loaded);
    }

    private void ScrollToNewest()
    {
        _scrollPending = false;
        if (!_attached || !IsEffectivelyVisible || !AutoScrollToEnd) return;
        if (_scrollViewer == null)
        {
            _scrollViewer = LogList.FindDescendantOfType<ScrollViewer>();
            if (_scrollViewer == null) return;
            _scrollViewer.ScrollChanged += OnScrolled;
        }
        _scrollViewer.ScrollToEnd();
    }
}
