using System.Globalization;
using System.IO.Ports;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FancyToolAva.Models;
using FancyToolAva.Services;
using FancyToolAva.Utils;

namespace FancyToolAva.Cli.Commands;

internal static class NetworkCommands
{
    public static void Register(Dictionary<string, Func<CliContext, Task<int>>> map)
    {
        map["serial list"] = SerialListAsync;
        map["serial send"] = ctx => SerialAsync(ctx, listenOnly: false);
        map["serial listen"] = ctx => SerialAsync(ctx, listenOnly: true);
        map["tcp server"] = ctx => TcpAsync(ctx, server: true);
        map["tcp client"] = ctx => TcpAsync(ctx, server: false);
        map["udp bind"] = UdpBindAsync;
        map["udp send"] = UdpSendAsync;
        map["linktest tcp-server"] = ctx => LinkTestAsync(ctx, tcp: true, server: true);
        map["linktest tcp-client"] = ctx => LinkTestAsync(ctx, tcp: true, server: false);
        map["linktest udp-server"] = ctx => LinkTestAsync(ctx, tcp: false, server: true);
        map["linktest udp-client"] = ctx => LinkTestAsync(ctx, tcp: false, server: false);
    }

    private static async Task<int> SerialListAsync(CliContext ctx)
    {
        var service = ctx.Get<ISerialPortService>();
        string[] ports = service.GetPortNames();
        if (ctx.Json) ctx.WriteJson(ports);
        else if (ports.Length == 0) ctx.WriteResult(ctx.Zh ? "未发现串口。" : "No serial ports found.");
        else ctx.WriteResult(string.Join(Environment.NewLine, ports));
        await Task.CompletedTask;
        return 0;
    }

    private static async Task<int> SerialAsync(CliContext ctx, bool listenOnly)
    {
        string port = ctx.Args.Require("--port", ctx.Zh ? "需要 --port。" : "--port is required.");
        int baud = ctx.Args.GetInt("--baud", 115200);
        string encodingName = ctx.Args.GetChoice("--encoding", "utf8", "auto", "utf8", "ascii", "gb2312")!;
        string parityName = ctx.Args.GetChoice("--parity", "none", "none", "odd", "even", "mark", "space")!;
        int dataBits = ctx.Args.GetInt("--data-bits", 8);
        string stopName = ctx.Args.GetChoice("--stop-bits", "one", "one", "two", "onepointfive")!;
        Parity parity = parityName switch
        {
            "odd" => Parity.Odd,
            "even" => Parity.Even,
            "mark" => Parity.Mark,
            "space" => Parity.Space,
            _ => Parity.None,
        };
        StopBits stopBits = stopName switch
        {
            "two" => StopBits.Two,
            "onepointfive" => StopBits.OnePointFive,
            _ => StopBits.One,
        };
        int frameBreak = ctx.Args.GetInt("--frame-break-ms", 0);
        if (baud <= 0 || dataBits is < 5 or > 8 || frameBreak < 0)
            throw new CliUsageException(ctx.Zh
                ? "请指定正数波特率、5–8 个数据位和非负分帧间隔。"
                : "Use a positive baud rate, 5–8 data bits and a non-negative frame interval.");
        bool hex = ctx.Args.GetBool("--hex");
        string? data = ctx.Args.Get("--data");
        ValidateHex(ctx, data, hex, "--data");
        bool listen = listenOnly || ctx.Args.GetBool("--listen") || ctx.Args.Has("--duration") || data is null;
        TimeSpan duration = Duration(ctx);
        if (encodingName == "gb2312") Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Encoding displayEncoding = encodingName switch
        {
            "ascii" => Encoding.ASCII,
            "gb2312" => Encoding.GetEncoding("GB18030"),
            _ => Encoding.UTF8,
        };
        string sendEncoding = encodingName switch
        {
            "ascii" => "ASCII",
            "gb2312" => "GB2312",
            _ => "UTF8",
        };

        var service = ctx.Get<ISerialPortService>();
        var session = new ConsoleSession(ctx, hex, displayEncoding);
        service.BytesReceived += session.OnReceive;
        service.DataSent += session.OnSent;
        service.ConnectionStateChanged += session.OnStateChanged;
        try
        {
            if (frameBreak > 0) service.SetFrameBreakInterval(frameBreak);
            await service.OpenAsync(port, baud, parity, dataBits, stopBits, ctx.CancellationToken).ConfigureAwait(false);
            if (data is not null)
                await service.SendAsync(data, hex, sendEncoding, ctx.CancellationToken).ConfigureAwait(false);
            if (listen) await session.ReceiveAsync(duration).ConfigureAwait(false);
        }
        finally
        {
            service.BytesReceived -= session.OnReceive;
            service.DataSent -= session.OnSent;
            service.ConnectionStateChanged -= session.OnStateChanged;
            service.Close();
        }
        return 0;
    }

    private static async Task<int> TcpAsync(CliContext ctx, bool server)
    {
        int port = Port(ctx);
        bool hex = ctx.Args.GetBool("--hex");
        string? sendData = ctx.Args.Get("--send");
        ValidateHex(ctx, sendData, hex, "--send");
        TimeSpan duration = Duration(ctx);
        string address = server ? BindAddress(ctx) : Host(ctx);
        var service = ctx.Get<ITcpServerService>();
        var session = new ConsoleSession(ctx, hex, Encoding.UTF8, server, tcpClient: !server);
        service.BytesReceived += session.OnReceive;
        service.DataSent += session.OnSent;
        service.ConnectionStateChanged += session.OnStateChanged;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ctx.CancellationToken);
        bool ready = false;
        try
        {
            // 连接、等待首个对端、发送和接收共用同一个期限。0 表示不设超时。
            deadline.CancelAfter(duration);
            if (server)
                await service.StartServerAsync(address, port, deadline.Token).ConfigureAwait(false);
            else
                await service.ConnectClientAsync(address, port, deadline.Token).ConfigureAwait(false);
            if (sendData is not null)
            {
                if (server) await session.WaitForClientAsync(deadline.Token).ConfigureAwait(false);
                await service.SendAsync(sendData, hex, ct: deadline.Token).ConfigureAwait(false);
            }
            ready = true;
            await session.WaitForEndAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ctx.CancellationToken.IsCancellationRequested)
        {
            if (!ready)
                throw new TimeoutException(ctx.Zh ? "连接或发送超时。" : "Timed out while connecting or sending.");
        }
        finally
        {
            service.BytesReceived -= session.OnReceive;
            service.DataSent -= session.OnSent;
            service.ConnectionStateChanged -= session.OnStateChanged;
            if (server) service.StopServer();
            else service.DisconnectClient();
        }
        return 0;
    }

    private static async Task<int> UdpBindAsync(CliContext ctx)
    {
        int port = Port(ctx);
        string bind = BindAddress(ctx);
        string? multicast = ctx.Args.Get("--multicast");
        int? multicastPort = ctx.Args.GetNullableInt("--multicast-port");
        if (multicast is not null && (!BindEndpoint.IsMulticastAddress(multicast) ||
            IPAddress.Parse(multicast).AddressFamily != IPAddress.Parse(bind).AddressFamily))
            throw new CliUsageException(LocalizationRegistry.Get("Udp.Msg_InvalidMulticast"));
        if (multicastPort is not null && (multicast is null || multicastPort != port))
            throw new CliUsageException(ctx.Zh
                ? "监听组播时请指定 --multicast，且 --multicast-port 必须与 --port 一致。"
                : "For multicast reception, supply --multicast and use the same --multicast-port as --port.");
        TimeSpan duration = Duration(ctx);
        var service = ctx.Get<IUdpService>();
        var session = new ConsoleSession(ctx, ctx.Args.GetBool("--hex"), Encoding.UTF8);
        service.BytesReceived += session.OnReceive;
        service.ConnectionStateChanged += session.OnStateChanged;
        try
        {
            await service.StartAsync(bind, port, multicast, multicastPort, ctx.CancellationToken).ConfigureAwait(false);
            await session.ReceiveAsync(duration).ConfigureAwait(false);
        }
        finally
        {
            service.BytesReceived -= session.OnReceive;
            service.ConnectionStateChanged -= session.OnStateChanged;
            service.Stop();
        }
        return 0;
    }

    private static async Task<int> UdpSendAsync(CliContext ctx)
    {
        string host = Host(ctx);
        int port = Port(ctx);
        int bindPort = ctx.Args.GetInt("--bind-port", 0);
        if (bindPort is < 0 or > 65535)
            throw new CliUsageException(ctx.Zh ? "--bind-port 范围为 0–65535。" : "--bind-port must be in 0–65535.");
        string data = ctx.Args.Require("--data", ctx.Zh ? "需要 --data。" : "--data is required.");
        byte[] bytes;
        if (ctx.Args.GetBool("--hex"))
        {
            if (!ToolMethod.TryHexStringToBytes(data, out bytes) || bytes.Length == 0)
                throw new CliUsageException(ctx.Zh ? "--data 不是有效的十六进制。" : "--data is not valid hexadecimal.");
        }
        else
        {
            bytes = Encoding.UTF8.GetBytes(data);
        }

        IPAddress address = await ResolveAsync(host, ctx.CancellationToken).ConfigureAwait(false);
        bool ipv4 = address.AddressFamily == AddressFamily.InterNetwork;
        using var client = new UdpClient(new IPEndPoint(ipv4 ? IPAddress.Any : IPAddress.IPv6Any, bindPort));
        if (ipv4) client.EnableBroadcast = true;
        int sent = await client.SendAsync(bytes, new IPEndPoint(address, port), ctx.CancellationToken).ConfigureAwait(false);
        if (ctx.Json) ctx.WriteJson(new { host, port, bytes = sent });
        else ctx.WriteResult(ctx.Zh ? $"已发送 {sent} 字节。" : $"Sent {sent} bytes.");
        return 0;
    }

    private static async Task<int> LinkTestAsync(CliContext ctx, bool tcp, bool server)
    {
        int port = Port(ctx);
        var completion = new TaskCompletionSource<LinkTestSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? failure = null;
        ILinkTestService service = tcp ? ctx.Get<TcpLinkTestService>() : ctx.Get<UdpLinkTestService>();
        service.SnapshotUpdated += OnSnapshot;
        service.Completed += OnCompleted;
        service.Failed += OnFailed;
        try
        {
            if (server)
                await service.StartReceiverAsync(BindAddress(ctx), port).ConfigureAwait(false);
            else
            {
                LinkTestOptions options = LinkOptions(ctx, tcp);
                IPAddress host = await ResolveAsync(Host(ctx), ctx.CancellationToken).ConfigureAwait(false);
                await service.StartSenderAsync(host.ToString(), port, options).ConfigureAwait(false);
            }
            LinkTestSummary summary = await completion.Task.WaitAsync(ctx.CancellationToken).ConfigureAwait(false);
            PrintSummary(ctx, summary, failure);
            return summary.Completed && failure is null ? 0 : 1;
        }
        finally
        {
            service.SnapshotUpdated -= OnSnapshot;
            service.Completed -= OnCompleted;
            service.Failed -= OnFailed;
            await service.StopAsync().ConfigureAwait(false);
            // 单例由命令的 DI 容器释放。
        }

        void OnCompleted(LinkTestSummary summary) => completion.TrySetResult(summary);
        void OnFailed(string message) => failure = message;
        void OnSnapshot(LinkTestSnapshot snapshot) => PrintSnapshot(ctx, snapshot);
    }

    private static LinkTestOptions LinkOptions(CliContext ctx, bool tcp)
    {
        int duration = ctx.Args.GetInt("--duration", 10);
        int size = ctx.Args.GetInt("--chunk-size", tcp ? 64 * 1024 : LinkTestUdpProtocol.MaxPacketSize);
        int minSize = tcp ? 1024 : LinkTestUdpProtocol.MinPacketSize;
        int maxSize = tcp ? 4 * 1024 * 1024 : LinkTestUdpProtocol.MaxPacketSize;
        if (duration is < 1 or > 4294965 || size < minSize || size > maxSize ||
            !long.TryParse(ctx.Args.Get("--rate", "0"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long rate) || rate < 0)
            throw new CliUsageException(ctx.Zh
                ? $"链路测试时长必须为正整数秒，块大小范围 {minSize}–{maxSize}，速率须为非负整数。"
                : $"Use a positive whole duration in seconds, a chunk size of {minSize}–{maxSize} bytes and a non-negative integer rate.");
        return new LinkTestOptions { DurationSec = duration, ChunkSize = size, RateLimitBps = rate };
    }

    private static int Port(CliContext ctx)
    {
        int port = ctx.Args.GetInt("--port", 0);
        if (port is < 1 or > 65535)
            throw new CliUsageException(ctx.Zh ? "--port 范围为 1–65535。" : "--port must be in 1–65535.");
        return port;
    }

    private static string Host(CliContext ctx) =>
        ctx.Args.Require("--host", ctx.Zh ? "需要 --host。" : "--host is required.");

    private static string BindAddress(CliContext ctx)
    {
        string bind = ctx.Args.Get("--bind", "0.0.0.0")!;
        if (!IPAddress.TryParse(bind, out _))
            throw new CliUsageException(LocalizationRegistry.Get("Session.Msg_InvalidAddress"));
        return bind;
    }

    private static TimeSpan Duration(CliContext ctx)
    {
        double seconds = ctx.Args.GetDouble("--duration", 10);
        if (seconds < 0 || seconds * 1000 > uint.MaxValue - 1)
            throw new CliUsageException(ctx.Zh ? "--duration 超出有效范围。" : "--duration is out of range.");
        return seconds == 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(seconds);
    }

    private static void ValidateHex(CliContext ctx, string? data, bool hex, string name)
    {
        if (hex && data is not null && (!ToolMethod.TryHexStringToBytes(data, out var bytes) || bytes.Length == 0))
            throw new CliUsageException(ctx.Zh ? $"{name} 不是有效的十六进制。" : $"{name} is not valid hexadecimal.");
    }

    private static void PrintSnapshot(CliContext ctx, LinkTestSnapshot snapshot)
    {
        if (ctx.Quiet || ctx.Json || Console.IsErrorRedirected) return;
        Console.Error.Write($"\r{snapshot.Phase,-14} {snapshot.TotalBytes,12:N0} B  {snapshot.CurrentBps / 1024 / 1024,8:F2} MB/s");
    }

    private static void PrintSummary(CliContext ctx, LinkTestSummary summary, string? failure)
    {
        if (!ctx.Json && !ctx.Quiet && !Console.IsErrorRedirected) Console.Error.WriteLine();
        if (failure is not null && !ctx.Json) ctx.Error(failure);
        if (ctx.Json)
        {
            ctx.WriteJson(new
            {
                isSender = summary.IsSender,
                completed = summary.Completed,
                error = failure,
                totalBytes = summary.TotalBytes,
                totalPackets = summary.TotalPackets,
                expectedPackets = summary.ExpectedPackets,
                lostPackets = summary.LostPackets,
                lossRate = summary.LossRate,
                elapsedSec = summary.ElapsedSec,
                avgBps = summary.AvgBps,
                hasRemoteStats = summary.HasRemoteStats,
            });
        }
        else
        {
            ctx.WriteResult(
                $"{(ctx.Zh ? "角色" : "Role")}: {(summary.IsSender ? (ctx.Zh ? "发送端" : "sender") : (ctx.Zh ? "接收端" : "receiver"))}\n" +
                $"{(ctx.Zh ? "完成" : "Completed")}: {summary.Completed}\n" +
                $"{(ctx.Zh ? "字节" : "Bytes")}: {summary.TotalBytes:N0}\n" +
                $"{(ctx.Zh ? "平均速率" : "Avg rate")}: {summary.AvgBps / 1024 / 1024:F2} MB/s\n" +
                $"{(ctx.Zh ? "时长" : "Elapsed")}: {summary.ElapsedSec:F2} s\n" +
                (summary.LossRate >= 0 ? $"{(ctx.Zh ? "丢包率" : "Loss")}: {summary.LossRate:P2}\n" : string.Empty));
        }
    }

    private static async Task<IPAddress> ResolveAsync(string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out IPAddress? parsed)) return parsed;
        IPAddress[] addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        return addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
            ?? addresses.FirstOrDefault() ?? throw new SocketException((int)SocketError.HostNotFound);
    }

    /// <summary>串口和网络接收都等待实际连接结束或用户期限，确保无限监听也能因断线而退出。</summary>
    private sealed class ConsoleSession(CliContext ctx, bool hex, Encoding encoding, bool server = false, bool tcpClient = false)
    {
        private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<string?> _end = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Lock _outputLock = new();
        private volatile bool _exchangedData;

        public void OnReceive(byte[] bytes) => Write("rx", bytes);

        public void OnSent(byte[] bytes) => Write("tx", bytes);

        private void Write(string kind, byte[] bytes)
        {
            if (bytes.Length == 0) return;
            lock (_outputLock)
            {
                _exchangedData = true;
                if (ctx.Json)
                    ctx.WriteJsonLine(new { type = kind, hex = ToolMethod.ByteArrayToSpacedHexString(bytes), text = encoding.GetString(bytes) });
                else
                {
                    string payload = hex ? ToolMethod.ByteArrayToSpacedHexString(bytes) : encoding.GetString(bytes);
                    Console.Out.WriteLine($"{(kind == "rx" ? "RX" : "TX")}> {payload}");
                }
            }
        }

        public void OnStateChanged(object? sender, ConnectionEventArgs e)
        {
            if (e.Type == ConnectionEventType.ClientConnected) _first.TrySetResult();
            if (e.Type is ConnectionEventType.Error or ConnectionEventType.Lost)
            {
                if (!server || e.Endpoint is null)
                {
                    bool graceful = tcpClient && e.Type == ConnectionEventType.Lost && e.Exception is null && _exchangedData;
                    _end.TrySetResult(graceful ? null : e.Message);
                    _first.TrySetResult();
                    return;
                }
            }
            if (e.Type is ConnectionEventType.ClientConnected or ConnectionEventType.ClientDisconnected or ConnectionEventType.Lost)
                ctx.Info(e.Message);
        }

        public async Task WaitForClientAsync(CancellationToken ct)
        {
            await _first.Task.WaitAsync(ct).ConfigureAwait(false);
            if (_end.Task.IsCompleted) await WaitForEndAsync(ct).ConfigureAwait(false);
        }

        public async Task ReceiveAsync(TimeSpan duration)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ctx.CancellationToken);
            deadline.CancelAfter(duration);
            try { await WaitForEndAsync(deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ctx.CancellationToken.IsCancellationRequested) { }
        }

        public async Task WaitForEndAsync(CancellationToken ct)
        {
            if (await _end.Task.WaitAsync(ct).ConfigureAwait(false) is { } error)
                throw new IOException(error);
        }
    }
}
