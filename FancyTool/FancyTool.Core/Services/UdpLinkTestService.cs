using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace FancyToolAva.Services;

/// <summary>
/// 独立的 UDP 链路测试。只统计首个有效发送端的数据，按序号去重；
/// 收到 FIN 后在固定窗口内接纳乱序包，再向该发送端回传统计。
/// </summary>
public sealed class UdpLinkTestService : ILinkTestService
{
    private readonly ILogger<UdpLinkTestService> _logger;
    private readonly LinkTestLifetime _lifetime;

    public bool IsRunning => _lifetime.IsRunning;
    public event Action<LinkTestPhase>? PhaseChanged;
    public event Action<LinkTestSnapshot>? SnapshotUpdated;
    public event Action<LinkTestSummary>? Completed;
    public event Action<string>? Failed;

    public UdpLinkTestService(ILogger<UdpLinkTestService> logger)
    {
        _logger = logger;
        _lifetime = new LinkTestLifetime(logger, summary => Completed?.Invoke(summary));
    }

    public Task StartReceiverAsync(string bindAddress, int port) => _lifetime.StartAsync(() =>
    {
        var endpoint = new IPEndPoint(BindEndpoint.RequireAddress(bindAddress), port);
        var socket = new Socket(endpoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.ReceiveBufferSize = LinkTestUdpProtocol.ReceiveBufferBytes;
            socket.Bind(endpoint);
            return ct => RunReceiverAsync(socket, ct);
        }
        catch
        {
            socket.Dispose();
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

    private async Task<LinkTestSummary> RunReceiverAsync(Socket socket, CancellationToken ct)
    {
        var tracker = new LinkTestSnapshotTracker();
        var received = new LinkTestSequenceWindow();
        long maxSeq = -1;
        long declared = -1;
        bool finished = false;
        using (socket)
        using (ct.Register(static state => ((Socket)state!).Dispose(), socket))
        {
            try
            {
                PhaseChanged?.Invoke(LinkTestPhase.WaitingPeer);
                socket.ReceiveTimeout = LinkTestUdpProtocol.ReceiveTimeoutMs;
                var buffer = new byte[65_535];
                // 复用地址容器。仅锁定首个合法对端时创建一次 IPEndPoint。
                EndPoint template = new IPEndPoint(socket.AddressFamily == AddressFamily.InterNetwork
                    ? IPAddress.Any : IPAddress.IPv6Any, 0);
                SocketAddress remote = template.Serialize();
                SocketAddress? sender = null;
                EndPoint? senderEndpoint = null;
                long deadline = Environment.TickCount64 + LinkTestUdpProtocol.FirstPacketTimeoutMs;

                while (!ct.IsCancellationRequested)
                {
                    long remaining = deadline - Environment.TickCount64;
                    if (remaining <= 0) break;
                    if (declared >= 0)
                        socket.ReceiveTimeout = (int)Math.Min(remaining, LinkTestUdpProtocol.ReceiveTimeoutMs);
                    int n;
                    try
                    {
                        n = socket.ReceiveFrom(buffer, SocketFlags.None, remote);
                    }
                    catch (SocketException ex) when (ex.SocketErrorCode is SocketError.TimedOut or SocketError.ConnectionReset)
                    {
                        if (declared < 0 && tracker.DueForSnapshot())
                            SnapshotUpdated?.Invoke(tracker.Emit(LinkTestPhase.Transferring, -1));
                        continue;
                    }
                    if (sender is not null && !sender.Equals(remote)) continue;
                    if (!LinkTestUdpProtocol.TryReadHeader(buffer.AsSpan(0, n), out byte kind, out long seq)) continue;
                    if (kind == LinkTestUdpProtocol.FlagFinAck) continue;
                    if (kind == LinkTestUdpProtocol.FlagFin)
                    {
                        if (n != LinkTestUdpProtocol.HeaderSize || declared >= 0 || seq <= maxSeq) continue;
                    }
                    else if (n is < LinkTestUdpProtocol.MinPacketSize or > LinkTestUdpProtocol.MaxPacketSize)
                        continue;

                    if (sender is null)
                    {
                        senderEndpoint = template.Create(remote);
                        sender = senderEndpoint.Serialize();
                        PhaseChanged?.Invoke(LinkTestPhase.Transferring);
                    }

                    if (kind == LinkTestUdpProtocol.FlagFin)
                    {
                        declared = seq;
                        tracker.Stop();
                        deadline = Environment.TickCount64 + LinkTestUdpProtocol.FinTailMs;
                        PhaseChanged?.Invoke(LinkTestPhase.Finishing);
                        continue;
                    }
                    if (declared >= 0 && (seq >= declared || Environment.TickCount64 >= deadline)) continue;
                    if (!received.TryAdd(seq)) continue;

                    if (declared < 0) deadline = Environment.TickCount64 + LinkTestUdpProtocol.IdleTimeoutMs;
                    tracker.Add(n);
                    maxSeq = Math.Max(maxSeq, seq);
                    if (declared < 0 && tracker.DueForSnapshot())
                        SnapshotUpdated?.Invoke(tracker.Emit(LinkTestPhase.Transferring, -1));
                }

                if (declared >= 0 && senderEndpoint is not null && !ct.IsCancellationRequested)
                {
                    await SendFinAckAsync(socket, senderEndpoint, tracker.TotalPackets, tracker.TotalBytes, maxSeq, ct)
                        .ConfigureAwait(false);
                    finished = true;
                }
                if (!tracker.HasData && !ct.IsCancellationRequested)
                    Failed?.Invoke(LocalizationRegistry.Get("LinkTest.Msg_NoData"));
            }
            catch (Exception) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "UDP link test receiver error");
                Failed?.Invoke(LocalizationRegistry.Get("LinkTest.Msg_ReceiveFail", ex.Message));
            }
        }

        long lost = declared > 0 ? Math.Max(0, declared - tracker.TotalPackets) : -1;
        return new LinkTestSummary
        {
            TotalBytes = tracker.TotalBytes,
            TotalPackets = tracker.TotalPackets,
            ExpectedPackets = declared,
            LostPackets = lost,
            LossRate = declared > 0 ? (double)lost / declared : -1,
            ElapsedSec = tracker.ElapsedSec,
            AvgBps = tracker.AvgBps,
            Completed = finished && !ct.IsCancellationRequested,
            IsSender = false
        };
    }

    private async Task<LinkTestSummary> RunSenderAsync(IPEndPoint endpoint, LinkTestOptions options, CancellationToken ct)
    {
        var tracker = new LinkTestSnapshotTracker();
        long remotePackets = -1;
        bool finished = false;
        try
        {
            int packetSize = Math.Clamp(options.ChunkSize, LinkTestUdpProtocol.MinPacketSize, LinkTestUdpProtocol.MaxPacketSize);
            using var socket = new Socket(endpoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            socket.SendBufferSize = LinkTestUdpProtocol.ReceiveBufferBytes;
            socket.Connect(endpoint);
            PhaseChanged?.Invoke(LinkTestPhase.Transferring);
            var packet = new byte[packetSize];
            for (int i = LinkTestUdpProtocol.HeaderSize; i < packet.Length; i++)
                packet[i] = (byte)i;

            double durationTicks = Math.Max(1, options.DurationSec) * (double)Stopwatch.Frequency;
            var pacer = new LinkTestRatePacer(options.RateLimitBps, durationTicks);
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedTicks < durationTicks)
            {
                LinkTestUdpProtocol.WriteHeader(packet, LinkTestUdpProtocol.FlagData, tracker.TotalPackets);
                int sent = await socket.SendAsync(packet, ct).ConfigureAwait(false);
                tracker.Add(sent);
                if (tracker.DueForSnapshot())
                    SnapshotUpdated?.Invoke(tracker.Emit(LinkTestPhase.Transferring,
                        Math.Clamp(sw.ElapsedTicks / durationTicks, 0, 1)));
                await pacer.PaceAsync(tracker.TotalBytes, sw.ElapsedTicks, ct).ConfigureAwait(false);
            }

            tracker.Stop();
            PhaseChanged?.Invoke(LinkTestPhase.Finishing);
            var fin = new byte[LinkTestUdpProtocol.HeaderSize];
            LinkTestUdpProtocol.WriteHeader(fin, LinkTestUdpProtocol.FlagFin, tracker.TotalPackets);
            await socket.SendAsync(fin, ct).ConfigureAwait(false);
            remotePackets = await WaitForAckAsync(socket, tracker.TotalPackets, packetSize, ct).ConfigureAwait(false);
            finished = true;
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "UDP link test sender error");
            Failed?.Invoke(LocalizationRegistry.Get("LinkTest.Msg_SendFail", ex.Message));
        }

        long lost = remotePackets < 0 ? -1 : tracker.TotalPackets - remotePackets;
        return new LinkTestSummary
        {
            TotalBytes = tracker.TotalBytes,
            TotalPackets = tracker.TotalPackets,
            ExpectedPackets = tracker.TotalPackets,
            LostPackets = lost,
            LossRate = lost >= 0 && tracker.TotalPackets > 0 ? (double)lost / tracker.TotalPackets : -1,
            ElapsedSec = tracker.ElapsedSec,
            AvgBps = tracker.AvgBps,
            Completed = finished && !ct.IsCancellationRequested,
            IsSender = true,
            HasRemoteStats = remotePackets >= 0
        };
    }

    private static async Task<long> WaitForAckAsync(Socket socket, long sentPackets, int packetSize, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(LinkTestUdpProtocol.FinAckTimeoutMs);
        var buffer = new byte[65_535];
        try
        {
            while (true)
            {
                int n = await socket.ReceiveAsync(buffer, timeout.Token).ConfigureAwait(false);
                if (n != LinkTestUdpProtocol.FinAckPacketSize ||
                    !LinkTestUdpProtocol.TryReadFinAck(buffer.AsSpan(0, n), out long packets, out long bytes, out long maxSeq))
                    continue;
                if (packets >= 0 && packets <= sentPackets && bytes == packets * packetSize &&
                    maxSeq < sentPackets && (packets == 0 ? maxSeq == -1 : maxSeq >= packets - 1))
                    return packets;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.TimedOut or SocketError.ConnectionReset
            or SocketError.ConnectionRefused) { }
        return -1;
    }

    private static async Task SendFinAckAsync(Socket socket, EndPoint target, long packets, long bytes, long maxSeq, CancellationToken ct)
    {
        var ack = new byte[LinkTestUdpProtocol.FinAckPacketSize];
        LinkTestUdpProtocol.WriteFinAck(ack, packets, bytes, maxSeq);
        for (int i = 0; i < LinkTestUdpProtocol.FinAckRepeatCount; i++)
        {
            if (i > 0) await Task.Delay(LinkTestUdpProtocol.FinAckRepeatIntervalMs, ct).ConfigureAwait(false);
            try { await socket.SendToAsync(ack, SocketFlags.None, target, ct).ConfigureAwait(false); }
            catch (SocketException) { /* 对端已退出不影响本端汇总。 */ }
        }
    }

    public void Dispose() => _lifetime.Dispose();
}
