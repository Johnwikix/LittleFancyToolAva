using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using FancyToolAva.Services;
using Microsoft.Extensions.Logging.Abstractions;

internal static class LinkTestRegressions
{
    public static async Task RunAsync(Action<string, bool, string> check)
    {
        await CheckUdpStatisticsAsync(check);
        await CheckUdpFinDeadlineAsync(check);
        await CheckStopDuringHandshakeAsync(check);
        await CheckTcpRateAsync(check);
        await CheckStartupFailureAsync(check);
        await CheckRepeatedStopAsync(check);
        await CheckAckAndTcpFinAsync(check);
    }

    private static int FreeUdpPort()
    {
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
    }

    private static async Task SendPacketAsync(UdpClient sender, int port, byte kind, long seq)
    {
        var packet = new byte[kind == LinkTestUdpProtocol.FlagFin ? LinkTestUdpProtocol.HeaderSize : 256];
        LinkTestUdpProtocol.WriteHeader(packet, kind, seq);
        await sender.SendAsync(packet, new IPEndPoint(IPAddress.Loopback, port));
    }

    private static async Task CheckUdpStatisticsAsync(Action<string, bool, string> check)
    {
        using var rx = new UdpLinkTestService(NullLogger<UdpLinkTestService>.Instance);
        int port = FreeUdpPort();
        var result = new TaskCompletionSource<LinkTestSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
        rx.Completed += s => result.TrySetResult(s);
        await rx.StartReceiverAsync("127.0.0.1", port);
        using var first = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var other = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        // 普通 UDP 报文先到，然后合法会话包含乱序、重复、不同来源和无效包。
        await other.SendAsync(new byte[64], new IPEndPoint(IPAddress.Loopback, port));
        await SendPacketAsync(first, port, LinkTestUdpProtocol.FlagData, 0);
        await SendPacketAsync(first, port, LinkTestUdpProtocol.FlagData, 3);
        await SendPacketAsync(first, port, LinkTestUdpProtocol.FlagData, 3);
        await SendPacketAsync(other, port, LinkTestUdpProtocol.FlagData, 1);
        await SendPacketAsync(first, port, 99, 1);
        await SendPacketAsync(first, port, LinkTestUdpProtocol.FlagData, -1);
        await SendPacketAsync(first, port, LinkTestUdpProtocol.FlagFin, 4);
        await SendPacketAsync(first, port, LinkTestUdpProtocol.FlagData, 2);
        await SendPacketAsync(first, port, LinkTestUdpProtocol.FlagData, 4);
        await SendPacketAsync(other, port, LinkTestUdpProtocol.FlagFin, 99);
        var summary = await result.Task.WaitAsync(TimeSpan.FromSeconds(4));
        string detail = $"rx={summary.TotalPackets}, bytes={summary.TotalBytes}, expected={summary.ExpectedPackets}, lost={summary.LostPackets}";
        check("Udp.FilterDuplicateAndForeignDatagrams",
            summary is { Completed: true, TotalPackets: 3, TotalBytes: 768, ExpectedPackets: 4, LostPackets: 1, LossRate: 0.25 }, detail);
        check("Udp.AckOnlySessionPeer", first.Available > 0 && other.Available == 0,
            $"peer={first.Available}, other={other.Available}");
    }

    private static async Task CheckUdpFinDeadlineAsync(Action<string, bool, string> check)
    {
        using var rx = new UdpLinkTestService(NullLogger<UdpLinkTestService>.Instance);
        int port = FreeUdpPort();
        var result = new TaskCompletionSource<LinkTestSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
        rx.Completed += s => result.TrySetResult(s);
        await rx.StartReceiverAsync("127.0.0.1", port);
        using var peer = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await SendPacketAsync(peer, port, LinkTestUdpProtocol.FlagData, 0);
        await SendPacketAsync(peer, port, LinkTestUdpProtocol.FlagFin, 1);
        var sw = Stopwatch.StartNew();
        while (!result.Task.IsCompleted && sw.ElapsedMilliseconds < 1400)
        {
            await Task.Delay(80);
            await SendPacketAsync(peer, port, LinkTestUdpProtocol.FlagFin, 1);
        }
        bool timely = result.Task.IsCompleted;
        if (!timely) await rx.StopAsync();
        var summary = await result.Task.WaitAsync(TimeSpan.FromSeconds(3));
        check("Udp.FinTailDeadline", timely && summary.Completed, $"elapsed={sw.ElapsedMilliseconds}ms");
    }

    private static async Task CheckStopDuringHandshakeAsync(Action<string, bool, string> check)
    {
        using var peer = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)peer.Client.LocalEndPoint!).Port;
        using var tx = new UdpLinkTestService(NullLogger<UdpLinkTestService>.Instance);
        var result = new TaskCompletionSource<LinkTestSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
        tx.Completed += s => result.TrySetResult(s);
        await tx.StartSenderAsync("127.0.0.1", port, new LinkTestOptions { DurationSec = 1, ChunkSize = 1000, RateLimitBps = 10_000 });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (true)
        {
            var packet = await peer.ReceiveAsync(timeout.Token);
            if (LinkTestUdpProtocol.TryReadHeader(packet.Buffer, out byte flags, out _) && flags == LinkTestUdpProtocol.FlagFin)
                break;
        }
        await tx.StopAsync();
        var summary = await result.Task.WaitAsync(TimeSpan.FromSeconds(3));
        check("Udp.StopWhileAwaitingAck", !summary.Completed && summary.TotalBytes > 0,
            $"completed={summary.Completed}, bytes={summary.TotalBytes}");
    }

    private static async Task CheckTcpRateAsync(Action<string, bool, string> check)
    {
        using var peer = new TcpListener(IPAddress.Loopback, 0);
        peer.Start();
        int port = ((IPEndPoint)peer.LocalEndpoint).Port;
        using var tx = new TcpLinkTestService(NullLogger<TcpLinkTestService>.Instance);
        var result = new TaskCompletionSource<LinkTestSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
        tx.Completed += s => result.TrySetResult(s);
        await tx.StartSenderAsync("127.0.0.1", port, new LinkTestOptions { DurationSec = 1, ChunkSize = 65536, RateLimitBps = 4096 });
        using var accepted = await peer.AcceptTcpClientAsync();
        var drain = accepted.GetStream().CopyToAsync(Stream.Null);
        bool timedOut = false;
        try { await drain.WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (TimeoutException) { timedOut = true; }
        accepted.Close();
        if (timedOut) await tx.StopAsync();
        var summary = await result.Task.WaitAsync(TimeSpan.FromSeconds(3));
        check("Tcp.RateLimitHonorsDuration", !timedOut && summary.Completed && summary.TotalBytes is > 0 and <= 4096,
            $"timeout={timedOut}, bytes={summary.TotalBytes}");
    }

    private static async Task CheckStartupFailureAsync(Action<string, bool, string> check)
    {
        using var tcp = new TcpLinkTestService(NullLogger<TcpLinkTestService>.Instance);
        using var udp = new UdpLinkTestService(NullLogger<UdpLinkTestService>.Instance);
        try { await tcp.StartReceiverAsync("127.0.0.1", -1); }
        catch (ArgumentOutOfRangeException) { }
        try { await udp.StartSenderAsync("127.0.0.1", -1, new LinkTestOptions()); }
        catch (ArgumentOutOfRangeException) { }
        check("Link.InvalidPortDoesNotPoisonNextStart", !tcp.IsRunning && !udp.IsRunning,
            $"tcp={tcp.IsRunning}, udp={udp.IsRunning}");
    }

    private static async Task CheckRepeatedStopAsync(Action<string, bool, string> check)
    {
        foreach (ILinkTestService service in new ILinkTestService[]
            {
                new TcpLinkTestService(NullLogger<TcpLinkTestService>.Instance),
                new UdpLinkTestService(NullLogger<UdpLinkTestService>.Instance)
            })
        {
            using (service)
            {
                int summaries = 0;
                int failed = 0;
                int completed = 0;
                service.Completed += summary =>
                {
                    if (summary.Completed) Interlocked.Increment(ref completed);
                    Interlocked.Increment(ref summaries);
                };
                service.Failed += _ => Interlocked.Increment(ref failed);
                for (int i = 0; i < 20; i++)
                {
                    await service.StartReceiverAsync("127.0.0.1", 0);
                    await Task.WhenAll(service.StopAsync(), service.StopAsync()).WaitAsync(TimeSpan.FromSeconds(3));
                }
                check($"Link.{service.GetType().Name}RepeatedStop",
                    !service.IsRunning && summaries == 20 && completed == 0 && failed == 0,
                    $"summaries={summaries}, completed={completed}, failed={failed}");
            }
        }
    }

    private static async Task CheckAckAndTcpFinAsync(Action<string, bool, string> check)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var peer = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var udp = new UdpLinkTestService(NullLogger<UdpLinkTestService>.Instance);
        var udpDone = new TaskCompletionSource<LinkTestSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
        udp.Completed += summary => udpDone.TrySetResult(summary);
        var slow = new LinkTestOptions { DurationSec = 1, ChunkSize = 1000, RateLimitBps = 10_000 };
        await udp.StartSenderAsync("127.0.0.1", ((IPEndPoint)peer.Client.LocalEndPoint!).Port, slow);
        while (true)
        {
            var packet = await peer.ReceiveAsync(timeout.Token);
            if (!LinkTestUdpProtocol.TryReadHeader(packet.Buffer, out byte flags, out long seq)
                || flags != LinkTestUdpProtocol.FlagFin) continue;

            var ack = new byte[LinkTestUdpProtocol.FinAckPacketSize];
            LinkTestUdpProtocol.WriteFinAck(ack, seq + 1, 0, seq);
            await peer.SendAsync(ack, packet.RemoteEndPoint);
            LinkTestUdpProtocol.WriteFinAck(ack, seq - 1, (seq - 1) * 1000, seq - 1);
            await peer.SendAsync(ack, packet.RemoteEndPoint);
            break;
        }
        var udpSummary = await udpDone.Task.WaitAsync(timeout.Token);
        check("Udp.RejectInconsistentAck", udpSummary is { Completed: true, HasRemoteStats: true, LostPackets: 1 },
            $"completed={udpSummary.Completed}, lost={udpSummary.LostPackets}");

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var tcp = new TcpLinkTestService(NullLogger<TcpLinkTestService>.Instance);
        var tcpDone = new TaskCompletionSource<LinkTestSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
        tcp.Completed += summary => tcpDone.TrySetResult(summary);
        await tcp.StartSenderAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, slow);
        using var accepted = await listener.AcceptTcpClientAsync(timeout.Token);
        await accepted.GetStream().CopyToAsync(Stream.Null, timeout.Token);
        await tcp.StopAsync().WaitAsync(timeout.Token);
        var tcpSummary = await tcpDone.Task.WaitAsync(timeout.Token);
        check("Tcp.StopWhileAwaitingEof", tcpSummary is { Completed: false, TotalBytes: > 0 },
            $"completed={tcpSummary.Completed}, bytes={tcpSummary.TotalBytes}");
    }
}
