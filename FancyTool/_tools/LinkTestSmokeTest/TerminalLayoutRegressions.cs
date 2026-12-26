using Avalonia;
using Avalonia.Automation;
using FancyToolAva.Models;
using FancyToolAva.Services;
using FancyToolAva.Views.Controls;
using System.Net;
using System.Net.Sockets;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;
using FancyToolAva;
using FancyToolAva.Models.ViewStates;
using FancyToolAva.ViewModels;
using FancyToolAva.Views;
using Lang.Avalonia;
using System.Globalization;
using System.Windows.Input;

internal static partial class TerminalRegressions
{
    private static async Task RunLayoutAsync(Action<string, bool, string> check, string directory)
    {
        Console.WriteLine($"      layout evidence={directory}");
        var app = (App)Application.Current!;
        var serial = app.TryGetService<SerialPortViewModel>()!;
        var udp = app.TryGetService<UdpViewModel>()!;
        var tcp = app.TryGetService<TcpServerViewModel>()!;
        ((IViewState)serial).RestoreState(new SerialPortViewState { SelectedPort = "COM-TEST" });
        var serialView = new SerialPortView { DataContext = serial };
        var udpView = new UdpView { DataContext = udp };
        var tcpView = new TcpServerView { DataContext = tcp };
        var window = new Window { Content = serialView, Width = 852, Height = 552 };
        window.Show();
        try
        {
            // 减去导航栏与标题栏后，分别对应 900×600 和 1240×820 主窗口。
            foreach (string culture in new[] { "zh-CN", "en-US" })
            foreach (bool narrow in new[] { true, false })
            {
                I18nManager.Instance.Culture = CultureInfo.GetCultureInfo(culture);
                app.RequestedThemeVariant = narrow ? ThemeVariant.Dark : ThemeVariant.Light;
                window.Width = narrow ? 852 : 1020;
                window.Height = narrow ? 552 : 772;
                string suffix = $"{culture}-{window.Width}";
                await ShowAsync(window, serialView);
                CheckActions(check, $"Serial-{suffix}", serialView, serial.RefreshPortsCommand,
                    serial.CurrentSession!.ConnectCommand, serial.CurrentSession.DisconnectCommand,
                    serial.CloseSessionCommand, serial.SendCommand);
                Capture(window, directory, $"Serial-{suffix}");

                udp.FunctionIndex = 0;
                await ShowAsync(window, udpView);
                CheckActions(check, $"Udp-{suffix}", udpView, udp.CurrentSession!.StartCommand,
                    udp.CurrentSession.StopCommand, udp.CloseSessionCommand, udp.SendCommand);
                Capture(window, directory, $"Udp-{suffix}");
                udp.FunctionIndex = 1;
                udp.LinkRoleIndex = 1;
                await ArrangeAsync(window);
                CheckActions(check, $"UdpLink-{suffix}", udpView, udp.StartLinkTestCommand, udp.StopLinkTestCommand);
                Capture(window, directory, $"UdpLink-{suffix}");

                tcp.FunctionIndex = 0;
                await ShowAsync(window, tcpView);
                CheckActions(check, $"Tcp-{suffix}", tcpView, tcp.CurrentSession!.StartCommand,
                    tcp.CurrentSession.StopCommand, tcp.CloseSessionCommand, tcp.SendCommand);
                Capture(window, directory, $"Tcp-{suffix}");
                tcp.FunctionIndex = 1;
                tcp.LinkRoleIndex = 0;
                await ArrangeAsync(window);
                CheckActions(check, $"TcpLink-{suffix}", tcpView, tcp.StartLinkTestCommand, tcp.StopLinkTestCommand);
                Capture(window, directory, $"TcpLink-{suffix}");
            }

            window.Width = 852;
            window.Height = 552;
            tcp.FunctionIndex = udp.FunctionIndex = 0;
            udp.LinkRoleIndex = 0;
            var port = serial.CurrentSession!;
            port.BaudRateIndex = port.ParityIndex = port.StopBitsIndex = port.DataBitsIndex = port.EncodingIndex = -1;
            tcp.FunctionIndex = udp.FunctionIndex = tcp.LinkRoleIndex = udp.LinkRoleIndex = -1;
            tcp.CurrentSession!.ModeIndex = udp.CurrentSession!.ModeIndex = -1;
            check("Layout.IgnoreInvalidSelections", port.BaudRateIndex >= 0 && port.ParityIndex >= 0
                && port.StopBitsIndex >= 0 && port.DataBitsIndex >= 0 && port.EncodingIndex >= 0
                && tcp.FunctionIndex == 0 && udp.FunctionIndex == 0 && tcp.LinkRoleIndex == 0 && udp.LinkRoleIndex == 0
                && tcp.CurrentSession.ModeIndex == 0 && udp.CurrentSession.ModeIndex == 0, "取消选择写入了无效索引");
            foreach (var view in new Control[] { serialView, tcpView, udpView })
            {
                await ShowAsync(window, view);
                var expander = view.GetVisualDescendants().OfType<Expander>().Single();
                expander.IsExpanded = true;
                await Task.Delay(300);
                var options = expander.GetVisualDescendants().OfType<TerminalSendOptions>().Single();
                var interval = options.GetVisualDescendants().OfType<NumericUpDown>().First();
                interval.BringIntoView();
                await ArrangeAsync(window);
                check($"Layout.{view.GetType().Name}Options", Inside(interval, view), $"interval={interval.TranslatePoint(default, view)}");
                Capture(window, directory, $"{view.GetType().Name}-expanded");
            }
            await CheckLogScrollAsync(check, window, udpView, udp);
            await CheckRunningAsync(check, window, udpView, udp, directory);
        }
        finally
        {
            await Task.WhenAll(serial.StopAsync(), udp.StopAsync(), tcp.StopAsync());
            window.Close();
            serial.Dispose();
            udp.Dispose();
            tcp.Dispose();
        }
    }

    private static Button BoundButton(Control view, ICommand command)
        => view.GetVisualDescendants().OfType<Button>().Single(b => b.Command == command);

    private static async Task CheckLogScrollAsync(Action<string, bool, string> check, Window window, UdpView view, UdpViewModel page)
    {
        var log = page.CurrentSession!.Log;
        var list = view.GetVisualDescendants().OfType<LogBufferView>().Single();
        var scroll = list.GetVisualDescendants().OfType<ScrollViewer>().Single();
        var toggle = BoundButton(view, page.ToggleScrollCommand);
        bool AtEnd() => scroll.Offset.Y > 0 && Math.Abs(scroll.ScrollBarMaximum.Y - scroll.Offset.Y) < 1;
        void AppendBatch()
        {
            for (int i = 0; i < 100; i++) log.Enqueue(LogKind.System, $"row {i}");
            log.Flush();
        }

        AppendBatch();
        check("Layout.FollowLog", await WaitAsync(AtEnd), $"offset={scroll.Offset}, max={scroll.ScrollBarMaximum}");
        toggle.Command!.Execute(null);
        scroll.ScrollToHome();
        await ArrangeAsync(window);
        AppendBatch();
        await ArrangeAsync(window);
        check("Layout.PauseLog", !page.FollowLog && !list.AutoScrollToEnd && scroll.Offset.Y == 0
            && Equals(toggle.Content, LocalizationRegistry.Get("Session.Button_ResumeScroll")), $"offset={scroll.Offset}");
        page.FunctionIndex = 1;
        await ArrangeAsync(window);
        AppendBatch();
        page.FunctionIndex = 0;
        await ArrangeAsync(window);
        check("Layout.StayPausedAfterReturn", !page.FollowLog && scroll.Offset.Y == 0, $"offset={scroll.Offset}");
        toggle.Command.Execute(null);
        check("Layout.ResumeLog", await WaitAsync(AtEnd) && page.FollowLog, $"offset={scroll.Offset}, max={scroll.ScrollBarMaximum}");
        page.FunctionIndex = 1;
        await ArrangeAsync(window);
        AppendBatch();
        await ArrangeAsync(window);
        page.FunctionIndex = 0;
        await ArrangeAsync(window);
        check("Layout.FollowAfterReturn", await WaitAsync(AtEnd), $"offset={scroll.Offset}, max={scroll.ScrollBarMaximum}");
    }

    private static async Task CheckRunningAsync(Action<string, bool, string> check, Window window, UdpView view,
        UdpViewModel page, string directory)
    {
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var session = page.CurrentSession!;
        session.LocalAddress = session.RemoteAddress = page.LinkLocalAddress = "127.0.0.1";
        session.LocalPort = page.LinkLocalPort = FreeUdpPort().ToString();
        session.RemotePort = ((IPEndPoint)receiver.Client.LocalEndPoint!).Port.ToString();
        session.SendText = "test";
        session.PollInterval = 100;
        session.EnableSendCount = false;
        await session.StartCommand.ExecuteAsync(null);
        var start = BoundButton(view, session.StartPollingCommand);
        var stop = BoundButton(view, session.StopPollingCommand);
        start.Command!.Execute(null);
        bool received = await WaitAsync(() => receiver.Available >= 4);
        var all = view.GetVisualDescendants().OfType<CheckBox>().Single(c =>
            Equals(c.Content, LocalizationRegistry.Get("Session.Label_SendAllSessions")));
        foreach (var culture in new[] { "zh-CN", "en-US" })
        {
            string? previousCulture = I18nManager.Instance.Culture?.Name;
            I18nManager.Instance.Culture = CultureInfo.GetCultureInfo(culture);
            check("Layout.ActiveStatus-" + culture, previousCulture != culture && session.StatusText == session.StateText,
                $"status={session.StatusText}, state={session.StateText}");
            await ArrangeAsync(window);
            CheckActions(check, "Polling-" + culture, view, session.StopPollingCommand, page.SendCommand);
            check("Layout.TimedSend-" + culture, received && !start.IsEffectivelyVisible && stop.IsEffectivelyEnabled
                && Equals(stop.Content, LocalizationRegistry.Get("Session.Button_StopTimedSend"))
                && Equals(AutomationProperties.GetHelpText(stop), LocalizationRegistry.Get("Session.Hint_TimedSend"))
                && Equals(AutomationProperties.GetHelpText(all), LocalizationRegistry.Get("Session.Hint_SendAllSessions")),
                $"received={received}, stop={stop.Content}, all={AutomationProperties.GetHelpText(all)}");
            Capture(window, directory, "Polling-" + culture);
        }
        stop.Command!.Execute(null);
        await ArrangeAsync(window);
        check("Layout.StopTimedSend", !session.IsPolling && Inside(start, view) && !stop.IsEffectivelyVisible, "定时发送未复位");
        page.FunctionIndex = 1;
        await ArrangeAsync(window);
        var warning = view.GetVisualDescendants().OfType<TextBlock>().Single(t =>
            t.Text == LocalizationRegistry.Get("LinkTest.Hint_StopSessions"));
        check("Layout.BeforeLinkTest", session.IsActive && Inside(warning, view), $"session={session.IsActive}, warning={warning.Bounds}");
        CheckActions(check, "Warning", view, page.StartLinkTestCommand, page.StopLinkTestCommand);
        Capture(window, directory, "BeforeLinkTest");
        await page.StartLinkTestCommand.ExecuteAsync(null);
        await ArrangeAsync(window);
        var previous = page.LinkTest.StatusText;
        I18nManager.Instance.Culture = CultureInfo.GetCultureInfo("zh-CN");
        await ArrangeAsync(window);
        check("Layout.LinkTestActive", !session.IsActive && !warning.IsEffectivelyVisible && page.LinkTest.IsRunning
            && !BoundButton(view, page.StartLinkTestCommand).IsEffectivelyEnabled
            && BoundButton(view, page.StopLinkTestCommand).IsEffectivelyEnabled
            && page.LinkTest.StatusText != previous
            && view.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == page.LinkTest.StatusText && Inside(t, view)),
            $"session={session.IsActive}, previous={previous}, status={page.LinkTest.StatusText}");
        Capture(window, directory, "LinkTestActive");
        page.FunctionIndex = 0;
        check("Layout.StopLinkOnReturn", await WaitAsync(() => !page.LinkTest.IsRunning), page.LinkTest.StatusText);
    }

    private static async Task ShowAsync(Window window, Control view)
    {
        window.Content = view;
        await ArrangeAsync(window);
    }

    private static async Task ArrangeAsync(Window window)
    {
        await Task.Delay(75);
        window.UpdateLayout();
    }

    private static void CheckActions(Action<string, bool, string> check, string name, Control view, params ICommand[] commands)
    {
        var errors = new List<string>();
        foreach (var command in commands)
        {
            var action = view.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Command == command && b.IsEffectivelyVisible);
            if (action == null) errors.Add("missing command");
            else if (!Inside(action, view)) errors.Add($"{action.Content} at {action.TranslatePoint(default, view)} {action.Bounds.Size}");
        }
        string detail = $"view={view.Bounds.Size} clipped={string.Join(", ", errors)}";
        if (errors.Count > 0) Console.WriteLine("      " + detail);
        check($"Layout.{name}", errors.Count == 0, detail);
    }

    private static bool Inside(Control target, Control view)
    {
        if (!target.IsEffectivelyVisible || target.Bounds.Width <= 0 || target.Bounds.Height <= 0) return false;
        foreach (var root in target.GetVisualAncestors().OfType<Control>().Where(x => x.ClipToBounds || x == view || x is ScrollViewer))
        {
            if (target.TranslatePoint(default, root) is not { } point || point.X < -1 || point.Y < -1 ||
                point.X + target.Bounds.Width > root.Bounds.Width + 1 || point.Y + target.Bounds.Height > root.Bounds.Height + 1)
                return false;
        }
        return true;
    }

    private static void Capture(Window window, string directory, string name)
    {
        if (Environment.GetEnvironmentVariable("FANCYTOOL_LAYOUT_SCREENSHOTS") != "1") return;
        using var bitmap = new RenderTargetBitmap(new PixelSize((int)window.ClientSize.Width, (int)window.ClientSize.Height));
        bitmap.Render(window);
        bitmap.Save(Path.Combine(directory, name + ".png"), PngBitmapEncoderOptions.Default);
    }
}
