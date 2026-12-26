// 网络会话烟测（TCP / UDP 多会话 P1）：在进程内用环回地址驱动真实的 SessionHub / TcpServerService / UdpService /
// BindEndpoint，覆盖端点规则、同端口冲突、同一 Hub 内环回互发、踢出客户端的事件、回收后端口立即可用、Hub 释放。
// 用法：dotnet run --project FancyTool/_tools/NetworkSessionSmokeTest

using System.Net;
using System.Net.Sockets;
using System.Text;
using FancyToolAva.Models;
using FancyToolAva.Services;
using Microsoft.Extensions.Logging.Abstractions;

var pass = 0;
var failures = new List<string>();

void Check(string name, bool ok, string detail)
{
    if (ok) { pass++; Console.WriteLine($"[PASS] {name}"); }
    else { failures.Add($"{name}: {detail}"); Console.WriteLine($"[FAIL] {name}: {detail}"); }
}

static int FreeTcpPort()
{
    var l = new TcpListener(IPAddress.Loopback, 0);
    l.Start();
    int p = ((IPEndPoint)l.LocalEndpoint).Port;
    l.Stop();
    return p;
}

static int FreeUdpPort()
{
    using var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    return ((IPEndPoint)u.Client.LocalEndPoint!).Port;
}

static TaskCompletionSource<byte[]> RxOf(Action<Action<byte[]>> subscribe)
{
    var tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
    subscribe(b => tcs.TrySetResult(b));
    return tcs;
}

static async Task<string?> WaitText(Task<byte[]> task, int timeoutSec)
{
    try { return Encoding.UTF8.GetString(await task.WaitAsync(TimeSpan.FromSeconds(timeoutSec))); }
    catch (TimeoutException) { return null; }
}

static ISessionHub<ITcpServerService> NewTcpHub() => new SessionHub<ITcpServerService>(
    () => new TcpServerService(NullLogger<TcpServerService>.Instance),
    NullLogger<SessionHub<ITcpServerService>>.Instance);

static ISessionHub<IUdpService> NewUdpHub() => new SessionHub<IUdpService>(
    () => new UdpService(NullLogger<UdpService>.Instance),
    NullLogger<SessionHub<IUdpService>>.Instance);

// ============ 场景 1：绑定端点解析与冲突规则（纯函数） ============
Console.WriteLine("== 1. 绑定端点解析与冲突规则 ==");
{
    BindEndpoint W(string address, int port) => BindEndpoint.ForTcp(address, port);

    Check("Bind.TcpFallbackIsLoopback", BindEndpoint.ForTcp("not-an-ip", 80).Address.Equals(IPAddress.Loopback), BindEndpoint.ForTcp("not-an-ip", 80).ToString());
    Check("Bind.TcpBlankFallsBack", BindEndpoint.ForTcp(null, 80).Address.Equals(IPAddress.Loopback), BindEndpoint.ForTcp(null, 80).ToString());
    Check("Bind.UdpFallbackIsAny", BindEndpoint.ForUdp("", 80).Address.Equals(IPAddress.Any), BindEndpoint.ForUdp("", 80).ToString());
    Check("Bind.ParseKeepsAddressAndPort", BindEndpoint.ForTcp("192.0.2.10", 9100).ToString() == "192.0.2.10:9100", BindEndpoint.ForTcp("192.0.2.10", 9100).ToString());

    Check("Overlap.SameEndpoint", W("127.0.0.1", 9000).Overlaps(W("127.0.0.1", 9000)), "相同端点应互斥");
    Check("Overlap.OtherPort", !W("127.0.0.1", 9000).Overlaps(W("127.0.0.1", 9001)), "端口不同不应互斥");
    Check("Overlap.SpecificAddresses", !W("127.0.0.1", 9000).Overlaps(W("192.0.2.10", 9000)), "不同具体地址不应互斥");
    Check("Overlap.WildcardCoversSpecific", W("0.0.0.0", 9000).Overlaps(W("127.0.0.1", 9000)), "IPv4 通配应覆盖具体地址");
    Check("Overlap.SpecificCoveredByWildcard", W("127.0.0.1", 9000).Overlaps(W("0.0.0.0", 9000)), "具体地址应被 IPv4 通配覆盖");
    Check("Overlap.AnyVersusAny", W("0.0.0.0", 9000).Overlaps(W("0.0.0.0", 9000)), "两个通配应互斥");
    Check("Overlap.Ipv6AnyCoversIpv4", W("::", 9000).Overlaps(W("127.0.0.1", 9000)), "双栈下 [::] 应覆盖 IPv4");
    Check("Overlap.Ipv4WildcardIgnoresIpv6", !W("0.0.0.0", 9000).Overlaps(W("::1", 9000)), "IPv4 通配不应覆盖 IPv6 地址");
    Check("Overlap.MappedIpv4EqualsIpv4", W("::ffff:127.0.0.1", 9000).Overlaps(W("127.0.0.1", 9000)), "IPv4 映射地址应按 IPv4 比较");

    Check("TcpRule.RejectsOverlappingServer", EndpointConflict.Tcp(W("127.0.0.1", 9000), [W("0.0.0.0", 9000)]), "与运行中的服务端重叠应判冲突");
    Check("TcpRule.AllowsOtherPort", !EndpointConflict.Tcp(W("127.0.0.1", 9000), [W("0.0.0.0", 9001)]), "端口不同应放行");
    Check("TcpRule.AllowsWhenNoServers", !EndpointConflict.Tcp(W("127.0.0.1", 9000), []), "没有运行中的服务端应放行");

    var ep = BindEndpoint.ForUdp("0.0.0.0", 9100);
    Check("UdpRule.NormalVersusNormal", EndpointConflict.Udp(ep, false, [(ep, false)]), "普通对普通应判冲突");
    Check("UdpRule.NormalVersusMulticast", EndpointConflict.Udp(ep, false, [(ep, true)]), "普通对组播应判冲突");
    Check("UdpRule.MulticastVersusNormal", EndpointConflict.Udp(ep, true, [(ep, false)]), "组播对普通应判冲突");
    Check("UdpRule.MulticastVersusMulticast", !EndpointConflict.Udp(ep, true, [(ep, true)]), "组播之间应放行");
    Check("UdpRule.MulticastOtherPort", !EndpointConflict.Udp(ep, true, [(BindEndpoint.ForUdp("0.0.0.0", 9101), false)]), "端口不同应放行");
}

// ============ 场景 2：TCP 两个服务端会话同端口 ============
Console.WriteLine("== 2. TCP：两个服务端会话同端口 ==");
ISessionHub<ITcpServerService> tcpHub = NewTcpHub();
ITcpServerService server;
ITcpServerService client;
ITcpServerService secondClient;
string? clientEndpoint = null;
int serverPort;
{
    var first = tcpHub.CreateSession();
    var second = tcpHub.CreateSession();
    serverPort = FreeTcpPort();
    var candidate = BindEndpoint.ForTcp("127.0.0.1", serverPort);
    Check("TcpHub.CountTracksCreate", tcpHub.Count == 2, $"count={tcpHub.Count}");

    await first.StartServerAsync("127.0.0.1", serverPort, CancellationToken.None);
    Check("Tcp.RuleRejectsSecondServer", EndpointConflict.Tcp(candidate, [candidate]), "同端点的服务端会话应判为冲突");

    bool rejected = false;
    string error = "";
    try { await second.StartServerAsync("127.0.0.1", serverPort, CancellationToken.None); }
    catch (Exception ex) { rejected = true; error = $"{ex.GetType().Name}: {ex.Message}"; }
    Check("Tcp.SystemBindRejectsSecondServer", rejected, error);
    Check("Tcp.SecondServerNotRunning", !second.IsRunning, $"isRunning={second.IsRunning}");
    Check("Tcp.FirstServerStillRunning", first.IsRunning, $"isRunning={first.IsRunning}");

    tcpHub.ReleaseSession(second);
    Check("TcpHub.CountTracksRelease", tcpHub.Count == 1, $"count={tcpHub.Count}");
    server = first;
    client = tcpHub.CreateSession();
}

// ============ 场景 3：同一 Hub 内服务端与客户端环回互发 ============
Console.WriteLine("== 3. TCP：同一 Hub 内服务端与客户端环回互发 ==");
{
    var firstClient = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var serverEvents = new List<ConnectionEventType>();
    server.ConnectionStateChanged += (_, e) =>
    {
        lock (serverEvents) serverEvents.Add(e.Type);
        if (e.Type == ConnectionEventType.ClientConnected)
        {
            clientEndpoint = e.Endpoint;
            firstClient.TrySetResult();
        }
    };
    var serverRx = RxOf(h => server.BytesReceived += h);
    var clientRx = RxOf(h => client.BytesReceived += h);

    await client.ConnectClientAsync("127.0.0.1", serverPort, CancellationToken.None);
    await firstClient.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Check("Tcp.ServerSeesClientEndpoint", !string.IsNullOrEmpty(clientEndpoint), $"endpoint=[{clientEndpoint}]");

    await client.SendAsync("hello", false);
    string? toServer = await WaitText(serverRx.Task, 5);
    Check("Tcp.ClientToServer", toServer == "hello", $"received=[{toServer}]");

    await server.SendAsync("hi", false, clientEndpoint);
    string? toClient = await WaitText(clientRx.Task, 5);
    Check("Tcp.ServerToSelectedClient", toClient == "hi", $"received=[{toClient}]");

    // ============ 场景 4：踢出客户端 ============
    Console.WriteLine("== 4. TCP：踢出客户端 ==");
    lock (serverEvents) serverEvents.Clear();
    server.DisconnectClient(clientEndpoint!);
    await Task.Delay(600);
    ConnectionEventType[] events;
    lock (serverEvents) events = [.. serverEvents];
    string joined = string.Join(",", events);
    Check("Tcp.KickRaisesClientDisconnected", events.Count(e => e == ConnectionEventType.ClientDisconnected) == 1, joined);
    Check("Tcp.KickKeepsListener", server.IsRunning && !events.Contains(ConnectionEventType.Disconnected), $"running={server.IsRunning} events={joined}");

    secondClient = tcpHub.CreateSession();
    await secondClient.ConnectClientAsync("127.0.0.1", serverPort, CancellationToken.None);
    // 客户端模式下 IsRunning 就是"已连接"（接口没有单独的 IsConnected）。
    Check("Tcp.AcceptsNewClientAfterKick", secondClient.IsRunning, $"running={secondClient.IsRunning}");
}

// ============ 场景 5：回收与释放 ============
Console.WriteLine("== 5. 回收与释放 ==");
{
    int releasedPort = serverPort;
    tcpHub.ReleaseSession(server);
    Check("Tcp.ReleasedServerStopped", !server.IsRunning, $"isRunning={server.IsRunning}");

    bool reusable = false;
    string bindError = "";
    try { var probe = new TcpListener(IPAddress.Loopback, releasedPort); probe.Start(); reusable = true; probe.Stop(); }
    catch (Exception ex) { bindError = ex.Message; }
    Check("Tcp.PortReusableAfterRelease", reusable, bindError);
    Check("TcpHub.CountWithTwoClients", tcpHub.Count == 2, $"count={tcpHub.Count}");

    tcpHub.Dispose();
    tcpHub.Dispose();
    Check("TcpHub.DisposeIdempotent", true, "");
    Check("TcpHub.DisposeStopsRemaining", !client.IsRunning && !secondClient.IsRunning, $"client={client.IsRunning} second={secondClient.IsRunning}");

    bool createThrows = false;
    try { tcpHub.CreateSession(); }
    catch (ObjectDisposedException) { createThrows = true; }
    Check("TcpHub.CreateAfterDisposeThrows", createThrows, "");
    tcpHub.ReleaseSession(client);
    Check("TcpHub.ReleaseAfterDisposeOk", true, "");
}

// ============ 场景 6：UDP 两个普通会话同端口 ============
Console.WriteLine("== 6. UDP：两个普通会话同端口 ==");
ISessionHub<IUdpService> udpHub = NewUdpHub();
IUdpService normal;
{
    int udpPort = FreeUdpPort();
    var a = udpHub.CreateSession();
    var b = udpHub.CreateSession();
    var udpEndpoint = BindEndpoint.ForUdp("127.0.0.1", udpPort);
    Check("Udp.RuleRejectsSecondNormal", EndpointConflict.Udp(udpEndpoint, false, [(udpEndpoint, false)]), "同端点的普通会话应判为冲突");

    await a.StartAsync("127.0.0.1", udpPort);
    bool doubleBound = false;
    string udpError = "";
    try { await b.StartAsync("127.0.0.1", udpPort); doubleBound = true; }
    catch (Exception ex) { udpError = ex.Message; }
    // ReuseAddress 让同端口双绑定成功，这正是必须在应用层拦截的原因；本条失败说明系统行为与设计假设不同。
    Check("Udp.DoubleBindSucceedsWithoutRule", doubleBound, udpError);
    udpHub.ReleaseSession(b);
    normal = a;
}

// ============ 场景 7：UDP 两个组播会话同端口 ============
Console.WriteLine("== 7. UDP：两个组播会话同端口 ==");
{
    int multicastPort = FreeUdpPort();
    const string group = "239.255.42.99";
    var m1 = udpHub.CreateSession();
    var m2 = udpHub.CreateSession();
    var multicastEndpoint = BindEndpoint.ForUdp("127.0.0.1", multicastPort);
    Check("Udp.RuleAllowsMulticastPair", !EndpointConflict.Udp(multicastEndpoint, true, [(multicastEndpoint, true)]), "组播会话之间应放行");

    bool pairStarted = true;
    string pairError = "";
    try
    {
        await m1.StartAsync("127.0.0.1", multicastPort, group, multicastPort);
        await m2.StartAsync("127.0.0.1", multicastPort, group, multicastPort);
    }
    catch (Exception ex) { pairStarted = false; pairError = ex.Message; }
    Check("Udp.MulticastPairBothStart", pairStarted && m1.IsRunning && m2.IsRunning, pairError);
    // 不断言"两个组播会话各收一份"：UdpService 关闭了组播环回，Windows 上接收端因此收不到本机发出的组播包。

    udpHub.Dispose();
    Check("UdpHub.DisposeStopsSessions", !normal.IsRunning && !m1.IsRunning && !m2.IsRunning,
        $"normal={normal.IsRunning} m1={m1.IsRunning} m2={m2.IsRunning}");
}

// ============ 场景 8：停止、重连与迟到的回调 ============
Console.WriteLine("== 8. 停止、重连与迟到的回调 ==");
{
    using var dispatcher = new DelayedDispatcher();
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    using var reconnecting = new TcpServerService(NullLogger<TcpServerService>.Instance, dispatcher);
    int lost = 0;
    reconnecting.ConnectionStateChanged += (_, e) =>
    {
        if (e.Type == ConnectionEventType.Lost) Interlocked.Increment(ref lost);
    };
    await reconnecting.ConnectClientAsync("127.0.0.1", port, default);
    using var previous = await listener.AcceptTcpClientAsync();
    reconnecting.DisconnectClient();
    await reconnecting.ConnectClientAsync("127.0.0.1", port, default);
    using var next = await listener.AcceptTcpClientAsync();

    // 模拟用户离开页面再返回：第一次连接的清理工作晚于第二次连接。
    dispatcher.Drain();
    await Task.Delay(100);
    Check("Tcp.ReconnectRetainsNewClient", reconnecting.IsRunning && lost == 0,
        $"running={reconnecting.IsRunning}, lost={lost}");
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
    await reconnecting.SendAsync("ok", false);
    string received = "";
    try
    {
        var bytes = new byte[2];
        await next.GetStream().ReadExactlyAsync(bytes, timeout.Token);
        received = Encoding.UTF8.GetString(bytes);
    }
    catch (OperationCanceledException) { }
    Check("Tcp.ReconnectSendsOnNewClient", received == "ok", received);
}
{
    using var dispatcher = new DelayedDispatcher();
    using var service = new TcpServerService(NullLogger<TcpServerService>.Instance, dispatcher);
    int port = FreeTcpPort();
    await service.StartServerAsync("127.0.0.1", port, default);
    using var peer = new TcpClient();
    await peer.ConnectAsync(IPAddress.Loopback, port);
    await dispatcher.Pending.WaitAsync(TimeSpan.FromSeconds(3));
    var stop = service.StopAsync();
    bool waiting = !stop.IsCompleted;
    dispatcher.Drain();
    await stop.WaitAsync(TimeSpan.FromSeconds(3));
    Check("Tcp.StopAwaitsPendingAccept", waiting && !service.IsRunning, $"waiting={waiting}");
    Check("Tcp.NoLateClientAddedAfterStop", service.ConnectedClients.Count == 0,
        $"clients={service.ConnectedClients.Count}");
}
{
    using var service = new TcpServerService(NullLogger<TcpServerService>.Instance);
    using var peer = new TcpClient();
    int port = FreeTcpPort();
    int received = 0;
    int maxFrame = 0;
    var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var payload = new byte[256 * 1024];
    new Random(729).NextBytes(payload);
    using var actual = new MemoryStream();
    service.BytesReceived += bytes =>
    {
        lock (actual)
        {
            actual.Write(bytes);
            maxFrame = Math.Max(maxFrame, bytes.Length);
            received += bytes.Length;
            if (received >= payload.Length) done.TrySetResult();
        }
    };
    service.EnableFrameBreak = true;
    service.SetFrameBreakInterval(10_000);
    await service.StartServerAsync("127.0.0.1", port, default);
    await peer.ConnectAsync(IPAddress.Loopback, port);
    await peer.GetStream().WriteAsync(payload);
    try { await done.Task.WaitAsync(TimeSpan.FromSeconds(2)); }
    catch (TimeoutException) { }
    lock (actual)
    {
        Check("Tcp.ContinuousStreamBounded", maxFrame is > 0 and <= 65536 && received == payload.Length,
            $"bytes={received}, maxFrame={maxFrame}");
        Check("Tcp.ContinuousStreamOrder", actual.ToArray().SequenceEqual(payload), $"bytes={received}");
    }
}
{
    using var service = new UdpService(NullLogger<UdpService>.Instance);
    using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    int probePort = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
    await service.StartAsync("127.0.0.1", FreeUdpPort());
    int sent = 0;
    service.DataSent += _ => Interlocked.Increment(ref sent);
    try { await service.SendAsync("must not be redirected", false, "invalid-host", probePort); }
    catch (ArgumentException) { }
    Check("Udp.NoInvalidHostRedirect", sent == 0 && probe.Available == 0, $"sent={sent}");
    await service.SendAsync("valid", false, "127.0.0.1", probePort);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
    var result = await probe.ReceiveAsync(timeout.Token);
    Check("Udp.ValidTargetAfterFailure", Encoding.UTF8.GetString(result.Buffer) == "valid", $"sent={sent}");
}
if (Socket.OSSupportsIPv6)
{
    using var service = new UdpService(NullLogger<UdpService>.Instance);
    bool ok = false;
    string detail = "";
    try
    {
        using var probe = new UdpClient(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        int port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        await service.StartAsync("::1", 0);
        await service.SendAsync("ipv6", false, "::1", port);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        ok = Encoding.UTF8.GetString((await probe.ReceiveAsync(timeout.Token)).Buffer) == "ipv6";
    }
    catch (Exception ex) { detail = ex.Message; }
    Check("Udp.IPv6Loopback", ok, detail);
}

// ============ 场景 9：释放后不能被迟到的启动重新占用 ============
Console.WriteLine("== 9. 已释放会话不可复用 ==");
{
    static async Task<bool> RejectsDisposed(Func<Task> start)
    {
        try { await start(); }
        catch (ObjectDisposedException) { return true; }
        catch (Exception) { return false; }
        return false;
    }
    var tcp = new TcpServerService(NullLogger<TcpServerService>.Instance);
    tcp.Dispose();
    Check("Tcp.StartAfterDispose", await RejectsDisposed(() => tcp.StartServerAsync("127.0.0.1", FreeTcpPort(), default)),
        $"running={tcp.IsRunning}");
    tcp.StopServer();
    var udp = new UdpService(NullLogger<UdpService>.Instance);
    udp.Dispose();
    Check("Udp.StartAfterDispose", await RejectsDisposed(() => udp.StartAsync("127.0.0.1", FreeUdpPort())),
        $"running={udp.IsRunning}");
    udp.Stop();
    var serial = new SerialPortSession(NullLogger<SerialPortSession>.Instance);
    serial.Dispose();
    Check("Serial.OpenAfterDispose", await RejectsDisposed(() => serial.OpenAsync("", 0, System.IO.Ports.Parity.None,
        8, System.IO.Ports.StopBits.One)), "已释放实例进入了端口打开流程");

    var probe = new DisposeProbe();
    using var hub = new SessionHub<DisposeProbe>(() => probe, NullLogger<SessionHub<DisposeProbe>>.Instance);
    var session = hub.CreateSession();
    hub.ReleaseSession(session);
    hub.ReleaseSession(session);
    hub.Dispose();
    Check("Hub.ReleaseExactlyOnce", probe.Calls == 1, $"disposed={probe.Calls}");
}

// ============ 场景 10：TCP 字节流跨包字符、快速重启和独立连接身份 ============
Console.WriteLine("== 10. 字节流与启停竞争 ==");
{
    using var service = new TcpServerService(NullLogger<TcpServerService>.Instance);
    int port = FreeTcpPort();
    var prefix = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var text = new StringBuilder();
    int received = 0;
    service.BytesReceived += b =>
    {
        if (Interlocked.Add(ref received, b.Length) == 1) prefix.TrySetResult();
    };
    service.DataReceived += line =>
    {
        lock (text) text.Append(line);
        if (Volatile.Read(ref received) >= 3) complete.TrySetResult();
    };
    await service.StartServerAsync("127.0.0.1", port, default);
    using var peer = new TcpClient();
    await peer.ConnectAsync(IPAddress.Loopback, port);
    var bytes = Encoding.UTF8.GetBytes("中");
    await peer.GetStream().WriteAsync(bytes.AsMemory(0, 1));
    await prefix.Task.WaitAsync(TimeSpan.FromSeconds(2));
    await peer.GetStream().WriteAsync(bytes.AsMemory(1));
    await complete.Task.WaitAsync(TimeSpan.FromSeconds(2));
    string decoded;
    lock (text) decoded = text.ToString();
    Check("Tcp.SplitUtf8Character", decoded.Contains('中') && !decoded.Contains('�'), decoded);
}
{
    using var service = new TcpServerService(NullLogger<TcpServerService>.Instance);
    int port = FreeTcpPort();
    int races = 0;
    int failuresOnRestart = 0;
    for (int i = 0; i < 100; i++)
    {
        Task start = service.StartServerAsync("127.0.0.1", port, default);
        service.StopServer();
        Task restart = service.StartServerAsync("127.0.0.1", port, default);
        try { await start; }
        catch (OperationCanceledException) { races++; }
        try { await restart; }
        catch (Exception) { failuresOnRestart++; }
        if (!service.IsRunning) failuresOnRestart++;
        service.StopServer();
    }
    Check("Tcp.RepeatedStartStopStart", failuresOnRestart == 0, $"errors={failuresOnRestart}, cancelled={races}");
}
{
    using var service = new UdpService(NullLogger<UdpService>.Instance);
    int failuresOnRestart = 0;
    int port = FreeUdpPort();
    for (int i = 0; i < 50; i++)
    {
        Task start = service.StartAsync("127.0.0.1", port);
        service.Stop();
        Task restart = service.StartAsync("127.0.0.1", port);
        try { await start; }
        catch (OperationCanceledException) { }
        try { await restart; }
        catch (Exception) { failuresOnRestart++; }
        if (!service.IsRunning) failuresOnRestart++;
        service.Stop();
    }
    Check("Udp.RepeatedStartStopStart", failuresOnRestart == 0, $"errors={failuresOnRestart}");
}

// ============ 场景 11：创建与释放竞态、取消后的真实资源回收 ============
{
    var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var resume = new ManualResetEventSlim();
    var probe = new DisposeProbe();
    using var hub = new SessionHub<DisposeProbe>(() =>
    {
        queued.TrySetResult();
        if (!resume.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
        return probe;
    }, NullLogger<SessionHub<DisposeProbe>>.Instance);
    var opening = Task.Run(hub.CreateSession);
    await queued.Task.WaitAsync(TimeSpan.FromSeconds(2));
    hub.Dispose();
    resume.Set();
    bool rejected = false;
    try { await opening.WaitAsync(TimeSpan.FromSeconds(2)); }
    catch (ObjectDisposedException) { rejected = true; }
    Check("Hub.DisposeDuringCreate", rejected && hub.Count == 0 && probe.Calls == 1,
        $"rejected={rejected}, count={hub.Count}, disposed={probe.Calls}");
}

{
    using var serial = new SerialPortSession(NullLogger<SerialPortSession>.Instance);
    bool cancelled = false;
    try
    {
        await serial.OpenAsync("", 0, System.IO.Ports.Parity.None, 8, System.IO.Ports.StopBits.One,
            new CancellationToken(canceled: true));
    }
    catch (OperationCanceledException) { cancelled = true; }
    await serial.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
    Check("Serial.CancelledBeforeOpen", cancelled && !serial.IsOpen, $"cancelled={cancelled}");
}

// ============ 场景 12：慢客户端不能阻塞其它下挂连接，取消须真实解除挂起写入 ============
{
    using var service = new TcpServerService(NullLogger<TcpServerService>.Instance);
    using var slow = new TcpClient { ReceiveBufferSize = 4096 };
    using var fast = new TcpClient();
    var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    int connected = 0;
    service.ConnectionStateChanged += (_, args) =>
    {
        if (args.Type != ConnectionEventType.ClientConnected) return;
        if (Interlocked.Increment(ref connected) == 1) first.TrySetResult();
        else second.TrySetResult();
    };
    int port = FreeTcpPort();
    await service.StartServerAsync("127.0.0.1", port, default);
    await slow.ConnectAsync(IPAddress.Loopback, port);
    await first.Task.WaitAsync(TimeSpan.FromSeconds(2));
    await fast.ConnectAsync(IPAddress.Loopback, port);
    await second.Task.WaitAsync(TimeSpan.FromSeconds(2));

    using var cancelSend = new CancellationTokenSource();
    // Windows 环回缓冲区会自动增长。先按小块写到实际出现背压，再发一次广播。
    var block = new string('x', 512 * 1024);
    Task filling = Task.CompletedTask;
    for (int i = 0; i < 128; i++)
    {
        filling = service.SendAsync(block, false, service.ConnectedClients[0], cancelSend.Token);
        if (!filling.IsCompleted) await Task.Delay(50);
        if (!filling.IsCompleted) break;
        await filling;
    }
    bool blocked = !filling.IsCompleted;
    using var receiveTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
    var writing = service.SendAsync("x", false, ct: cancelSend.Token);
    byte[] firstByte = [0];
    try { await fast.GetStream().ReadExactlyAsync(firstByte, receiveTimeout.Token); }
    catch (OperationCanceledException) { }
    Check("Tcp.BroadcastNotBlockedBySlowPeer", blocked && firstByte[0] == 'x', $"blocked={blocked}, received={firstByte[0]}");
    cancelSend.Cancel();
    bool cancelled = false;
    try { await Task.WhenAll(writing, filling).WaitAsync(TimeSpan.FromSeconds(3)); }
    catch (OperationCanceledException) { cancelled = true; }
    Check("Tcp.CancelPendingBroadcast", cancelled && service.IsRunning, $"cancelled={cancelled}, active={service.IsRunning}");
    await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
}

Console.WriteLine();
Console.WriteLine($"合计: {pass} 通过, {failures.Count} 失败");
if (failures.Count > 0)
{
    foreach (var f in failures) Console.WriteLine("  " + f);
    return 1;
}
return 0;

/// <summary>可控的 UI 投递时序。Drain 以前的回调只排队，之后投递立即执行。</summary>
sealed class DelayedDispatcher : IUiDispatcher, IDisposable
{
    private readonly Queue<(Action Action, TaskCompletionSource Completion)> _queue = new();
    private readonly TaskCompletionSource _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _ready;

    public Task Pending => _pending.Task;
    public bool CheckAccess() => false;
    public void Post(Action action) => _ = InvokeAsync(action);

    public Task InvokeAsync(Action action)
    {
        lock (_queue)
        {
            if (!_ready)
            {
                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _queue.Enqueue((action, completion));
                _pending.TrySetResult();
                return completion.Task;
            }
        }
        action();
        return Task.CompletedTask;
    }

    public void Drain()
    {
        lock (_queue)
        {
            _ready = true;
            while (_queue.TryDequeue(out var work))
            {
                work.Action();
                work.Completion.SetResult();
            }
        }
    }

    public void Dispose() => Drain();
}

sealed class DisposeProbe : IDisposable
{
    public int Calls;
    public void Dispose() => Interlocked.Increment(ref Calls);
}
