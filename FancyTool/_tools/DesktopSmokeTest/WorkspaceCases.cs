using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FancyToolAva;
using FancyToolAva.Models;
using FancyToolAva.Models.ViewStates;
using FancyToolAva.Services;
using FancyToolAva.ViewModels;
using FancyToolAva.Views;
using FluentAvalonia.UI.Controls;

namespace DesktopSmokeTest;

internal static partial class Program
{
    private sealed class LifecycleProbe : ViewModelBase, IViewLifecycle, IDisposable
    {
        public bool Fail { get; set; }
        public int Enters { get; private set; }
        public int Leaves { get; private set; }
        public int Disposals { get; private set; }

        public void OnNavigatedTo()
        {
            Enters++;
            if (Fail) throw new InvalidOperationException("test probe");
        }

        public void OnNavigatedFrom() => Leaves++;
        public void Dispose() => Disposals++;
    }

    private static Task NavigationRecoveryCase() => Case("navigation-lifecycle-recovery-before-disposal", _ =>
    {
        var factory = new NavigationFactory();
        factory.Register<LifecycleProbe, Border>();
        var original = new LifecycleProbe();
        var next = new LifecycleProbe { Fail = true };
        factory.GetPageFromObject(original);
        try
        {
            factory.GetPageFromObject(next);
            throw new InvalidOperationException("expected initial navigation error");
        }
        catch (InvalidOperationException ex) when (ex.Message == "test probe") { }
        Check(original.Enters == 2 && original.Leaves == 1 && original.Disposals == 0 &&
            next.Enters == 1 && next.Leaves == 1 && next.Disposals == 0, "failed navigation leaked or disposed the previous page");
        next.Fail = false;
        var page = factory.GetPageFromObject(next);
        Check(ReferenceEquals(page.DataContext, next) && original.Disposals == 1 && next.Enters == 2, "retry did not dispose transient");
        factory.Register<LifecycleProbe, Border>(keepAlive: true);
        factory.GetPageFromObject(new LifecycleProbe());
        Check(next.Leaves == 2 && next.Disposals == 0, "retained page disposed");
        return Task.CompletedTask;
    });

    private static async Task EarlyNavigationAsync()
    {
        var app = (App)Application.Current!;
        var window = new MainWindow();
        var main = app.TryGetService<MainWindowViewModel>()!;
        window.DataContext = main;
        var sidebar = window.FindControl<FANavigationView>("Sidebar")!;
        var frame = window.FindControl<FAFrame>("FrameView")!;
        try
        {
            // 旧版在 Loaded 之前选中子菜单会触发空引用，或在折叠菜单切换后失去选择。
            main.SelectedPage = main.Pages[1].Children[2];
            window.Show();
            await Task.Delay(320);
            Check(frame.Content is SerialPortView && ReferenceEquals(main.SelectedPage, sidebar.SelectedItem), "early navigation");
            _runs++;
            Console.WriteLine("PASS select serial tool before Loaded");
            int visits = 0;
            var home = (HomeViewModel)main.Pages[0].Content!;
            for (int round = 0; round < 4; round++)
            {
                window.Width = round % 2 == 0 ? 900 : 1240;
                window.Height = round % 2 == 0 ? 600 : 820;
                await Task.Delay(150);
                sidebar.IsPaneOpen = round % 2 != 0;
                foreach (var tool in main.NavigationItems.Skip(1))
                {
                    sidebar.SelectedItem = main.Pages[0];
                    await Task.Delay(20);
                    home.NavigateToToolCommand.Execute(tool);
                    await Task.Delay(40);
                    Check(ReferenceEquals(main.SelectedPage, tool) && ReferenceEquals(sidebar.SelectedItem, tool) &&
                          ReferenceEquals((frame.Content as Control)?.DataContext, tool.Content),
                        $"inconsistent selection {round} {tool.Label}");
                    visits++;
                }
            }
            _runs++;
            Console.WriteLine($"PASS repeated compact/expanded navigation through home and sidebar visits={visits}");

            // 构造某个工具失败时，已打开页面继续工作。用户再次点选同一入口可以重试。
            int attempts = 0;
            var retry = new PageNavigationItem("Retry", FASymbol.Home, typeof(HomeViewModel), () =>
            {
                if (++attempts == 1) throw new InvalidOperationException("Test failure on initial resolution");
                return home;
            });
            var previous = main.SelectedPage;
            var previousView = frame.Content;
            main.FooterPages.Add(retry);
            await Task.Delay(160);
            try
            {
                sidebar.SelectedItem = retry;
                await Task.Delay(180);
                Console.WriteLine($"retry attempts={attempts}, created={retry.IsContentCreated}, " +
                    $"VM={ReferenceEquals(main.SelectedPage, previous)}, sidebar={ReferenceEquals(sidebar.SelectedItem, previous)}, " +
                    $"view={ReferenceEquals(previousView, frame.Content)}, current={(main.SelectedPage as PageNavigationItem)?.Label}, " +
                    $"side={(sidebar.SelectedItem as PageNavigationItem)?.Label}, previous={(previous as PageNavigationItem)?.Label}");
                Check(ReferenceEquals(main.SelectedPage, previous) && ReferenceEquals(sidebar.SelectedItem, previous)
                    && ReferenceEquals(previousView, frame.Content) && attempts == 1 && !retry.IsContentCreated,
                    "failed page took over selection");
                var dialogs = app.TryGetService<ContentDialogService>()!;
                var error = await CurrentDialogAsync(dialogs);
                Check(error.Title?.ToString() == LocalizationRegistry.Get("Dialog.Title_Error"), "page error not reported");
                await DismissNoticeAsync(dialogs, error);
                sidebar.SelectedItem = retry;
                await Task.Delay(210);
                Check(ReferenceEquals(main.SelectedPage, retry) && ReferenceEquals(sidebar.SelectedItem, retry)
                    && frame.Content is HomeView && attempts == 2, "failed page cannot be retried");
                _runs++;
                Console.WriteLine("PASS failed tool creation preserves previous view and selection, then retries");

                var failure = new PageNavigationItem("Rapid", FASymbol.Home, typeof(HomeViewModel),
                    () => throw new InvalidOperationException("Second test failure"));
                main.FooterPages.Add(failure);
                await Task.Delay(150);
                var next = main.NavigationItems[1];
                sidebar.SelectedItem = failure;
                home.NavigateToToolCommand.Execute(next);
                var secondError = await CurrentDialogAsync(dialogs);
                await DismissNoticeAsync(dialogs, secondError);
                Check(ReferenceEquals(main.SelectedPage, next) && ReferenceEquals(sidebar.SelectedItem, next)
                    && ReferenceEquals((frame.Content as Control)?.DataContext, next.Content),
                    "late recovery overrode the latest navigation");
                _runs++;
                Console.WriteLine("PASS failed navigation does not override the next tool");
            }
            catch (Exception ex)
            {
                _runs++;
                _failed++;
                Console.WriteLine("FAIL navigation recovery " + ex);
            }
        }
        finally
        {
            await main.StopAsync();
            window.Close();
            main.Dispose();
        }
    }

    private static async Task WorkspaceAsync(bool compact)
    {
        var app = (App)Application.Current!;
        var window = new MainWindow { Width = 1240, Height = 820 };
        var main = app.TryGetService<MainWindowViewModel>()!;
        window.DataContext = main;
        try
        {
            window.Show();
            await Task.Delay(300);
            var frame = window.FindControl<FAFrame>("FrameView")!;
            var preferences = app.TryGetService<AppObserveModel>()!;
            await AppearanceAsync(app, window, preferences);
            var tools = main.Pages.SelectMany(p => p.Children).Concat(main.FooterPages).ToArray();
            var sidebar = window.FindControl<FANavigationView>("Sidebar")!;
            Check(main.NavigationItems.SequenceEqual(new[] { main.Pages[0] }.Concat(tools.Take(13))), "inconsistent sidebar items");
            Check(tools.Length == 14 && tools.All(x => !x.IsContentCreated), "eager tool construction");
            Check(frame.Content is HomeView, "no initial home page");
            var home = (HomeViewModel)main.Pages[0].Content!;
            var search = ((Control)frame.Content!).FindControl<TextBox>("ToolSearch")!;
            Check(home.VisibleTools.Count == 13 && home.Categories.Count == 6, "tool or category missing");
            search.Text = "  jXl ";
            await Task.Delay(80);
            Check(home.VisibleTools.Single().ContentType == typeof(ImageConvertViewModel), "case insensitive format search");
            home.SelectedCategory = home.Categories[1];
            Check(!home.HasMatches && !home.OpenFirstCommand.CanExecute(null), "empty search guard");
            home.ResetCommand.Execute(null);
            await Task.Delay(120);
            Check(tools.All(x => !x.IsContentCreated) && home.VisibleTools.Count == 13 && search.Text == "", "search eagerly instantiated tools");
            _runs++;
            Console.WriteLine("PASS home search, categories, clear and empty-state guard, workspace remains lazy");
            Check(tools.Take(13).All(x => !string.IsNullOrEmpty(x.Description)), "home descriptions missing");
            _runs++;
            Console.WriteLine("PASS home: no tools created, 13 descriptions, 1 settings entry");

            foreach (var theme in new[] { ThemeVariant.Default, ThemeVariant.Light, ThemeVariant.Dark })
            {
                if (theme == ThemeVariant.Dark)
                {
                    var settings = (SettingsViewModel)main.FooterPages.Single().Content!;
                    settings.SelectedLanguage = settings.AvailableLanguages.Single(l => l.Culture == "zh-CN");
                }
                preferences.Preferences.Theme = theme == ThemeVariant.Dark ? ThemeMode.Dark :
                    theme == ThemeVariant.Light ? ThemeMode.Light : ThemeMode.System;
                window.Width = compact ? window.MinWidth : theme == ThemeVariant.Dark ? 920 : 1240;
                window.Height = compact ? window.MinHeight : theme == ThemeVariant.Dark ? 640 : 820;
                await Task.Delay(80);
                Check(app.RequestedThemeVariant == theme, "settings theme binding");
                main.SelectedPage = main.Pages[0];
                await Task.Delay(240);
                Console.WriteLine($"window {theme.Key} bounds={window.Bounds.Size} client={window.ClientSize} scale={window.RenderScaling}");
                var homeView = (Control)frame.Content!;
                Check(homeView is HomeView && home.VisibleTools.All(item => !string.IsNullOrEmpty(item.TileName)
                    && !item.TileName.StartsWith("Home.") && !item.Description.StartsWith("Home.")), "missing home translations");
                var tiles = homeView.GetVisualDescendants().OfType<Button>().Where(b => b.Command == home.NavigateToToolCommand).ToArray();
                Check(tiles.Length == 13 && tiles.All(b => b.Bounds.Width > 0 && b.IsEffectivelyEnabled), "home tile command binding");
                SaveWindow(window, $"{theme.Key}-HomeViewModel");
                foreach (var entry in tools)
                {
                    if (theme == ThemeVariant.Light)
                        sidebar.SelectedItem = entry;
                    else
                        main.SelectedPage = entry;
                    await Task.Delay(90);
                    window.UpdateLayout();
                    Check(ReferenceEquals(main.SelectedPage, entry) && ReferenceEquals(sidebar.SelectedItem, entry),
                        $"sidebar selection lost: {entry.Label}");
                    var view = frame.Content as Control;
                    Check(view != null && view.Bounds.Width > 0 && view.Bounds.Height > 0 &&
                        ReferenceEquals(view.DataContext, entry.Content), $"page did not navigate: {entry.Label}");
                    if (entry.Content is SettingsViewModel settings)
                    {
                        if (theme == ThemeVariant.Default)
                            settings.SelectedLanguage = settings.AvailableLanguages.Single(l => l.Culture == "en-US");
                        await Task.Delay(70);
                        foreach (var combo in view!.GetVisualDescendants().OfType<ComboBox>())
                        {
                            Console.WriteLine($"settings {combo.Items.Count}: {combo.SelectedIndex} {combo.SelectedItem}");
                            Check(combo.Items.Count > 0 && combo.SelectedIndex >= 0, "settings selection lost after language switch");
                        }
                    }
                    if (entry.Content is FileEncryptionViewModel or SymmetricEncryptionViewModel or AsymmetricEncryptionViewModel)
                    {
                        var reveal = view!.GetVisualDescendants().OfType<CheckBox>().Single(x => x.Name == "RevealKeys");
                        var masked = view!.GetVisualDescendants().OfType<TextBox>().Where(x => x.Classes.Contains("MaskedKey")).ToArray();
                        int count = entry.Content is AsymmetricEncryptionViewModel ? 1 : 2;
                        Check(masked.Length == count && masked.All(x => x.PasswordChar != '\0'), "unmasked key");
                        string?[] inputs = masked.Select(x => x.Text).ToArray();
                        reveal.IsChecked = true;
                        await Task.Delay(30);
                        Check(masked.All(x => x.PasswordChar == '\0') && inputs.SequenceEqual(masked.Select(x => x.Text)),
                            "cannot reveal or copy key");
                        reveal.IsChecked = false;
                        await Task.Delay(30);
                        Check(masked.All(x => x.PasswordChar != '\0') && inputs.SequenceEqual(masked.Select(x => x.Text)),
                            "cannot mask key again");
                        if (entry.Content is FileEncryptionViewModel enc)
                        {
                            var actions = view!.GetVisualDescendants().OfType<Button>().Where(x =>
                                x.Command == enc.ExportKeyIvCommand || x.Command == enc.ImportKeyIvCommand).ToArray();
                            Check(actions.Length == 2 && actions.All(x => x.IsEffectivelyVisible && x.IsEffectivelyEnabled),
                                "missing import/export actions");
                        }
                    }
                    if (entry.Content is AsymmetricEncryptionViewModel asymmetric)
                    {
                        Check(string.IsNullOrEmpty(asymmetric.PrivateKey), "creating the page generated a private key");
                        asymmetric.AlgorithmIndex = 1;
                        asymmetric.InputText = "typing after switch";
                        await Task.Delay(30);
                        Check(asymmetric.InputText == "typing after switch", "late restore overwrote input");
                        asymmetric.AlgorithmIndex = 0;
                    }
                    if (entry.Content is ImageConvertViewModel images)
                    {
                        images.IsSuperResolutionEnabled = true;
                        await Task.Delay(120);
                        Check(!images.IsSuperResolutionDownloading && images.ShowModelMissingHint, "image page model/network state");
                        Check(view!.GetVisualDescendants().OfType<ComboBox>().Where(x => x.IsEffectivelyVisible)
                            .All(x => x.SelectedIndex >= 0), "image settings selection lost");
                    }
                    var leaked = view!.GetVisualDescendants().OfType<TextBlock>()
                        .FirstOrDefault(x => x.Text != null && System.Text.RegularExpressions.Regex.IsMatch(
                            x.Text, @"^[A-Z][A-Za-z0-9]+\.[A-Z][A-Za-z0-9]*_[A-Za-z0-9_]+$"));
                    Check(leaked == null, $"resource key visible: {leaked?.Text}");
                    if (theme != ThemeVariant.Default)
                    {
                        await Task.Delay(225);
                        SaveWindow(window, $"{theme.Key}-{entry.ContentType!.Name}");
                    }
                    _runs++;
                    Console.WriteLine($"PASS {theme.Key} {entry.ContentType!.Name} {view!.Bounds.Size}");
                }
            }
            main.SelectedPage = main.Pages[0];
            await Task.Delay(120);
            Check(frame.Content is HomeView, "failed to return home");
            home.Query = "TCP";
            home.OpenFirstCommand.Execute(null);
            await Task.Delay(120);
            Check(ReferenceEquals((frame.Content as Control)?.DataContext, tools[0].Content), "home tile navigation");
            _runs++;
            Console.WriteLine("PASS home return and tile navigation");
            var files = tools.Single(x => x.Content is FileEncryptionViewModel);
            main.SelectedPage = files;
            await Task.Delay(350);
            await VirtualizedQueueAsync((FileEncryptionViewModel)files.Content!, (Control)frame.Content!, window);
            await KeyDialogAsync(app, window, (FileEncryptionViewModel)files.Content!);
            await DialogCasesAsync(app, window);
            await CloseDuringWriteAsync(main, window);
        }
        finally
        {
            if (window.IsVisible) window.Close();
            main.Dispose();
        }
    }

    private static async Task AppearanceAsync(App app, MainWindow window, AppObserveModel model)
    {
        var original = model.Preferences;
        var fresh = new AppPreferences { ThemeIndex = int.MaxValue, Backdrop = BackdropMode.CustomAcrylic };
        Check(fresh.Theme == ThemeMode.System && app.RequestedThemeVariant == ThemeVariant.Default, "invalid theme");
        var host = window.FindControl<Panel>("RootLayers")!;
        var backdrop = app.TryGetService<IBackdropService>()!;
        model.Preferences = fresh;
        if (OperatingSystem.IsWindows())
        {
            var before = host.Children.OfType<ExperimentalAcrylicBorder>().Single();
            backdrop.Attach(window, host);
            original.Backdrop = BackdropMode.Transparent;
            Check(ReferenceEquals(before, host.Children.OfType<ExperimentalAcrylicBorder>().Single()), "stale/duplicate backdrop handler");
            fresh.AcrylicTintOpacity = 30;
            var changed = host.Children.OfType<ExperimentalAcrylicBorder>().Single();
            Check(changed != before && changed.Material is { TintOpacity: 0.3 }, "acrylic not refreshed");
            Check(window.Resources.ContainsKey("NavigationViewContentBackground"), "missing content backdrop");
        }
        fresh.Backdrop = BackdropMode.None;
        fresh.Theme = ThemeMode.Dark;
        await Task.Delay(80);
        Check(app.RequestedThemeVariant == ThemeVariant.Dark && window.Background is ISolidColorBrush { Color.A: 255 } &&
            !window.Resources.ContainsKey("NavigationViewContentBackground") &&
            !host.Children.OfType<ExperimentalAcrylicBorder>().Any(), "solid fallback");
        original.Theme = ThemeMode.Light;
        Check(app.RequestedThemeVariant == ThemeVariant.Dark, "inactive preference changed application theme");
        fresh.Theme = ThemeMode.System;
        _runs++;
        Console.WriteLine("PASS window theme, acrylic updates, preferences replacement, solid fallback");
    }

    private static void SaveWindow(MainWindow window, string name)
    {
        using var bitmap = new RenderTargetBitmap(new PixelSize((int)window.ClientSize.Width, (int)window.ClientSize.Height), new Vector(96, 96));
        bitmap.Render(window);
        bitmap.Save(Path.Combine(_root, name + ".png"), PngBitmapEncoderOptions.Default);
    }

    private static async Task VirtualizedQueueAsync(FileEncryptionViewModel vm, Control view, MainWindow window)
    {
        var rows = Enumerable.Range(0, 5000).Select(i => new EncryptionFileItem($"record-{i:0000}.txt")).ToArray();
        vm.FileItems.AddRange(rows);
        await Task.Delay(250);
        window.UpdateLayout();
        var list = view.GetVisualDescendants().OfType<ListBox>().Single(l => ReferenceEquals(l.ItemsSource, vm.Rows));
        int realized = list.GetVisualDescendants().OfType<ListBoxItem>().Count();
        Check(list.ItemCount == rows.Length && realized is > 0 and < 100, $"queue not virtualized: {realized}");
        list.ScrollIntoView(rows[^1]);
        await Task.Delay(200);
        window.UpdateLayout();
        var button = list.GetVisualDescendants().OfType<Button>().Single(b => ReferenceEquals(b.Command, rows[^1].RemoveCommand));
        rows[^1].IsLocked = true;
        Check(!button.IsEffectivelyEnabled, "realized remove button was not disabled");
        rows[^1].IsLocked = false;
        Check(button.IsEffectivelyEnabled, "realized remove button was not restored");
        SaveWindow(window, "Dark-VirtualizedQueue");
        vm.ClearListCommand.Execute(null);
        Check(list.ItemCount == 0 && !vm.HasRows, "queue did not clear");
        _runs++;
        Console.WriteLine($"PASS real virtualized queue rows=5000 realized={realized} scroll/lock/unlock/clear");
    }

    private static async Task CloseDuringWriteAsync(MainWindowViewModel main, MainWindow window)
    {
        string dir = Directory.CreateDirectory(Path.Combine(_root, "close-during-write")).FullName;
        string path = CreateFile(dir, "input.bin", new string('A', 512 * 1024));
        using var paused = new PausedFiles();
        using var vm = CreateBatch(paused, dir);
        vm.FileItems.Add(new(path));
        main.FooterPages.Add(new PageNavigationItem("Test", FASymbol.Document, vm));
        bool closed = false;
        window.Closed += (_, _) => closed = true;
        var run = vm.StartEncryptCommand.ExecuteAsync(null);
        try
        {
            await paused.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            window.Close();
            window.Close();
            await Task.Delay(60);
            Check(!closed && main.IsStopping && !run.IsCompleted, "window closed before background operation");
        }
        finally { paused.Release.Set(); }
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        for (int i = 0; !closed && i < 200; i++) await Task.Delay(25);
        Check(closed && !window.IsVisible && !vm.IsBusy, "window did not close after work drained");
        Check(Directory.GetFiles(dir).Single() == path, "closing committed or leaked partial output");
        _runs++;
        Console.WriteLine("PASS real window waits for pending write despite repeated Close");
    }
}
