using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace FancyToolAva.Services;

/// <summary>
/// 两种链路测试共享的单次运行生命周期。监听与绑定同步失败时不登记任务，
/// 停止只取消当前运行，并等待它实际释放本次持有的 Socket。
/// </summary>
internal sealed class LinkTestLifetime(ILogger logger, Action<LinkTestSummary> completed) : IDisposable
{
    private sealed class Run
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public Task Task { get; set; } = Task.CompletedTask;
    }

    private readonly Lock _gate = new();
    private Run? _active;
    private bool _disposed;

    public bool IsRunning { get { lock (_gate) return _active is not null; } }

    public Task StartAsync(Func<Func<CancellationToken, Task<LinkTestSummary>>> prepare)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_active is not null)
                throw new InvalidOperationException(LocalizationRegistry.Get("LinkTest.Msg_Busy"));
            var work = prepare();
            var run = new Run();
            _active = run;
            run.Task = Task.Run(() => ExecuteAsync(run, work));
        }
        return Task.CompletedTask;
    }

    private async Task ExecuteAsync(Run run, Func<CancellationToken, Task<LinkTestSummary>> work)
    {
        LinkTestSummary summary;
        try
        {
            summary = await work(run.Cancellation.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Link test callback failed");
            summary = new LinkTestSummary();
        }
        lock (_gate)
        {
            _active = null;
            run.Cancellation.Dispose();
        }
        try { completed(summary); }
        catch (Exception ex) { logger.LogWarning(ex, "Link test completion callback failed"); }
    }

    public Task StopAsync()
    {
        lock (_gate)
        {
            if (_active is not { } run) return Task.CompletedTask;
            run.Cancellation.Cancel();
            return run.Task;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        StopAsync().GetAwaiter().GetResult();
    }
}

/// <summary>按累计字节数限速，最长只等待到本次测试的传输截止时刻。</summary>
internal sealed class LinkTestRatePacer(long bytesPerSecond, double durationTicks)
{
    public async ValueTask PaceAsync(long totalBytes, long elapsedTicks, CancellationToken ct)
    {
        if (bytesPerSecond <= 0) return;
        double plannedTicks = Math.Min(durationTicks, totalBytes / (double)bytesPerSecond * Stopwatch.Frequency);
        double waitMs = (plannedTicks - elapsedTicks) * 1000.0 / Stopwatch.Frequency;
        if (waitMs >= 2 || (plannedTicks >= durationTicks && waitMs > 0))
            await Task.Delay((int)Math.Min(int.MaxValue, Math.Ceiling(waitMs)), ct).ConfigureAwait(false);
    }
}
