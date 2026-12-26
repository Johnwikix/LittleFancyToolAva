using System.Diagnostics;
using Avalonia;
using Avalonia.Threading;
using FancyToolAva;
using FancyToolAva.Models;
using FancyToolAva.Services;
using FancyToolAva.ViewModels;
using FFmpeg.AutoGen;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;

namespace DesktopSmokeTest;

internal static partial class Program
{
    private const string Key = "0123456789abcdef";
    private const string Iv = "abcdef0123456789";
    private static int _runs;
    private static int _failed;
    private static string _root = null!;
    private static readonly FileEncryptionService Files = new(NullLogger<FileEncryptionService>.Instance);
    private static readonly ImageConversionService Images = new(NullLogger<ImageConversionService>.Instance);

    [STAThread]
    private static int Main(string[] args)
    {
        _root = args.Length > 0
            ? Directory.CreateDirectory(Path.Combine(Path.GetFullPath(args[0]), Guid.NewGuid().ToString("N"))).FullName
            : Directory.CreateTempSubdirectory("fancy-desktop-").FullName;
        Environment.SetEnvironmentVariable("FANCYTOOL_DATA_DIRECTORY", Path.Combine(_root, "data"));
        Console.WriteLine($"work dir: {_root}");
        if (args.Contains("--perf")) return MeasurePlanning();
        if (args.Contains("--perf-queue")) return MeasureRows();
        if (args.Contains("--perf-text")) return MeasureText();
        if (args.Contains("--perf-resize")) return MeasureResize();
        AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().SetupWithoutStarting();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        Task run = args.Contains("--early-navigation") ? EarlyNavigationAsync()
            : args.Contains("--ui") ? WorkspaceAsync(args.Contains("--compact")) : RunAsync();
        while (!run.IsCompleted)
        {
            timeout.Token.ThrowIfCancellationRequested();
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(1);
        }
        run.GetAwaiter().GetResult();
        Console.WriteLine($"runs={_runs} failures={_failed}");
        return _failed == 0 ? 0 : 1;
    }

    private static int MeasureRows()
    {
        Console.WriteLine($"runtime={Environment.Version} os={Environment.OSVersion} processors={Environment.ProcessorCount}");
        foreach (int count in new[] { 100, 10_000, 100_000 })
        {
            for (int trial = 1; trial <= 3; trial++)
            {
                var items = new EncryptionFileItem[count];
                for (int i = 0; i < items.Length; i++) items[i] = new("entry");
                // 只实现用户当前能看到的行，其他文件维持虚拟化。
                for (int i = 0; i < 20; i++) _ = items[i].RemoveCommand;
                int notifications = 0;
                items[0].RemoveCommand.CanExecuteChanged += (_, _) => notifications++;
                var paused = GC.GetTotalPauseDuration();
                long before = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                foreach (var item in items) item.IsLocked = true;
                Check(!items[0].RemoveCommand.CanExecute(null), "remove while processing");
                foreach (var item in items) item.IsLocked = false;
                TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                var pause = GC.GetTotalPauseDuration() - paused;
                Check(notifications == 2 && items[0].RemoveCommand.CanExecute(null), "remove after processing");
                Console.WriteLine($"count={count} trial={trial} elapsedMs={elapsed.TotalMilliseconds:F3} allocatedBytes={allocated} gcPauseMs={pause.TotalMilliseconds:F3}");
            }
        }
        return 0;
    }

    private static int MeasurePlanning()
    {
        Console.WriteLine($"runtime={Environment.Version} os={Environment.OSVersion} processors={Environment.ProcessorCount}");
        foreach (int count in new[] { 50, 500, 2000, 5000 })
        {
            string dir = Directory.CreateDirectory(Path.Combine(_root, count.ToString())).FullName;
            File.WriteAllText(Path.Combine(dir, "same_1.png"), "existing");
            for (int trial = 1; trial <= 3; trial++)
            {
                var planner = new FancyToolAva.Utils.OutputPathPlanner();
                long before = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                string last = "";
                for (int i = 0; i < count; i++)
                    last = planner.PlanUniquePath(dir, "same", ".png", false);
                TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Check(Path.GetFileName(last) == $"same_{count}.png", $"bad collision {last}");
                Console.WriteLine($"count={count} trial={trial} elapsedMs={elapsed.TotalMilliseconds:F2} allocatedBytes={allocated}");
            }
        }
        return 0;
    }

    private static async Task RunAsync()
    {
        await Case("app-icon-loaded-without-local-assets", _ =>
        {
            using var icon = Avalonia.Platform.AssetLoader.Open(new Uri("avares://FancyToolAva/Assets/storeIcon.ico"));
            Check(icon.Length > 0, "missing application icon");
            var assets = Avalonia.Platform.AssetLoader.GetAssets(new Uri("avares://FancyToolAva/"), null)
                .Select(uri => uri.AbsolutePath).ToArray();
            Check(assets.Any(path => path.EndsWith("/storeIcon.ico", StringComparison.Ordinal)), "empty embedded asset list");
            Check(!assets.Any(path => path.StartsWith("/Assets/Models/", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)
                || path.Contains("HeaderBackground", StringComparison.OrdinalIgnoreCase)),
                "runtime cache or obsolete media embedded in app assembly");
            return Task.CompletedTask;
        });
        ProbeCodecs();
        await NavigationRecoveryCase();
        await StateCases();
        await TextToolCases();
        await ImageCases();
        await FilterCases();
        await FolderTitleCases();
        await BatchCases();
        await RegressionCases();
        await Case("file-invalid-key-keeps-destination", async dir =>
        {
            string src = CreateFile(dir, "in", "source");
            string dst = CreateFile(dir, "out", "prior");
            await Reject(Files.EncryptFileAsync(src, dst, "invalid", Iv));
            Check(File.Exists(dst) && File.ReadAllText(dst) == "prior", "previous destination lost");
        });
        await Case("file-cancel-keeps-destination", async dir =>
        {
            string src = CreateFile(dir, "in", new string('x', 2000000));
            string dst = CreateFile(dir, "out", "prior");
            using var cancel = new CancellationTokenSource();
            await Reject(Files.EncryptFileAsync(src, dst, Key, Iv, new ProgressSink(_ => cancel.Cancel()), cancel.Token));
            Check(File.Exists(dst) && File.ReadAllText(dst) == "prior", "previous destination lost");
            Check(Directory.GetFiles(dir).Length == 2, "temporary file leaked");
        });
        await Case("file-batch-ui-thread-and-same-name", async dir =>
        {
            string a = CreateFile(Path.Combine(dir, "a"), "same", "first");
            string b = CreateFile(Path.Combine(dir, "b"), "same", "second");
            var vm = new FileEncryptionViewModel(Files, null!, new Notices(), States(), new BackupPrompt())
                { OutputDirectory = dir, KeyIvTypeIndex = 0, Key = Key, Iv = Iv };
            vm.FileItems.Add(new(a));
            vm.FileItems.Add(new(b));
            int crossThread = 0;
            foreach (var item in vm.FileItems)
                item.PropertyChanged += (_, _) => { if (!Dispatcher.UIThread.CheckAccess()) Interlocked.Increment(ref crossThread); };
            await vm.StartEncryptCommand.ExecuteAsync(null);
            Check(crossThread == 0 && vm.CompletedCount == 2 && vm.FailedCount == 0 && Directory.GetFiles(dir).Length == 2,
                $"non-UI={crossThread}, done={vm.CompletedCount}, failed={vm.FailedCount}, outputs={Directory.GetFiles(dir).Length}");
            foreach (var item in vm.FileItems)
            {
                await Files.DecryptFileAsync(item.OutputPath!, item.OutputPath + ".plain", Key, Iv);
                Check(File.ReadAllText(item.OutputPath + ".plain") == File.ReadAllText(item.FilePath), "wrong contents");
            }
        });
        await Case("folder-progress-union", async dir =>
        {
            var src = Path.Combine(dir, "a");
            var dst = Path.Combine(dir, "b");
            CreateFile(src, "shared", "first");
            CreateFile(dst, "shared", "first");
            var service = new FolderCompareService(NullLogger<FolderCompareService>.Instance);
            double progress = 0;
            var results = await service.CompareFoldersAsync(src, dst, true, false, new ProgressSink(p => progress = p));
            Check(results.Single().State == CompareState.Match && progress == 1, $"progress={progress}");
        });
        await Case("folder-read-error-is-not-a-match", async dir =>
        {
            var src = Path.Combine(dir, "a");
            var dst = Path.Combine(dir, "b");
            CreateFile(src, "shared", "first");
            using var locked = File.Open(CreateFile(dst, "shared", "second"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var service = new FolderCompareService(NullLogger<FolderCompareService>.Instance);
            var results = await service.CompareFoldersAsync(src, dst, true, true);
            Check(results.Single().State == CompareState.Error, $"state={results.Single().State}");
        });
        await Case("image-cancel-keeps-destination-and-neighbour", async dir =>
        {
            string src = MakeImage(dir);
            string dst = CreateFile(dir, "out.png", "prior");
            string neighbour = CreateFile(dir, "out.png.tmp", "user");
            using var cancel = new CancellationTokenSource();
            await Reject(Images.ConvertImageFormatAsync(src, dst, "png", cancel.Token, progress: new ProgressSink(p =>
            {
                if (p >= 0.85) cancel.Cancel();
            })));
            Check(File.ReadAllText(dst) == "prior" && File.ReadAllText(neighbour) == "user", "overwritten");
        });
        foreach (string format in new[] { "jpg", "png", "bmp", "webp", "tiff", "dds", "jxl", "heic", "gif" })
            await Case("image-" + format, async dir =>
            {
                string src = MakeImage(dir);
                string output = Path.Combine(dir, "out." + format);
                await Images.ConvertImageFormatAsync(src, output, format);
                Check(new FileInfo(output).Length > 0, "empty");
                Console.WriteLine($"  {Convert.ToHexString(File.ReadAllBytes(output).AsSpan(0, 12))}");
                using var decoded = SKBitmap.Decode(await Images.LoadPreviewPngAsync(output));
                Check(decoded is { Width: 48, Height: 32 }, $"bad output dimensions: {decoded?.Width}x{decoded?.Height}");
                var color = decoded!.GetPixel(10, 10);
                Check(color.Red > 180 && color.Green < 60 && color.Blue < 60, $"incorrect pixel {color}");
                string text = await Images.ImageToBase64Async(output) ?? throw new InvalidDataException("no encoded text");
                using var png = SKBitmap.Decode(await Images.Base64ToPngAsync(text));
                Check(png is { Width: 48, Height: 32 }, "Base64 round-trip size");
            });
    }

    private static unsafe void ProbeCodecs()
    {
        if (!FFmpegNative.TryLoad(out var error)) throw error!;
        foreach (var name in new[] { "bmp", "tiff", "dds", "gif", "libjxl", "libx265", "heif", "heic" })
            Console.WriteLine($"{name}: enc={ffmpeg.avcodec_find_encoder_by_name(name) != null} mux={ffmpeg.av_guess_format(name, null, null) != null}");
    }

    private static string CreateFile(string directory, string name, string text)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, name);
        File.WriteAllText(path, text);
        return path;
    }

    private static string MakeImage(string dir)
    {
        string src = Path.Combine(dir, "source.png");
        using var bitmap = new SKBitmap(48, 32);
        bitmap.Erase(SKColors.Red);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(src, data.ToArray());
        return src;
    }

    private static ViewStateService States() => new(NullLogger<ViewStateService>.Instance);

    private static async Task Case(string name, Func<string, Task> action)
    {
        _runs++;
        try
        {
            await action(Directory.CreateDirectory(Path.Combine(_root, name)).FullName);
            Console.WriteLine("PASS " + name);
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"FAIL {name} {ex.GetType().Name} {ex.Message}");
        }
    }

    private static async Task Reject(Task task)
    {
        try { await task; }
        catch (Exception) { return; }
        throw new InvalidOperationException("expected failure");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private sealed class ProgressSink(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    private sealed class Notices : INotificationService
    {
        public void ShowError(string message) => Console.WriteLine("error: " + message);
        public void ShowSuccess(string message) => Console.WriteLine("success: " + message);
        public void ShowInfo(string message) => Console.WriteLine("info: " + message);
        public void ShowWarn(string message) => Console.WriteLine("warn: " + message);
    }
}
