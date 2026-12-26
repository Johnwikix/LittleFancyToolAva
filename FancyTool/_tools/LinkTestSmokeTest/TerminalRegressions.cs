using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FancyToolAva;
using FancyToolAva.Models;
using FancyToolAva.Models.ViewStates;
using FancyToolAva.Services;
using FancyToolAva.Utils;
using FancyToolAva.ViewModels;
using FancyToolAva.Views;
using Lang.Avalonia;
using Microsoft.Extensions.Logging.Abstractions;

internal static partial class TerminalRegressions
{
    public static void Run(Action<string, bool, string> check, bool layoutOnly = false)
    {
        // 独立数据目录，无桌面窗口、不启动应用主界面或许可检查。
        string directory = Path.Combine(Environment.GetEnvironmentVariable("FANCYTOOL_DATA_DIRECTORY")
            ?? Path.GetFullPath(".qa"), $"terminal-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable("FANCYTOOL_DATA_DIRECTORY", directory);
        var builder = AppBuilder.Configure<App>();
        if (layoutOnly) builder.UseSkia().WithInterFont();
        builder.UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = !layoutOnly });
        builder.SetupWithoutStarting();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var task = layoutOnly ? RunLayoutAsync(check, directory) : RunOnUiAsync(check, directory);
        while (!task.IsCompleted)
        {
            timeout.Token.ThrowIfCancellationRequested();
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(2);
        }
        task.GetAwaiter().GetResult();
    }

    private static async Task RunOnUiAsync(Action<string, bool, string> check, string directory)
    {
        var log = new LogBuffer(false) { MaxLines = 4 };
        for (int i = 0; i < 20; i++) log.Enqueue(LogKind.Rx, $"rx-{i}");
        log.Flush();
        check("Terminal.BurstRetainsTail", log.Count == 4 && log.Entries[0].Text == "rx-16", $"count={log.Count}");
        check("Terminal.EvictionsCounted", log.EvictedRows == 16, $"removed={log.EvictedRows}");
        log.MaxLines = 2;
        log.Flush();
        check("Terminal.TrimIdleLog", log.Count == 2 && log.Entries[0].Text == "rx-18", $"count={log.Count}");
        bool allUi = true;
        log.PropertyChanged += (_, _) => allUi &= Dispatcher.UIThread.CheckAccess();
        await Task.Run(log.Clear);
        Dispatcher.UIThread.RunJobs();
        check("Terminal.ClearNotifiesOnUi", allUi && log.Count == 0 && log.EvictedRows == 0, $"ui={allUi}, count={log.Count}");

        await CheckLogOwnershipAsync(check);

        var interactions = new Interactions { Path = Path.Combine(directory, "log.txt") };
        var saving = new LogBuffer(false) { MaxLines = 20_000 };
        string line = new string('x', 256);
        for (int i = 0; i < 8_192; i++) saving.Enqueue(LogKind.Tx, $"{line}-{i}");
        saving.Flush();
        string detail = "";
        try
        {
            var pending = LogFileHelper.SaveAsync(saving, interactions, interactions, "Tcp");
            saving.Clear();
            await pending;
        }
        catch (Exception ex) { detail = ex.Message; }
        int saved = File.Exists(interactions.Path) ? File.ReadLines(interactions.Path).Count() : 0;
        check("Terminal.LiveLogSaveSnapshot", saved == 8192 && interactions.Errors == 0,
            $"saved={saved}, errors={interactions.Errors}, exception={detail}");

        interactions.Path = directory;
        saving.Enqueue(LogKind.Rx, "cannot write to a directory");
        saving.Flush();
        bool threw = false;
        try { await LogFileHelper.SaveAsync(saving, interactions, interactions, "Udp"); }
        catch (Exception) { threw = true; }
        check("Terminal.SaveErrorHandled", interactions.Errors == 1 && !threw && !Directory.EnumerateFiles(directory, ".ft-*").Any(),
            $"threw={threw}, errors={interactions.Errors}");

        await CheckPollingAsync(check, interactions);
        await CheckSerialAsync(check);
        await CheckExitAsync(check, directory);
        await CheckManySessionsAsync(check);
        await CheckViewsAsync(check);
    }

    private static async Task CheckLogOwnershipAsync(Action<string, bool, string> check)
    {
        using var log = new LogBuffer(false) { MaxLines = 5000 };
        System.Collections.IList? batch = null;
        bool allUi = true;
        log.Entries.CollectionChanged += (_, e) =>
        {
            allUi &= Dispatcher.UIThread.CheckAccess();
            batch ??= e.NewItems;
        };
        var producers = Enumerable.Range(0, 4).Select(id => Task.Run(() =>
        {
            for (int i = 0; i < 1000; i++) log.Enqueue(LogKind.Rx, $"{id}/{i}");
        }));
        await Task.WhenAll(producers);
        log.Flush();
        check("Terminal.ConcurrentProducers", allUi && log.Count == 4000
            && log.Entries.Select(e => e.Text).Distinct().Count() == 4000, $"ui={allUi}, count={log.Count}");
        check("Terminal.CollectionEventsRemainValid", batch?.Count == log.Count && ReferenceEquals(batch[0], log.Entries[0]),
            "CollectionChanged 传出的新增行在回调后已失效");
        log.Clear();
        log.MaxLines = 20_000;
        string large = new('x', 65536);
        for (int i = 0; i < 10000; i++) log.Enqueue(LogKind.Rx, large);
        log.Flush();
        check("Terminal.CharacterLimit", log.Count == 128 && log.Entries.All(e => e.Text.Length == large.Length),
            $"retained={log.Count}");
        log.MaxLines = 4;
        string oversized = new('x', 256 * 1024 + 1);
        log.Enqueue(LogKind.Rx, oversized);
        log.Flush();
        check("Terminal.RetainOversizedLastLine", log.Count == 1 && log.Entries[0].Text == oversized, $"retained={log.Count}");
    }

    private static int FreeUdpPort()
    {
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
    }

    private static async Task CheckPollingAsync(Action<string, bool, string> check, Interactions interactions)
    {
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var service = new UdpService(NullLogger<UdpService>.Instance);
        var vm = new UdpSessionViewModel(service, interactions, interactions, new AppObserveModel())
        {
            LocalAddress = "127.0.0.1",
            LocalPort = FreeUdpPort().ToString(),
            RemoteAddress = "127.0.0.1",
            RemotePort = ((IPEndPoint)receiver.Client.LocalEndPoint!).Port.ToString(),
            SendText = "original",
            EnableSendCount = true,
            SendCount = 3,
            PollInterval = 200
        };
        bool allUi = true;
        vm.PropertyChanged += (_, _) => allUi &= Dispatcher.UIThread.CheckAccess();
        await vm.StartCommand.ExecuteAsync(null);
        var sw = Stopwatch.StartNew();
        vm.StartPollingCommand.Execute(null);
        vm.SendText = "changed";
        var captures = new List<(string Text, long Ms)>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (captures.Count < 3)
        {
            var packet = await receiver.ReceiveAsync(timeout.Token);
            captures.Add((Encoding.UTF8.GetString(packet.Buffer), sw.ElapsedMilliseconds));
        }
        await Task.Delay(50);
        var firstInterval = captures[1].Ms - captures[0].Ms;
        check("Terminal.PollSnapshot", captures.All(e => e.Text == "original") && !vm.IsPolling,
            string.Join(", ", captures));
        check("Terminal.PollFirstInterval", firstInterval is >= 100 and < 350, $"interval={firstInterval}ms");
        vm.SendText = "";
        vm.StartPollingCommand.Execute(null);
        check("Terminal.EmptyPollRejected", !vm.IsPolling, $"polling={vm.IsPolling}");
        vm.StopCommand.Execute(null);
        await Task.Delay(20);
        check("Terminal.PollPropertyChangesOnUi", allUi, "后台线程触发了属性更改");
        vm.Shutdown();
    }

    private static async Task CheckSerialAsync(Action<string, bool, string> check)
    {
        // 无实体串口时保留实际 VM、计时与线程切换，以可控串口模拟驱动迟到和分段到达的字节。
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var preferences = new AppObserveModel();
        preferences.Preferences.ConnectionTimeoutSec = 1;
        var interactions = new Interactions();
        using var ticker = new TerminalTicker();
        using var probe = new SerialProbe();
        using var page = new SerialPortViewModel(probe, interactions, ((App)Application.Current!).TryGetService<IViewStateService>()!,
            interactions, preferences, ticker);
        ((IViewState)page).RestoreState(new SerialPortViewState
        {
            Sessions = [null!], SelectedPort = "test-port", SendText = "v1", BaudRateIndex = -50
        });
        var vm = page.CurrentSession!;
        check("Terminal.SerialRestoreV1", page.Sessions.Count == 1 && vm.SelectedPort == "test-port"
            && vm.SendText == "v1" && vm.BaudRateIndex == 0, $"port={vm.SelectedPort}, baud={vm.BaudRateIndex}");
        bool allUi = true;
        vm.PropertyChanged += (_, _) => allUi &= Dispatcher.UIThread.CheckAccess();
        var release = probe.BlockNextOpen();
        var open = vm.ConnectCommand.ExecuteAsync(null);
        bool expired = await WaitAsync(() => open.IsCompleted, 2200);
        check("Terminal.SerialTimeoutStopsWaiting", expired && vm.CanStart && interactions.Errors == 1
            && !release.Task.IsCompleted && !probe.IsOpen, $"expired={expired}, errors={interactions.Errors}, active={vm.IsConnected}");
        if (!expired) vm.DisconnectCommand.Execute(null);
        await vm.ConnectCommand.ExecuteAsync(null);
        release.SetResult();
        await open.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(40);
        check("Terminal.SerialLateOpenCannotResetRetry", vm.IsConnected && probe.IsOpen, $"active={vm.IsConnected}");

        foreach (var (index, encoding) in new[] { (1, Encoding.UTF8), (3, Encoding.GetEncoding("GB18030")) })
        {
            vm.EncodingIndex = index;
            vm.ClearCommand.Execute(null);
            var bytes = encoding.GetBytes("通信");
            await Task.Run(() =>
            {
                probe.Deliver(bytes[..1]);
                probe.Deliver(bytes[1..]);
            });
            vm.Log.Flush();
            var decoded = string.Concat(vm.Log.Entries.Where(e => e.Kind == LogKind.Rx).Select(e => e.Text));
            check($"Terminal.SerialPartial.{encoding.WebName}", decoded == "通信", $"decoded={decoded}");
        }
        vm.DisconnectCommand.Execute(null);
        var late = probe.BlockNextOpen();
        var starting = vm.ConnectCommand.ExecuteAsync(null);
        var exit = page.StopAsync();
        await Task.Delay(50);
        bool waiting = !exit.IsCompleted;
        late.SetResult();
        await Task.WhenAll(starting, exit).WaitAsync(TimeSpan.FromSeconds(3));
        check("Terminal.SerialExitWaitsForOpen", waiting && !vm.CanStart && !probe.IsOpen && allUi,
            $"waiting={waiting}, open={probe.IsOpen}, ui={allUi}");
    }

    private static async Task CheckExitAsync(Action<string, bool, string> check, string directory)
    {
        var app = (App)Application.Current!;
        var interactions = new Interactions();
        using var hub = new SessionHub<IUdpService>(() => new UdpService(NullLogger<UdpService>.Instance),
            NullLogger<SessionHub<IUdpService>>.Instance);
        using var link = new UdpLinkTestService(NullLogger<UdpLinkTestService>.Instance);
        using var ticker = new TerminalTicker();
        UdpViewModel CreatePage() => new(hub, link, interactions, app.TryGetService<IViewStateService>()!, interactions,
            new AppObserveModel(), ticker);

        using (var page = CreatePage())
        {
            ((IViewState)page).RestoreState(new UdpViewState
            {
                SelectedSessionId = "saved",
                Sessions =
                [
                    null!,
                    new UdpSessionViewState { Id = "saved", LocalPort = "43210", SendText = null! },
                    new UdpSessionViewState { Id = "saved", LocalPort = "43211" }
                ]
            });
            var state = (UdpViewState)((IViewState)page).CaptureState();
            check("Terminal.UdpRestoreBrokenEntries", page.Sessions.Count == 2 && hub.Count == 2 &&
                page.CurrentSession?.LocalPort == "43210" && page.CurrentSession.SendText == string.Empty &&
                state.Sessions.Select(s => s.Id).Distinct().Count() == 2,
                $"sessions={page.Sessions.Count}, hub={hub.Count}, selected={page.CurrentSession?.LocalPort}");

            // 文件选择框晚于退出返回。应等待在途命令解除，不能新建文件或继续发通知。
            string path = Path.Combine(directory, "late.txt");
            interactions.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var session = page.CurrentSession!;
            session.Log.Enqueue(LogKind.Tx, "test");
            session.LocalAddress = "127.0.0.1";
            session.LocalPort = FreeUdpPort().ToString();
            var opening = session.StartCommand.ExecuteAsync(null);
            var saving = page.SaveLogCommand.ExecuteAsync(null);
            var stop = page.StopAsync();
            bool captured = !stop.IsCompleted && ReferenceEquals(stop, page.StopAsync());
            interactions.Pending.SetResult(path);
            await stop.WaitAsync(TimeSpan.FromSeconds(3));
            await Task.WhenAll(saving, opening);
            await session.StartCommand.ExecuteAsync(null);
            check("Terminal.ExitWhileOpeningAndPicking", captured && !File.Exists(path)
                && !session.IsActive && !session.Service.IsRunning && !session.CanStart
                && interactions.Successes == 0 && interactions.Errors == 0,
                $"captured={captured}, saved={File.Exists(path)}, active={session.IsActive}");
        }
        using (var page = CreatePage())
        {
            interactions.Pending = null;
            interactions.Path = Path.Combine(directory, "merged.txt");
            page.IsMergedLog = true;
            page.LinkLocalAddress = "127.0.0.1";
            page.LinkLocalPort = FreeUdpPort().ToString();
            await page.StartLinkTestCommand.ExecuteAsync(null);
            bool listening = link.IsRunning;
            string line = new('a', 256);
            for (int i = 0; i < 8192; i++) page.MergedLog.Enqueue(LogKind.Tx, line);
            var saving = page.SaveLogCommand.ExecuteAsync(null);
            await page.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await page.StartLinkTestCommand.ExecuteAsync(null);
            int lines = File.Exists(interactions.Path) ? File.ReadLines(interactions.Path).Count() : 0;
            check("Terminal.ExitWaitsForSaveAndLink", listening && !link.IsRunning && !page.LinkTest.IsRunning
                && saving.IsCompletedSuccessfully && lines == 8192 && interactions.Successes == 0 && interactions.Errors == 0,
                $"listening={listening}, stopped={!link.IsRunning}, saved={lines}");
        }
    }

    private static async Task CheckManySessionsAsync(Action<string, bool, string> check)
    {
        const int sessionCount = 128;
        const int rows = 512;
        const int width = 1024;
        var app = (App)Application.Current!;
        var interactions = new Interactions();
        using var hub = new SessionHub<IUdpService>(() => new UdpService(NullLogger<UdpService>.Instance),
            NullLogger<SessionHub<IUdpService>>.Instance);
        using var link = new UdpLinkTestService(NullLogger<UdpLinkTestService>.Instance);
        using var ticker = new TerminalTicker();
        using var page = new UdpViewModel(hub, link, interactions, app.TryGetService<IViewStateService>()!, interactions,
            new AppObserveModel(), ticker);
        ((IViewState)page).RestoreState(new UdpViewState
        {
            Sessions = Enumerable.Range(0, sessionCount).Select(_ => new UdpSessionViewState { LocalAddress = "127.0.0.1" }).ToList()
        });
        using var sender = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        foreach (var session in page.Sessions)
        {
            int port = FreeUdpPort();
            session.LocalPort = port.ToString();
            await session.StartCommand.ExecuteAsync(null);
            await sender.SendAsync("loopback"u8.ToArray(), new IPEndPoint(IPAddress.Loopback, port));
        }
        bool received = await WaitAsync(() => page.Sessions.All(s => s.RxCount == 1), 5000);
        check("Terminal.Udp128Active", received && page.ActiveCount == sessionCount && interactions.Errors == 0,
            $"active={page.ActiveCount}, rx={page.Sessions.Sum(s => s.RxCount)}, errors={interactions.Errors}");

        // 网络验证后暂停节拍，单独测量确定行数下各路日志与合并日志的保留量。使用不同实例，不依赖字符串驻留。
        ticker.Dispose();
        foreach (var session in page.Sessions) session.Log.Clear();
        page.MergedLog.Clear();
        long initialMemory = GC.GetTotalMemory(true);
        foreach (var session in page.Sessions)
        {
            for (int i = 0; i < rows; i++) session.Log.Enqueue(LogKind.Rx, new string((char)('a' + i % 26), width));
            session.Log.Flush();
        }
        page.MergedLog.Flush();
        long retainedMemory = GC.GetTotalMemory(true) - initialMemory;
        int totalRows = page.Sessions.Sum(s => s.Log.Count);
        int totalChars = page.Sessions.Sum(s => s.Log.Entries.Sum(e => e.Text.Length));
        int mergedChars = page.MergedLog.Entries.Sum(e => e.Text.Length);
        Console.WriteLine($"      Log128 sessions={sessionCount} rows={rows} chars={width} retained_rows={totalRows} " +
            $"session_chars={totalChars} merged_chars={mergedChars} managed_delta_bytes={retainedMemory}");
        check("Terminal.Udp128LogBudget", totalChars <= 9 * 1024 * 1024 && mergedChars <= 8 * 1024 * 1024
            && page.CurrentSession!.Log.Count == rows && page.Sessions.All(s => s.Log.Count > 0),
            $"retained_rows={totalRows}, characters={totalChars}, merged={mergedChars}");
        page.SelectedChoice = page.Choices.First(c => c.Session == page.Sessions[1]);
        check("Terminal.Udp128EvictionsVisible", page.CurrentSession == page.Sessions[1] && page.BufferEvictedText.Length > 0
            && !page.BufferEvictedText.Contains("Session.") && page.CurrentSession.Log.EvictedRows + page.BufferUsageCount == rows,
            $"text={page.BufferEvictedText}, count={page.BufferUsageCount}");
        page.ClearLogCommand.Execute(null);
        check("Terminal.ClearResetsEvictions", page.BufferEvictedText.Length == 0 && page.BufferUsageCount == 0,
            $"text={page.BufferEvictedText}, count={page.BufferUsageCount}");
        await page.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        check("Terminal.Udp128Shutdown", page.ActiveCount == 0 && page.Sessions.All(s => !s.Service.IsRunning),
            $"active={page.ActiveCount}");
    }

    private static async Task CheckViewsAsync(Action<string, bool, string> check)
    {
        var app = (App)Application.Current!;
        var page = app.TryGetService<UdpViewModel>()!;
        var view = new UdpView { DataContext = page };
        var window = new Window { Width = 1250, Height = 820, Content = view };
        window.Show();
        try
        {
            await Task.Delay(80);
            var session = page.CurrentSession!;
            session.LocalAddress = "127.0.0.1";
            session.LocalPort = FreeUdpPort().ToString();
            var stop = view.GetVisualDescendants().OfType<Button>().Single(b => b.Command == session.StopCommand);
            var input = view.GetVisualDescendants().OfType<TextBox>().Single(b => b.Text == session.LocalPort);
            bool notified = false;
            page.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(page.BufferUsageCount)) notified = true;
            };
            session.Log.Append(LogKind.System, "test");
            await Task.Delay(100);
            check("Terminal.LogCountUpdates", notified && page.BufferUsageCount > 0, $"notified={notified}, lines={page.BufferUsageCount}");

            var starting = session.StartCommand.ExecuteAsync(null);
            check("Terminal.CanStopAndFreezeDuringStart", stop.IsEffectivelyEnabled && !input.IsEffectivelyEnabled,
                $"status={session.ConnectionStatus}, stop={stop.IsEffectivelyEnabled}, input={input.IsEffectivelyEnabled}");
            session.StopCommand.Execute(null);
            await starting;
            await Task.Delay(100);
            check("Terminal.StopDuringStart", !session.IsActive && !session.Service.IsRunning && session.ConnectionStatus == ConnectionStatus.Idle,
                $"vm={session.IsActive}, service={session.Service.IsRunning}, status={session.ConnectionStatus}");
            if (session.IsActive || session.Service.IsRunning) session.StopCommand.Execute(null);
            await session.StartCommand.ExecuteAsync(null);
            await Task.Delay(20);
            check("Terminal.RestartAfterStop", session.IsRunning && session.Service.IsRunning, $"status={session.ConnectionStatus}");
            session.StopCommand.Execute(null);
            await CheckUdpPageAsync(check, page, view);

            var tcp = app.TryGetService<TcpServerViewModel>()!;
            ((IViewState)tcp).RestoreState(new TcpServerViewState { Sessions = null!, Port = "43212", ModeIndex = 99 });
            check("Terminal.TcpRestoreV1", tcp.Sessions.Count == 1 && tcp.CurrentSession?.Port == "43212"
                && tcp.CurrentSession.ModeIndex == 0, $"port={tcp.CurrentSession?.Port}");
            var tcpView = new TcpServerView { DataContext = tcp };
            window.Content = tcpView;
            await Task.Delay(50);
            await CheckTcpPageAsync(check, tcp, tcpView);
            var serial = app.TryGetService<SerialPortViewModel>()!;
            window.Content = new SerialPortView { DataContext = serial };
            await Task.Delay(50);
            check("Terminal.ThreeViewsLoad", true, "");

            var exiting = Task.WhenAll(tcp.StopAsync(), page.StopAsync(), serial.StopAsync());
            await exiting.WaitAsync(TimeSpan.FromSeconds(5));
            await tcp.StopAsync();
            check("Terminal.ShutdownStopsAllTransports", tcp.Sessions.All(s => !s.Service.IsRunning && !s.IsActive && !s.CanStart)
                && page.Sessions.All(s => !s.Service.IsRunning && !s.IsActive && !s.CanStart)
                && serial.Sessions.All(s => !s.IsActive && !s.CanStart), "退出后仍有活动连接或仍可启动");

            tcp.Dispose();
            page.Dispose();
            serial.Dispose();
            check("Terminal.DisposeReleasesHubs", app.TryGetService<ISessionHub<ITcpServerService>>()!.Count == 0
                && app.TryGetService<ISessionHub<IUdpService>>()!.Count == 0
                && app.TryGetService<ISerialPortHub>()!.Sessions.Count == 0,
                "退出时仍有会话留在 Hub");
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task<bool> WaitAsync(Func<bool> predicate, int timeoutMs = 2000)
    {
        var sw = Stopwatch.StartNew();
        while (!predicate() && sw.ElapsedMilliseconds < timeoutMs) await Task.Delay(15);
        return predicate();
    }

    private static async Task CheckUdpPageAsync(Action<string, bool, string> check, UdpViewModel page, UdpView view)
    {
        var combo = view.GetVisualDescendants().OfType<ComboBox>().Single(c => c.ItemsSource == page.Choices);
        int initialCount = page.TotalSessions;
        for (int i = 0; i < 3; i++)
        {
            combo.SelectedItem = page.Choices.Last(c => c.IsAddItem);
            if (!await WaitAsync(() => page.TotalSessions == initialCount + i + 1)) break;
            await Task.Delay(20);
        }
        check("Terminal.UdpCreate3FromCombo", page.TotalSessions == initialCount + 3,
            $"count={page.TotalSessions}");
        if (page.TotalSessions < 3) return;

        var a = page.Sessions[0];
        var b = page.Sessions[1];
        a.LocalAddress = b.LocalAddress = a.RemoteAddress = b.RemoteAddress = "127.0.0.1";
        a.LocalPort = b.RemotePort = FreeUdpPort().ToString();
        await a.StartCommand.ExecuteAsync(null);
        b.LocalPort = a.RemotePort = FreeUdpPort().ToString();
        await b.StartCommand.ExecuteAsync(null);

        var conflict = page.Sessions[2];
        conflict.LocalAddress = a.LocalAddress;
        conflict.LocalPort = a.LocalPort;
        await conflict.StartCommand.ExecuteAsync(null);
        check("Terminal.UdpConflictBlocked", a.IsRunning && b.IsRunning && !conflict.Service.IsRunning
            && conflict.ConnectionStatus == ConnectionStatus.Error, $"active={page.ActiveCount}");

        combo.SelectedItem = page.Choices.Single(c => c.Session == b);
        var sendButton = view.GetVisualDescendants().OfType<Button>().Single(btn => btn.Command == page.SendCommand);
        a.SendText = b.SendText = "";
        bool emptyBlocked = !sendButton.IsEffectivelyEnabled && !page.SendCommand.CanExecute(null);
        b.SendText = "headless-loopback";
        check("Terminal.ManualSendGuard", emptyBlocked && sendButton.IsEffectivelyEnabled && page.SendCommand.CanExecute(null),
            $"emptyBlocked={emptyBlocked}, enabled={sendButton.IsEffectivelyEnabled}");
        combo.SelectedItem = page.Choices.Single(c => c.Session == conflict);
        bool inactiveBlocked = !page.CanSend;
        page.SendToAll = true;
        check("Terminal.SendAllFromInactive", inactiveBlocked && page.CanSend && page.SendCommand.CanExecute(null),
            $"inactiveBlocked={inactiveBlocked}, all={page.CanSend}");
        await page.SendCommand.ExecuteAsync(null);
        page.SendToAll = false;
        combo.SelectedItem = page.Choices.Single(c => c.Session == b);
        bool unread = await WaitAsync(() => a.HasUnread && a.Log.Entries.Any(e => e.Text == b.SendText)
            && page.MergedLog.Entries.Any(e => e.Text.Contains(a.DisplayName) && e.Text.Contains(b.SendText)));
        check("Terminal.UdpInactiveUnreadAndMerged", unread, $"unread={a.UnreadCount}, merged={page.MergedLog.Count}");
        combo.SelectedItem = page.Choices.Single(c => c.Session == a);
        check("Terminal.UdpSelectedMarksRead", a.UnreadCount == 0 && page.CurrentSession == a,
            $"unread={a.UnreadCount}");

        var prior = I18nManager.Instance.Culture;
        string before = page.AggregateText;
        I18nManager.Instance.Culture = new CultureInfo(prior?.Name == "zh-CN" ? "en-US" : "zh-CN");
        await Task.Delay(30);
        check("Terminal.UdpLiveLocalization", before != page.AggregateText && !page.AggregateText.Contains("Udp."),
            $"before={before}, after={page.AggregateText}");
        if (prior is not null) I18nManager.Instance.Culture = prior;

        page.CloseSessionCommand.Execute(null);
        using var reusable = new UdpClient(new IPEndPoint(IPAddress.Loopback, int.Parse(a.LocalPort)));
        check("Terminal.CloseReleasesOnlySelected", !a.Service.IsRunning && b.Service.IsRunning
            && !page.Sessions.Contains(a), $"a={a.Service.IsRunning}, b={b.Service.IsRunning}");
    }

    private static async Task CheckTcpPageAsync(Action<string, bool, string> check, TcpServerViewModel page, TcpServerView view)
    {
        var session = page.CurrentSession!;
        using var reserve = new TcpListener(IPAddress.Loopback, 0);
        reserve.Start();
        int port = ((IPEndPoint)reserve.LocalEndpoint).Port;
        reserve.Stop();
        session.Address = "127.0.0.1";
        session.Port = port.ToString();
        await session.StartCommand.ExecuteAsync(null);
        session.SendText = "a";
        session.PollInterval = 80;
        session.EnableSendCount = true;
        session.SendCount = 1;
        session.StartPollingCommand.Execute(null);
        await Task.Delay(180);
        check("Terminal.TcpPollWaitsForClient", session.IsPolling && session.TxCount == 0, $"sent={session.TxCount}");

        using var first = new TcpClient();
        using var second = new TcpClient();
        await first.ConnectAsync(IPAddress.Loopback, port);
        await WaitAsync(() => !session.IsPolling);
        check("Terminal.TcpPollCountsActualWrites", first.Available == 1 && !session.IsPolling,
            $"available={first.Available}, polling={session.IsPolling}");
        await second.ConnectAsync(IPAddress.Loopback, port);
        bool connected = await WaitAsync(() => session.ConnectedClients.Count == 2);
        check("Terminal.TcpPeerList", connected, $"count={session.ConnectedClients.Count}");

        var peers = view.GetVisualDescendants().OfType<ListBox>().Single(c => c.ItemsSource == session.ConnectedClients);
        peers.SelectedIndex = 0;
        check("Terminal.TcpSelectedPeerBinding", session.SelectedClient == session.ConnectedClients.FirstOrDefault()
            && session.SelectedClient?.EndsWith($":{((IPEndPoint)first.Client.LocalEndPoint!).Port}", StringComparison.Ordinal) == true,
            $"selected={session.SelectedClient}, first={first.Client.LocalEndPoint}");
        var clear = BoundButton(view, session.ClearClientSelectionCommand);
        bool enabled = clear.IsEffectivelyEnabled && Equals(clear.Content, LocalizationRegistry.Get("Tcp.Button_ClearClientSelection"));
        clear.Command!.Execute(null);
        await page.SendCommand.ExecuteAsync(null);
        bool broadcast = await WaitAsync(() => first.Available == 2 && second.Available == 1);
        check("Terminal.ClearClientRestoresBroadcast", enabled && peers.SelectedIndex == -1 && !clear.IsEffectivelyEnabled
            && !session.KickClientCommand.CanExecute(null) && broadcast, $"first={first.Available}, second={second.Available}, selected={peers.SelectedIndex}");
        if (second.Available > 0) second.GetStream().ReadByte();
        peers.SelectedIndex = 0;
        session.EnableSendCount = false;
        session.StartPollingCommand.Execute(null);
        await WaitAsync(() => first.Available >= 4);
        session.KickClientCommand.Execute(null);
        await WaitAsync(() => !session.IsPolling);
        await Task.Delay(150);
        check("Terminal.KickStopsOnlySelectedPoll", !session.IsPolling && session.IsListening &&
            session.ConnectedClients.Count == 1 && second.Available == 0,
            $"polling={session.IsPolling}, clients={session.ConnectedClients.Count}, other={second.Available}");

        var utf8 = Encoding.UTF8.GetBytes("通信");
        await second.GetStream().WriteAsync(utf8.AsMemory(0, 1));
        await WaitAsync(() => session.RxCount >= 1);
        await second.GetStream().WriteAsync(utf8.AsMemory(1));
        bool decoded = await WaitAsync(() => session.Log.Entries.Any(e => e.Kind == LogKind.Rx && e.Text.Contains("通信")));
        check("Terminal.TcpSplitUtf8Text", decoded && !session.Log.Entries.Any(e => e.Text.Contains('�')), "文本被错误替换");
        session.IsHexDisplay = true;
        long before = session.RxCount;
        await second.GetStream().WriteAsync(new byte[] { 0xA5, 0x5A });
        bool hex = await WaitAsync(() => session.Log.Entries.Any(e => e.Text == "A5 5A"));
        check("Terminal.TcpSwitchHex", hex && session.RxCount > before, $"rx={session.RxCount}");
        // 保持会话活跃，交给生命周期测试释放。
    }

    private sealed class Interactions : IFileDialogService, INotificationService
    {
        public string? Path { get; set; }
        public int Errors { get; private set; }
        public int Successes { get; private set; }
        public TaskCompletionSource<string?>? Pending { get; set; }
        public void ShowError(string message) => Errors++;
        public void ShowSuccess(string message) => Successes++;
        public void ShowWarn(string message) { }
        public void ShowInfo(string message) { }
        public Task<string?> PickSaveFileAsync(string title, string? defaultFileName = null,
            IReadOnlyList<FilePickerFileType>? filters = null) => Pending?.Task ?? Task.FromResult(Path);
        public Task<string?> PickOpenFileAsync(string title, IReadOnlyList<FilePickerFileType>? filters = null) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>?> PickOpenFilesAsync(string title, IReadOnlyList<FilePickerFileType>? filters = null) => throw new NotSupportedException();
        public Task<string?> PickFolderAsync(string title) => throw new NotSupportedException();
        public void OpenInExplorer(string folderPath) => throw new NotSupportedException();
    }
}
