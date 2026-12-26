using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace FancyToolAva.Services;

/// <summary>独立的单次 TCP 链路测试。正常结束发送 16 字节结束标记，接收端以标记和 EOF 确认完成。</summary>
public sealed class TcpLinkTestService : ILinkTestService
{
    private readonly ILogger<TcpLinkTestService> _logger;
    private readonly LinkTestLifetime _lifetime;

    public bool IsRunning => _lifetime.IsRunning;
    public event Action<LinkTestPhase>? PhaseChanged;
    public event Action<LinkTestSnapshot>? SnapshotUpdated;
    public event Action<LinkTestSummary>? Completed;
    public event Action<string>? Failed;

    public TcpLinkTestService(ILogger<TcpLinkTestService> logger)
    {
        _logger = logger;
        _lifetime = new LinkTestLifetime(logger, summary => Completed?.Invoke(summary));
    }

    public Task StartReceiverAsync(string bindAddress, int port) => _lifetime.StartAsync(() =>
    {
        var listener = new TcpListener(BindEndpoint.RequireAddress(bindAddress), port);
        try
        {
            listener.Start();
            return ct => RunReceiverAsync(listener, ct);
        }
        catch
        {
            listener.Dispose();
            throw;
        }
    });

    public Task StartSenderAsync(string targetAddress, int port, LinkTestOptions options) => _lifetime.StartAsync(() =>
    {
        ArgumentNullException.ThrowIfNull(options);
        var endpoint = new IPEndPoint(BindEndpoint.RequireAddress(targetAddress), port);
        return ct => RunSenderAsync(endpoint, options, ct);
    });

    public Task StopAsync() => _lifetime.StopAsync();

    private async Task<LinkTestSummary> RunReceiverAsync(TcpListener listener, CancellationToken ct)
    {
        var tracker = new LinkTestSnapshotTracker();
        bool finished = false;
        using (listener)
        {
            try
            {
                PhaseChanged?.Invoke(LinkTestPhase.WaitingPeer);
                using var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                PhaseChanged?.Invoke(LinkTestPhase.Transferring);

                var buffer = new byte[64 * 1024];
                var fin = new byte[LinkTestUdpProtocol.HeaderSize];
                LinkTestUdpProtocol.WriteHeader(fin, LinkTestUdpProtocol.FlagFin, 0);
                var tail = new byte[fin.Length];

                while (!ct.IsCancellationRequested)
                {
                    int n = await client.Client.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (n == 0)
                    {
                        if (tracker.TotalBytes >= fin.Length && tail.AsSpan().SequenceEqual(fin))
                        {
                            tracker.Subtract(fin.Length);
                            finished = tracker.HasData;
                        }
                        break;
                    }

                    tracker.Add(n, 0);
                    UpdateTail(tail, buffer, n);
                    if (tracker.DueForSnapshot())
                        SnapshotUpdated?.Invoke(tracker.Emit(LinkTestPhase.Transferring, -1));
                }

                if (!tracker.HasData && !ct.IsCancellationRequested)
                    Failed?.Invoke(LocalizationRegistry.Get("LinkTest.Msg_NoData"));
            }
            catch (Exception) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "TCP link test receiver error");
                Failed?.Invoke(LocalizationRegistry.Get("LinkTest.Msg_ReceiveFail", ex.Message));
            }
        }
        tracker.Stop();
        return BuildSummary(tracker, isSender: false, completed: finished && !ct.IsCancellationRequested);
    }

    private async Task<LinkTestSummary> RunSenderAsync(IPEndPoint endpoint, LinkTestOptions options, CancellationToken ct)
    {
        var tracker = new LinkTestSnapshotTracker();
        bool finished = false;
        bool connected = false;
        try
        {
            PhaseChanged?.Invoke(LinkTestPhase.Connecting);
            using var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            socket.SendBufferSize = 1024 * 1024;
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connect.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, options.ConnectTimeoutSec)));
                await socket.ConnectAsync(endpoint, connect.Token).ConfigureAwait(false);
            }
            connected = true;
            PhaseChanged?.Invoke(LinkTestPhase.Transferring);
            int duration = Math.Max(1, options.DurationSec);
            double durationTicks = duration * (double)Stopwatch.Frequency;
            var pacer = new LinkTestRatePacer(options.RateLimitBps, durationTicks);
            int blockSize = Math.Clamp(options.ChunkSize, 1024, 4 * 1024 * 1024);
            long limit = long.MaxValue;
            if (options.RateLimitBps > 0)
            {
                // 低限速时避免首块远大于整个测试的配额。
                blockSize = (int)Math.Min(blockSize, Math.Max(1, options.RateLimitBps / 10));
                if (options.RateLimitBps <= long.MaxValue / duration)
                    limit = options.RateLimitBps * duration;
            }
            var buffer = new byte[blockSize];
            var sw = Stopwatch.StartNew();
            using (var transfer = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                // 对端已连接但不读取时，SendAsync 可能永久等待。给最后一次写入留出收尾时间。
                transfer.CancelAfter(TimeSpan.FromSeconds((double)duration + 2));
                while (sw.ElapsedTicks < durationTicks && tracker.TotalBytes < limit)
                {
                    int requested = (int)Math.Min(buffer.Length, limit - tracker.TotalBytes);
                    int sent = await socket.SendAsync(buffer.AsMemory(0, requested), transfer.Token).ConfigureAwait(false);
                    if (sent <= 0) throw new SocketException((int)SocketError.ConnectionReset);
                    // TCP 允许短写，只累计实际写入的字节。
                    tracker.Add(sent, 0);
                    if (tracker.DueForSnapshot())
                        SnapshotUpdated?.Invoke(tracker.Emit(LinkTestPhase.Transferring,
                            Math.Clamp(sw.ElapsedTicks / durationTicks, 0, 1)));
                    await pacer.PaceAsync(tracker.TotalBytes, sw.ElapsedTicks, transfer.Token).ConfigureAwait(false);
                }
            }
            tracker.Stop();
            PhaseChanged?.Invoke(LinkTestPhase.Finishing);

            using var finish = CancellationTokenSource.CreateLinkedTokenSource(ct);
            finish.CancelAfter(TimeSpan.FromSeconds(5));
            var fin = new byte[LinkTestUdpProtocol.HeaderSize];
            LinkTestUdpProtocol.WriteHeader(fin, LinkTestUdpProtocol.FlagFin, 0);
            int offset = 0;
            while (offset < fin.Length)
            {
                int sent = await socket.SendAsync(fin.AsMemory(offset), finish.Token).ConfigureAwait(false);
                if (sent <= 0) throw new SocketException((int)SocketError.ConnectionReset);
                offset += sent;
            }
            socket.Shutdown(SocketShutdown.Send);
            int received = await socket.ReceiveAsync(buffer, finish.Token).ConfigureAwait(false);
            finished = received == 0;
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        catch (OperationCanceledException) when (!connected)
        {
            Failed?.Invoke(LocalizationRegistry.Get("LinkTest.Msg_ConnectTimeout", options.ConnectTimeoutSec));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "TCP link test sender error");
            Failed?.Invoke(LocalizationRegistry.Get(connected ? "LinkTest.Msg_SendFail" : "LinkTest.Msg_ConnectFail", ex.Message));
        }
        return BuildSummary(tracker, isSender: true, completed: finished && !ct.IsCancellationRequested);
    }

    /// <summary>维护滚动尾部窗口，兼容结束标记被拆分至多次读取。</summary>
    private static void UpdateTail(byte[] tail, byte[] buffer, int n)
    {
        if (n >= tail.Length)
        {
            Buffer.BlockCopy(buffer, n - tail.Length, tail, 0, tail.Length);
        }
        else
        {
            Array.Copy(tail, n, tail, 0, tail.Length - n);
            Buffer.BlockCopy(buffer, 0, tail, tail.Length - n, n);
        }
    }

    private static LinkTestSummary BuildSummary(LinkTestSnapshotTracker tracker, bool isSender, bool completed) => new()
    {
        TotalBytes = tracker.TotalBytes,
        ElapsedSec = tracker.ElapsedSec,
        AvgBps = tracker.AvgBps,
        Completed = completed,
        IsSender = isSender
    };

    public void Dispose() => _lifetime.Dispose();
}
