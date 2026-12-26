using Serilog;

namespace FancyToolAva.Services;

/// <summary>
/// 跟踪会话的在途操作。关闭时先取消并关闭句柄，再等待真实工作完成。
/// 此集合仅登记启停、发送、保存与连接循环，不在每个接收报文上创建任务。
/// </summary>
internal sealed class TerminalOperations
{
    private readonly Lock _gate = new();
    private readonly HashSet<Task> _pending = [];

    public Task Track(Task task)
    {
        if (task.IsCompletedSuccessfully || task.IsCanceled) return task;
        lock (_gate)
        {
            if (!_pending.Add(task)) return task;
        }
        _ = ObserveAsync(task);
        return task;
    }

    private async Task ObserveAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Warning(ex, "通信后台操作结束时发生异常"); }
        finally
        {
            lock (_gate) _pending.Remove(task);
        }
    }

    public async Task DrainAsync()
    {
        while (true)
        {
            Task[] pending;
            lock (_gate)
            {
                _pending.RemoveWhere(static task => task.IsCompleted);
                if (_pending.Count == 0) return;
                pending = [.. _pending];
            }
            try { await Task.WhenAll(pending).ConfigureAwait(false); }
            catch (Exception) { /* ObserveAsync 逐项观察。仍要收尾在途连接新登记的读取循环。 */ }
        }
    }
}
