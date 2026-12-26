using System.Diagnostics;
using FancyToolAva.Services;
using SkiaSharp;

namespace DesktopSmokeTest;

internal static partial class Program
{
    private static readonly string[] Filters = ["Lanczos", "Mitchell", "Catrom", "Cubic", "Triangle", "Box"];

    private static int MeasureResize()
    {
        Console.WriteLine($"runtime={Environment.Version} os={Environment.OSVersion} processors={Environment.ProcessorCount}");
        using var input = new SKBitmap(3840, 2160, SKColorType.Bgra8888, SKAlphaType.Premul);
        Span<byte> bytes = input.GetPixelSpan();
        new Random(42).NextBytes(bytes);
        for (int i = 3; i < bytes.Length; i += 4) bytes[i] = 255;
        foreach (string filter in Filters)
        {
            for (int trial = 0; trial <= 3; trial++)
            {
                var paused = GC.GetTotalPauseDuration();
                long before = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                using var resized = ImageConversionService.ResizeExact(input, 1280, 720, filter);
                var elapsed = Stopwatch.GetElapsedTime(start);
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                var pause = GC.GetTotalPauseDuration() - paused;
                if (trial > 0)
                    Console.WriteLine($"filter={filter} trial={trial} elapsedMs={elapsed.TotalMilliseconds:F3} allocatedBytes={allocated} gcPauseMs={pause.TotalMilliseconds:F3} pixel={resized.GetPixel(640, 360)}");
            }
        }
        return 0;
    }

    private static async Task FilterCases()
    {
        await Case("image-filter-choice-distinct", async dir =>
        {
            string path = Path.Combine(dir, "pattern.png");
            using var input = new SKBitmap(63, 43);
            for (int y = 0; y < input.Height; y++)
            for (int x = 0; x < input.Width; x++)
                input.SetPixel(x, y, new SKColor((byte)(45 * x), (byte)(97 * y), (byte)((x + 2 * y) * 23), (byte)(255 - x)));
            using var encoded = input.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(path, encoded.ToArray());
            var patterns = new HashSet<string>();
            foreach (string name in Filters)
            {
                string output = Path.Combine(dir, name + ".png");
                await Images.ConvertImageFormatAsync(path, output, "png", scalePercent: 37, filterType: name);
                using var image = SKBitmap.Decode(output);
                Check(image.Width == 23 && image.Height == 15, $"unexpected {name} size");
                patterns.Add(Convert.ToBase64String(image.GetPixelSpan()));
            }
            Check(patterns.Count == Filters.Length, $"only {patterns.Count} different resize results");
        });
        await Case("image-filter-color-alpha-edges", _ =>
        {
            using var space = SKColorSpace.CreateSrgb();
            foreach (var (w,h) in new[] { (1,53), (53,1), (77,99), (2,3), (511,513) })
            {
                using var input = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul, space));
                foreach (var color in new[] { SKColors.Transparent, SKColors.Red, new SKColor(30, 85, 190, 128) })
                {
                    input.Erase(color);
                    var original = input.GetPixel(0, 0);
                    foreach (string name in Filters)
                    {
                        using var scaled = ImageConversionService.ResizeExact(input, Math.Max(1, w / 4), Math.Max(1, h / 4), name);
                        Check(scaled.ColorSpace is { IsSrgb: true }, $"color profile missing for {name}");
                        foreach (var pixel in scaled.Pixels)
                            Check(original == pixel, $"{name} changed solid color {original} -> {pixel} on {w}x{h}");
                    }
                }
            }
            return Task.CompletedTask;
        });
    }
}
