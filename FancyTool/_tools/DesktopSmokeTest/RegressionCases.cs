using System.Security.Cryptography;
using System.Text.Json;
using FancyToolAva.Models;
using FancyToolAva.Services;
using FancyToolAva.Utils;
using FancyToolAva.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;

namespace DesktopSmokeTest;

internal static partial class Program
{
    private static async Task RegressionCases()
    {
        await Case("batch-cancel-opposite-picker-preserves-resume-direction", async dir =>
        {
            string plain = CreateFile(dir, "original", "resume this decrypt");
            string encrypted = Path.Combine(dir, "pending.enc");
            string output = Directory.CreateDirectory(Path.Combine(dir, "out")).FullName;
            using var vm = CreateBatch(Files, output);
            vm.FileItems.Add(new(encrypted));
            await vm.StartDecryptCommand.ExecuteAsync(null);
            Check(vm.FailedCount == 1 && vm.HasUnfinished, "missing input should leave a failed decrypt");

            // 选目录时取消，未开始的加密任务不能改变上一次解密的恢复方向。
            vm.OutputDirectory = string.Empty;
            await vm.StartEncryptCommand.ExecuteAsync(null);
            Check(string.IsNullOrEmpty(vm.OutputDirectory) && vm.ResumeCommand.CanExecute(null), "canceled picker lost retry");
            vm.OutputDirectory = output;
            await Files.EncryptFileAsync(plain, encrypted, Key, Iv);
            await vm.ResumeCommand.ExecuteAsync(null);

            string result = Directory.GetFiles(output).Single();
            Check(vm.CompletedCount == 1 && vm.FailedCount == 0 &&
                Path.GetFileName(result) == "pending" && File.ReadAllText(result) == File.ReadAllText(plain),
                $"resume did not decrypt the original item, got {Path.GetFileName(result)}");
        });

        await Case("model-custom-directory-preserves-same-name-file", async dir =>
        {
            string previous = AppPaths.ModelsDirectory;
            string custom = Path.Combine(dir, "shared");
            AppPaths.InitializeModelsDirectory(custom);
            try
            {
                // 走真实的内置模型离线安装分支。先核对包内文件，避免把缺少模型造成的失败当成保护成功。
                var entry = VideoSrModelCatalog.Get(VideoSrModel.Anime4KCnnS).FullPrecision;
                string bundled = Path.Combine(AppContext.BaseDirectory, entry.BundledRelativePath!);
                byte[] expected = Convert.FromHexString(entry.Sha256);
                Check(SHA256.HashData(File.ReadAllBytes(bundled)).SequenceEqual(expected), "invalid bundled fixture");
                string folder = Path.Combine(custom, "VideoSr");
                string destination = CreateFile(folder, entry.FileName, "unrelated same-name model");
                byte[] prior = File.ReadAllBytes(destination);
                using var requests = new Requests();
                using var http = new HttpClient(requests);
                var installer = new ModelDownloadService(http, NullLogger<ModelDownloadService>.Instance);
                try
                {
                    await installer.EnsureModelsAsync([entry], folder);
                    Check(SHA256.HashData(File.ReadAllBytes(destination)).SequenceEqual(expected), "installation reported false success");
                    Check(Directory.EnumerateFiles(custom, "*", SearchOption.AllDirectories).Any(path =>
                        path != destination && new FileInfo(path).Length == prior.Length && File.ReadAllBytes(path).SequenceEqual(prior)),
                        "installed model replaced the previous file without a backup");
                }
                catch (Exception ex) when (ex is ModelDownloadException or IOException)
                {
                    Check(ex.Message.Contains(entry.FileName, StringComparison.Ordinal) &&
                        File.ReadAllBytes(destination).SequenceEqual(prior), "conflict did not identify and preserve the original file");
                }
                Check(requests.Paths.Count == 0, "offline model used the network");
                Check(!Directory.EnumerateFiles(custom, ".ft-*.tmp*", SearchOption.AllDirectories).Any(), "model temp leaked");
            }
            finally { AppPaths.InitializeModelsDirectory(previous); }
        });

        await Case("model-migration-rechecks-files-before-removing-originals", dir =>
        {
            var model = VideoSrModelCatalog.Get(VideoSrModel.Anime4KCnnS);
            string source = Path.Combine(dir, "src");
            string dest = Path.Combine(dir, "dest");
            Directory.CreateDirectory(Path.Combine(source, "VideoSr"));
            string full = Path.Combine("VideoSr", model.FullPrecision.FileName);
            string half = Path.Combine("VideoSr", model.HalfPrecision!.FileName);
            string bundled = Path.Combine(AppContext.BaseDirectory, model.FullPrecision.BundledRelativePath!);
            File.Copy(bundled, Path.Combine(source, full));
            // 正确的模型放错文件名也不能按清单自动接管。
            File.Copy(bundled, Path.Combine(source, half));
            var copied = ModelStorage.PrepareMigration(source, dest);
            Check(copied.Count == 1 && !File.Exists(Path.Combine(dest, half)), "accepted hash from a different manifest entry");
            File.WriteAllText(Path.Combine(source, full), "replacement");
            ModelStorage.RemoveOriginals(copied);
            Check(File.ReadAllText(Path.Combine(source, full)) == "replacement" && File.Exists(Path.Combine(source, half)),
                "deleted replaced source or personal file");

            File.Copy(bundled, Path.Combine(source, full), overwrite: true);
            copied = ModelStorage.PrepareMigration(source, dest);
            File.WriteAllText(Path.Combine(dest, full), "changed target");
            ModelStorage.RemoveOriginals(copied);
            Check(copied.Count == 1 && File.ReadAllBytes(Path.Combine(source, full)).SequenceEqual(File.ReadAllBytes(bundled)),
                "removed the only valid copy");
            return Task.CompletedTask;
        });

        await Case("scan-ignores-in-flight-outputs-only", async dir =>
        {
            string source = Path.Combine(dir, "source");
            string target = Directory.CreateDirectory(Path.Combine(dir, "target")).FullName;
            string personal = CreateFile(source, ".ft-my-file.tmp.png", "personal");
            string final = Path.Combine(source, "complete.png");
            using var pending = new AtomicOutputFile(final);
            File.WriteAllText(pending.TemporaryPath, "in flight");
            var service = new FolderCompareService(NullLogger<FolderCompareService>.Instance);
            var scanned = BatchFileScanner.Scan([source], _ => true, new());
            var comparison = await service.CompareFoldersAsync(source, target, true, false);
            Check(scanned.Count == 1 && scanned[0].File == personal, "batch scan included staging file or skipped personal file");
            Check(comparison.Count == 1 && comparison[0].RelativePath == Path.GetFileName(personal),
                "folder comparison included staging file or skipped personal file");
            pending.Commit();
            Check(BatchFileScanner.Scan([source], _ => true, new()).Count == 2, "committed file was hidden");
        });

        foreach (bool staleDisables in new[] { false, true })
            await Case(staleDisables ? "state-stale-session-can-disable-input-retention" : "state-stale-session-cannot-restore-erased-input",
                dir => StalePrivacyCase(dir, staleDisables));

        static Task StalePrivacyCase(string dir, bool staleDisables)
        {
            string previous = AppPaths.ModelsDirectory;
            string prefs = Path.Combine(AppPaths.DataDirectory, "preferences.json");
            string states = Path.Combine(AppPaths.DataDirectory, "view-states.json");
            byte[]? priorPrefs = File.Exists(prefs) ? File.ReadAllBytes(prefs) : null;
            byte[]? priorStates = File.Exists(states) ? File.ReadAllBytes(states) : null;
            try
            {
                // 两个实例加载同一份配置。无论哪个实例撤回授权，另一个实例的目录设置都必须保留。
                File.WriteAllText(prefs, """{"Preferences":{"RememberToolInputs":true}}""");
                File.WriteAllText(states, """{"Base64View":{"InputText":"removed-private-input"}}""");
                var current = OpenHost();
                var stale = OpenHost();
                Check(current.App.Preferences.RememberToolInputs == true && stale.App.Preferences.RememberToolInputs == true,
                    "failed to load initial preferences");
                string moved = Directory.CreateDirectory(Path.Combine(dir, "new-models")).FullName;
                current.App.Preferences.ModelStorageDirectory = moved;
                if (!staleDisables) current.App.Preferences.RememberToolInputs = false;
                current.Host.SaveState();
                Check(File.ReadAllText(states).Contains("removed-private-input") == staleDisables, "first save ignored privacy setting");

                if (staleDisables) stale.App.Preferences.RememberToolInputs = false;
                stale.Host.SaveState();
                using var saved = JsonDocument.Parse(File.ReadAllText(prefs));
                var options = saved.RootElement.GetProperty("Preferences");
                Check(!options.GetProperty("RememberToolInputs").GetBoolean() &&
                    !File.ReadAllText(states).Contains("removed-private-input"), "input retention remained enabled after opt-out");
                Check(options.GetProperty("ModelStorageDirectory").GetString() == moved, "stale shutdown reverted the model directory");
            }
            finally
            {
                AppPaths.InitializeModelsDirectory(previous);
                Restore(prefs, priorPrefs);
                Restore(states, priorStates);
            }
            return Task.CompletedTask;

            static (ApplicationHostService Host, AppObserveModel App) OpenHost()
            {
                var app = new AppObserveModel();
                var files = new FileService(NullLogger<FileService>.Instance);
                var views = new ViewStateService(NullLogger<ViewStateService>.Instance, app);
                var host = new ApplicationHostService(files, app, views, NullLogger<ApplicationHostService>.Instance);
                host.LoadState();
                host.LoadViewStates();
                return (host, app);
            }

            static void Restore(string path, byte[]? data)
            {
                if (data == null) File.Delete(path);
                else File.WriteAllBytes(path, data);
            }
        }

        await Case("folder-title-read-failure-is-not-a-match", async dir =>
        {
            string left = Directory.CreateDirectory(Path.Combine(dir, "left")).FullName;
            string right = Directory.CreateDirectory(Path.Combine(dir, "right")).FullName;
            string input = Path.Combine(left, "shared.wav");
            string other = Path.Combine(right, "shared.wav");
            // 无标题的 100 ms 静音 PCM。能读取时允许按文件名比较，打不开时应报告读取错误。
            using (var wav = new BinaryWriter(File.Create(input)))
            {
                wav.Write("RIFF"u8);
                wav.Write(36 + 1600);
                wav.Write("WAVEfmt "u8);
                wav.Write(16);
                wav.Write((short)1);
                wav.Write((short)1);
                wav.Write(8000);
                wav.Write(16000);
                wav.Write((short)2);
                wav.Write((short)16);
                wav.Write("data"u8);
                wav.Write(1600);
                wav.Write(new byte[1600]);
            }
            File.Copy(input, other);
            var service = new FolderCompareService(NullLogger<FolderCompareService>.Instance);
            async Task<CompareState> Compare() => (await service.CompareFoldersAsync(left, right, false, true)).Single().State;
            Check(await Compare() == CompareState.Match, "untitled WAV comparison failed");
            using (File.Open(other, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Check(await Compare() == CompareState.Error, "locked file treated as missing title");
            Check(await Compare() == CompareState.Match, "retry after unlock failed");
        });

        foreach (bool decoded in new[] { false, true })
            await Case(decoded ? "decode-save-omitted-extension-keeps-neighbour" : "preview-save-omitted-extension-keeps-neighbour",
                async dir =>
                {
                    // 文件选择器只确认了无后缀路径，补扩展名后不能覆盖另一个已有文件。
                    string source = MakeImage(dir);
                    string selected = Path.Combine(dir, "report");
                    string neighbour = CreateFile(dir, "report.png", "prior");
                    using var vm = new Img2Base64ViewModel(Images, new Picker { SavePath = selected }, new Notices());
                    if (decoded)
                    {
                        vm.Base64Input = Convert.ToBase64String(File.ReadAllBytes(source));
                        await vm.DecodeCommand.ExecuteAsync(null);
                    }
                    else await vm.LoadImageFromPathAsync(source);

                    Check(vm.HasPreview && vm.SaveDecodedImageCommand.CanExecute(null), "missing preview");
                    await vm.SaveDecodedImageCommand.ExecuteAsync(null);
                    Check(File.ReadAllText(neighbour) == "prior" && !vm.IsBusy, "existing PNG overwritten by extension inference");
                    Check(!Directory.EnumerateFiles(dir, ".ft-*.tmp*").Any(), "save conflict left temporary files");
                });

        await Case("image-box-filter-averages-checkerboard", async dir =>
        {
            // 每个目标像素恰好覆盖相同数量的黑白像素。最近邻采样会错误地输出一片纯白。
            string source = Path.Combine(dir, "checkerboard.png");
            using var input = new SKBitmap(100, 100);
            for (int y = 0; y < input.Height; y++)
            for (int x = 0; x < input.Width; x++)
                input.SetPixel(x, y, (x + y) % 2 == 0 ? SKColors.White : SKColors.Black);
            using var bytes = input.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(source, bytes.ToArray());
            string output = Path.Combine(dir, "out.png");
            await Images.ConvertImageFormatAsync(source, output, "png", scalePercent: 10, filterType: "Box");
            using var image = SKBitmap.Decode(output);
            Check(image.Width == 10 && image.Height == 10, "wrong checkerboard size");
            foreach (var color in image.Pixels)
                Check(color == new SKColor(128, 128, 128), $"unexpected box average {color}");
        });

        await Case("image-box-single-pixel-and-fractional-area", _ =>
        {
            using var space = SKColorSpace.CreateSrgb();
            foreach (var type in new[] { SKColorType.Bgra8888, SKColorType.Rgba8888 })
            {
                // 使用有行填充的预乘图。3×3 的五个红色像素和四个透明像素应得到 142 的透明度。
                using var small = new SKBitmap(new SKImageInfo(3, 3, type, SKAlphaType.Premul, space), 32);
                for (int y = 0; y < 3; y++)
                for (int x = 0; x < 3; x++)
                    small.SetPixel(x, y, (x + y) % 2 == 0 ? SKColors.Red : SKColors.Transparent);
                using var pixel = ImageConversionService.ResizeExact(small, 1, 1, "Box");
                Check(pixel.GetPixel(0, 0) == new SKColor(255, 0, 0, 142), $"wrong alpha average {pixel.GetPixel(0, 0)}");
                Check(pixel.ColorType == type && pixel.AlphaType == SKAlphaType.Premul && pixel.ColorSpace is { IsSrgb: true },
                    "box filter changed pixel format or color space");

                using var ramp = new SKBitmap(new SKImageInfo(5, 7, type, SKAlphaType.Opaque, space), 32);
                for (int y = 0; y < 7; y++)
                for (int x = 0; x < 5; x++)
                    ramp.SetPixel(x, y, new SKColor((byte)(50 * x), (byte)(35 * y), 17));
                using var reduced = ImageConversionService.ResizeExact(ramp, 3, 2, "Box");
                // 横向每格覆盖 5/3 列，纵向覆盖 7/2 行。
                for (int y = 0; y < 2; y++)
                for (int x = 0; x < 3; x++)
                    Check(reduced.GetPixel(x, y) == new SKColor((byte)(20 + 80 * x), (byte)(45 + 120 * y), 17),
                        $"fractional average ({x},{y})={reduced.GetPixel(x, y)}");
            }
            return Task.CompletedTask;
        });

        await Case("image-filter-single-pixel-symmetry", _ =>
        {
            // 对称黑白条缩至单像素宽或高时，应对两侧同等采样。
            foreach (var (w, h) in new[] { (2, 40), (40, 2) })
            {
                using var source = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
                for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    source.SetPixel(x, y, (w == 2 ? x : y) == 0 ? SKColors.White : SKColors.Black);
                foreach (string name in Filters)
                {
                    using var result = ImageConversionService.ResizeExact(source, w / 2, h / 2, name);
                    foreach (var pixel in result.Pixels)
                        Check(pixel.Red is 127 or 128 && pixel.Red == pixel.Green && pixel.Red == pixel.Blue && pixel.Alpha == 255,
                            $"{name} {w}x{h} lost one side of a symmetric pair: {pixel}");
                }
            }
            return Task.CompletedTask;
        });

        await Case("image-filter-valid-premultiplied-edges", _ =>
        {
            // 锐利边界的负权重会使某些颜色通道大于预乘透明度。必须检查原始字节，
            // GetPixel 读取时会反预乘并截断，从而掩盖损坏。
            using var input = new SKBitmap(65, 17, SKColorType.Bgra8888, SKAlphaType.Premul);
            for (int y = 0; y < input.Height; y++)
            for (int x = 0; x < input.Width; x++)
            {
                byte alpha = (byte)(((x / 3 + y / 2) % 3) switch { 1 => 0, 2 => 90, _ => 255 });
                input.SetPixel(x, y, new SKColor((byte)(y % 2 == 0 ? 255 : 0), (byte)(x % 3 == 0 ? 255 : 0),
                    (byte)((x + y) % 2 == 0 ? 255 : 0), alpha));
            }
            foreach (string name in Filters)
            {
                using var result = ImageConversionService.ResizeExact(input, 43, 12, name);
                var bytes = result.GetPixelSpan();
                for (int y = 0; y < result.Height; y++)
                for (int x = 0; x < result.Width; x++)
                {
                    int index = y * result.RowBytes + x * 4;
                    byte alpha = bytes[index + 3];
                    if (bytes[index] > alpha || bytes[index + 1] > alpha || bytes[index + 2] > alpha)
                        throw new InvalidOperationException($"{name} pixel ({x}, {y}) exceeds alpha {alpha}");
                }
            }
            return Task.CompletedTask;
        });

        await Case("image-exact-percentage-and-dimension", async dir =>
        {
            string source = Path.Combine(dir, "source.png");
            using var input = new SKBitmap(100, 200);
            input.Erase(SKColors.Green);
            using var bytes = input.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(source, bytes.ToArray());
            foreach (bool percent in new[] { true, false })
            {
                string output = Path.Combine(dir, percent ? "percent.png" : "limit.png");
                await Images.ConvertImageFormatAsync(source, output, "png",
                    scalePercent: percent ? 29 : null, maxDimension: percent ? null : 58);
                using var image = SKBitmap.Decode(output);
                Check(image.Width == 29 && image.Height == 58,
                    $"{Path.GetFileName(output)} expected 29x58, got {image.Width}x{image.Height}");
            }
        });
    }
}
