using FancyToolAva.Utils;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace FancyToolAva.Services;

public class ImageConversionService : IImageConversionService
{
    // 文本还要同时持有 UTF-16 字符串、解码字节和 UI 预览，不能沿用普通文件的 1 GiB 限制。
    public const int MaxBase64Bytes = 128 * 1024 * 1024;
    public const int MaxBase64Chars = MaxBase64Bytes * 4 / 3 + 1024;
    private const int PreviewMaxDimension = 1920;
    private const int WebpMaxDimension = 16383;
    private readonly ILogger<ImageConversionService> _logger;

    public static readonly int[] AvailableIcoSizes = [16, 32, 48, 64, 128, 256];

    public ImageConversionService(ILogger<ImageConversionService> logger)
    {
        _logger = logger;
    }

    public Task<string?> ImageToBase64Async(string imagePath, CancellationToken ct = default) =>
        Task.Run<string?>(async () =>
        {
            var bytes = await ImageToBytesAsync(imagePath, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return Convert.ToBase64String(bytes);
        }, ct);

    public Task<byte[]?> Base64ToPreviewPngAsync(string base64, CancellationToken ct = default) =>
        Task.Run<byte[]?>(async () =>
        {
            using var source = await DecodeBase64Async(base64, ct).ConfigureAwait(false);
            return EncodePreviewPng(source);
        }, ct);

    public Task<byte[]> Base64ToPngAsync(string base64, CancellationToken ct = default) =>
        Task.Run(async () =>
        {
            using var src = await DecodeBase64Async(base64, ct).ConfigureAwait(false);
            using var data = src.Encode(SKEncodedImageFormat.Png, 100)
                ?? throw new InvalidDataException(LocalizationRegistry.Get("ImageConvert.Msg_EncodeFailed", "PNG"));
            ct.ThrowIfCancellationRequested();
            return data.ToArray();
        }, ct);

    private static Task<SKBitmap> DecodeBase64Async(string text, CancellationToken ct)
    {
        if (text.Length > MaxBase64Chars)
            throw new InvalidDataException(LocalizationRegistry.Get("Img2Base64.Msg_InputTooLarge"));
        ReadOnlySpan<char> input = text.AsSpan().Trim();
        if (input.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) && input.IndexOf(',') is > 0 and var comma)
            input = input[(comma + 1)..];
        byte[] bytes = GC.AllocateUninitializedArray<byte>(input.Length / 4 * 3);
        if (!Convert.TryFromBase64Chars(input, bytes, out int count) || count == 0)
            throw new FormatException(LocalizationRegistry.Get("Img2Base64.Msg_DecodeFailInput"));
        if (count > MaxBase64Bytes)
            throw new InvalidDataException(LocalizationRegistry.Get("Img2Base64.Msg_InputTooLarge"));
        return StillImageCodec.DecodeAsync(bytes, count, ct);
    }

    public Task<string?> ConvertImageFormatAsync(
        string inputPath,
        string outputPath,
        string format,
        CancellationToken ct = default,
        int? maxDimension = null,
        string? filterType = null,
        IProgress<double>? progress = null,
        int? scalePercent = null,
        SuperResolutionModel? superResolutionModel = null,
        int superResolutionScale = 4,
        ISuperResolutionService? superResolutionService = null, bool overwrite = true)
    {
        return Task.Run<string?>(async () =>
        {
            ct.ThrowIfCancellationRequested();
            AtomicOutputFile.EnsureDifferentPaths(inputPath, outputPath);
            string targetFormat = format.ToLowerInvariant();
            if (maxDimension is <= 0) throw new ArgumentOutOfRangeException(nameof(maxDimension));
            if (scalePercent is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(scalePercent));
            using var original = await StillImageCodec.DecodeAsync(inputPath, ct).ConfigureAwait(false);
            progress?.Report(0.05);
            ct.ThrowIfCancellationRequested();

            SKBitmap? upscaled = null;
            try
            {
                if (superResolutionModel.HasValue)
                {
                    ArgumentNullException.ThrowIfNull(superResolutionService);
                    if (superResolutionScale is not (2 or 4)) throw new ArgumentOutOfRangeException(nameof(superResolutionScale));
                    long width = (long)original.Width * superResolutionScale;
                    long height = (long)original.Height * superResolutionScale;
                    if (width > SuperResolutionService.MaxOutputDimension || height > SuperResolutionService.MaxOutputDimension)
                        throw new SuperResolutionOutputTooLargeException((int)Math.Min(int.MaxValue, width),
                            (int)Math.Min(int.MaxValue, height), SuperResolutionService.MaxOutputDimension);
                    upscaled = await superResolutionService.UpscaleAsync(original, superResolutionModel.Value,
                        superResolutionScale, progress == null ? null : new UpscaleProgress(progress), ct).ConfigureAwait(false);
                }
                var source = upscaled ?? original;
                int limit = targetFormat == "webp"
                    ? Math.Min(maxDimension ?? int.MaxValue, WebpMaxDimension)
                    : maxDimension ?? int.MaxValue;
                using var resized = scalePercent is < 100 || Math.Max(source.Width, source.Height) > limit
                    ? ResizeToFit(source, limit, filterType, scalePercent ?? 100, ct)
                    : null;
                ct.ThrowIfCancellationRequested();
                progress?.Report(0.7);

                using var output = new AtomicOutputFile(outputPath);
                await StillImageCodec.EncodeAsync(resized ?? source, output.TemporaryPath, targetFormat, ct).ConfigureAwait(false);
                progress?.Report(0.95);
                output.Commit(ct, overwrite);
                progress?.Report(1);
                _logger.LogDebug("图片已保存 {Path}", outputPath);
                return outputPath;
            }
            finally
            {
                upscaled?.Dispose();
            }
        }, ct);
    }

    private sealed class UpscaleProgress(IProgress<double> progress) : IProgress<double>
    {
        public void Report(double value) => progress.Report(0.05 + value * 0.55);
    }

    public Task<byte[]?> LoadPreviewPngAsync(string imagePath, CancellationToken ct = default) =>
        Task.Run<byte[]?>(async () =>
        {
            using var src = await StillImageCodec.DecodeAsync(imagePath, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return EncodePreviewPng(src);
        }, ct);

    public async Task<byte[]> ImageToBytesAsync(string imagePath, CancellationToken ct = default)
    {
        await using var stream = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        long length = stream.Length;
        if (length > MaxBase64Bytes)
            throw new InvalidDataException(LocalizationRegistry.Get("Img2Base64.Msg_InputTooLarge"));
        var bytes = new byte[(int)length];
        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        return bytes;
    }

    public async Task<byte[]> CreateIcoBytesAsync(string imagePath, int size, CancellationToken ct = default)
    {
        if (!AvailableIcoSizes.Contains(size))
            throw new ArgumentException($"Icon size must be one of: {string.Join(", ", AvailableIcoSizes)}");

        return await Task.Run(async () =>
        {
            using var src = await StillImageCodec.DecodeAsync(imagePath, ct).ConfigureAwait(false);
            uint side = (uint)Math.Min(src.Width, src.Height);
            int x = (src.Width - (int)side) / 2;
            int y = (src.Height - (int)side) / 2;

            var info = new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info);
            var canvas = surface.Canvas;
            canvas.Clear(SKColors.Transparent);
            canvas.DrawBitmap(src, new SKRect(x, y, x + side, y + side), new SKRect(0, 0, size, size));

            using var image = surface.Snapshot();
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            byte[] pngBytes = data.ToArray();
            byte[] icoBytes = CreateIcoBytesFromPng(pngBytes, size);

            _logger.LogDebug("ICO created: {Size}x{Size} ({Bytes} bytes)", size, size, icoBytes.Length);
            return icoBytes;
        }, ct);
    }

    public async Task<bool> SaveAsIcoAsync(string imagePath, string outputPath, int size, CancellationToken ct = default, bool overwrite = true)
    {
        AtomicOutputFile.EnsureDifferentPaths(imagePath, outputPath);
        byte[] icoBytes = await CreateIcoBytesAsync(imagePath, size, ct).ConfigureAwait(false);
        using var output = new AtomicOutputFile(outputPath);
        await File.WriteAllBytesAsync(output.TemporaryPath, icoBytes, ct).ConfigureAwait(false);
        output.Commit(ct, overwrite);
        return true;
    }

    private static byte[] CreateIcoBytesFromPng(byte[] pngBytes, int size)
    {
        byte b = size >= 256 ? (byte)0 : (byte)size;
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms);
        writer.Write((short)0);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(b);
        writer.Write(b);
        writer.Write((byte)0);
        writer.Write((byte)0);
        writer.Write((short)1);
        writer.Write((short)32);
        writer.Write(pngBytes.Length);
        writer.Write(22);
        writer.Write(pngBytes);
        return ms.ToArray();
    }

    private static byte[] EncodePreviewPng(SKBitmap src)
    {
        using var resized = Math.Max(src.Width, src.Height) > PreviewMaxDimension
            ? ResizeToFit(src, PreviewMaxDimension, null)
            : null;
        using var image = SKImage.FromBitmap(resized ?? src);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidDataException(LocalizationRegistry.Get("ImageConvert.Msg_EncodeFailed", "PNG"));
        return data.ToArray();
    }

    private static SKBitmap ResizeToFit(SKBitmap src, int maxDim, string? filterType, int percent = 100, CancellationToken ct = default)
    {
        // 保持向下取整。用整数比例避免 100 × 29% 在浮点数截断后变成 28。
        int longest = Math.Max(src.Width, src.Height);
        bool limited = maxDim * 100L < (long)longest * percent;
        long numerator = limited ? maxDim : percent;
        int denominator = limited ? longest : 100;
        int width = Math.Max(1, (int)(src.Width * numerator / denominator));
        int height = Math.Max(1, (int)(src.Height * numerator / denominator));
        return ResizeExact(src, width, height, filterType, ct);
    }

    internal static SKBitmap ResizeExact(SKBitmap src, int width, int height, string? filterType, CancellationToken ct = default)
    {
        if (!string.IsNullOrEmpty(filterType))
            return StillImageCodec.Resize(src, width, height, filterType, ct);

        var info = src.Info.WithSize(width, height);
        var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
        return src.Resize(info, sampling)
            ?? throw new InvalidDataException(LocalizationRegistry.Get("ImageConvert.Msg_ImageTooLarge"));
    }
}
