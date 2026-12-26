using Microsoft.Extensions.Logging;

namespace FancyToolAva.ViewModels;

/// <summary>
/// 仅 UI 线程访问等待队列。只为在途的探测持有任务和取消源，
/// 清空或删除后即使原生探测晚返回也不会再发布到已移除的行。
/// </summary>
internal sealed class MediaProbeQueue<T, TInfo>(
    Func<T, CancellationToken, Task<TInfo?>> probe,
    Func<T, bool> isCurrent,
    Action<T, TInfo?> publish,
    ILogger logger, UiOperationTracker activity) where T : class where TInfo : class
{
    private readonly Queue<T> _pending = [];
    private readonly Dictionary<T, CancellationTokenSource> _active = [];
    private readonly int _limit = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);

    public void Add(IEnumerable<T> items)
    {
        foreach (var item in items) _pending.Enqueue(item);
    }

    public bool Suspended { get; private set; }

    public void Suspend() => Suspended = true;

    public void Resume(bool available)
    {
        Suspended = false;
        if (available) Start();
    }

    public void Start()
    {
        while (!Suspended && !activity.Stopping && _pending.Count > 0 && _active.Count < _limit)
            _ = ProcessAsync();
    }

    public void Remove(T item)
    {
        if (_active.TryGetValue(item, out var source)) UiOperationTracker.Cancel(source);
    }

    public void Clear()
    {
        _pending.Clear();
        foreach (var source in _active.Values.ToArray()) UiOperationTracker.Cancel(source);
    }

    private async Task ProcessAsync()
    {
        using var work = activity.Begin();
        while (!Suspended && !activity.Stopping && _pending.TryDequeue(out var item))
        {
            if (!isCurrent(item)) continue;
            using var source = new CancellationTokenSource();
            _active.Add(item, source);
            try
            {
                TInfo? info = null;
                try { info = await probe(item, source.Token); }
                catch (OperationCanceledException) when (source.IsCancellationRequested) { continue; }
                catch (Exception ex) { logger.LogDebug(ex, "媒体信息探测失败"); }
                if (!source.IsCancellationRequested && isCurrent(item)) publish(item, info);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "发布媒体探测结果失败");
            }
            finally
            {
                _active.Remove(item);
            }
        }
    }
}
