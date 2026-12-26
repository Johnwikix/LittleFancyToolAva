using Serilog;

namespace FancyToolAva.ViewModels;

/// <summary>
/// UI 线程上的在途工作计数。退出先封闭入口，再取消，直到最后一项真实工作结束后才允许释放依赖。
/// 页面切换时可能同时存在多个已请求取消的任务，不能只等待最近一次。
/// </summary>
internal sealed class UiOperationTracker
{
    private int _running;
    private TaskCompletionSource? _drain;
    private volatile bool _stopping;

    public bool Stopping => _stopping;

    public Lease Begin()
    {
        ObjectDisposedException.ThrowIf(_stopping, this);
        _running++;
        return new Lease(this);
    }

    public Task Stop()
    {
        _stopping = true;
        if (_running == 0) return Task.CompletedTask;
        return (_drain ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
    }

    public static void Cancel(CancellationTokenSource? source)
    {
        try { source?.Cancel(); }
        catch (ObjectDisposedException) { } // 同一轮取消回调可能已使另一项工作收尾。
        catch (AggregateException ex) { Log.Warning(ex, "后台任务的取消回调失败"); }
    }

    internal sealed class Lease(UiOperationTracker owner) : IDisposable
    {
        private UiOperationTracker? _owner = owner;

        public void Dispose()
        {
            var active = _owner;
            if (active == null) return;
            _owner = null;
            if (--active._running == 0) active._drain?.TrySetResult();
        }
    }
}
