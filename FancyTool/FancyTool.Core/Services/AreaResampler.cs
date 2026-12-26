using SkiaSharp;

namespace FancyToolAva.Services;

/// <summary>按源像素落在目标矩形内的面积做 Box 缩小。只在最终写入时舍入一次。</summary>
internal static class AreaResampler
{
    internal static SKBitmap Resize(SKBitmap source, int width, int height, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var info = source.Info;
        if (width < 1 || width > info.Width) throw new ArgumentOutOfRangeException(nameof(width));
        if (height < 1 || height > info.Height) throw new ArgumentOutOfRangeException(nameof(height));
        if (info.ColorType is not (SKColorType.Bgra8888 or SKColorType.Rgba8888) ||
            info.AlphaType is not (SKAlphaType.Premul or SKAlphaType.Opaque))
            throw new ArgumentException(LocalizationRegistry.Get("ImageConvert.Msg_DecodeFailed"), nameof(source));
        StillImageCodec.CheckSize(info.Width, info.Height);
        if ((long)source.RowBytes * info.Height > int.MaxValue)
            throw new InvalidDataException(LocalizationRegistry.Get("ImageConvert.Msg_ImageTooLarge"));

        var result = new SKBitmap();
        try
        {
            if (!result.TryAllocPixels(info.WithSize(width, height))) throw new OutOfMemoryException();
            ResizeRows(source.GetPixelSpan(), source.RowBytes, result.GetPixelSpan(), result.RowBytes,
                info.Width, info.Height, width, height, ct);
            GC.KeepAlive(source);
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    // 每轴使用整数坐标。例如 5 缩至 3，源像素占 3 格，目标像素占 5 格。
    // 整数倍缩小时把单位约到 1，可直接累加整像素。总面积不超过输入像素数，
    // 但它乘以 255 可以超出 32 位，因此权重、通道累加和坐标乘积均用 long。
    private static void ResizeRows(ReadOnlySpan<byte> input, int inputStride, Span<byte> output, int outputStride,
        int sourceWidth, int sourceHeight, int width, int height, CancellationToken ct)
    {
        bool wholeColumns = sourceWidth % width == 0;
        bool wholeRows = sourceHeight % height == 0;
        int pixelWidth = wholeColumns ? 1 : width;
        int pixelHeight = wholeRows ? 1 : height;
        int boxWidth = wholeColumns ? sourceWidth / width : sourceWidth;
        int boxHeight = wholeRows ? sourceHeight / height : sourceHeight;
        long area = (long)boxWidth * boxHeight;

        // 以 4 KiB 为一组复用行缓存。极宽图片也不需要分配整行或整幅中间图。
        Span<PixelSum> buffer = stackalloc PixelSum[128];
        for (int y = 0; y < height; y++)
        {
            long top = (long)y * boxHeight;
            int firstRow = (int)(top / pixelHeight);
            int firstWeight = pixelHeight - (int)(top % pixelHeight);
            for (int column = 0; column < width; column += buffer.Length)
            {
                var sums = buffer[..Math.Min(buffer.Length, width - column)];
                sums.Clear();
                int remaining = boxHeight;
                int row = firstRow;
                int rowWeight = firstWeight;
                while (remaining > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    var pixels = input.Slice(row * inputStride, sourceWidth * 4);
                    int covered = Math.Min(rowWeight, remaining);
                    if (wholeColumns)
                        AddWholeColumns(pixels, column, sums, boxWidth, covered);
                    else
                        AddPartialColumns(pixels, column, sums, boxWidth, pixelWidth, covered);
                    remaining -= covered;
                    row++;
                    rowWeight = pixelHeight;
                }

                int start = y * outputStride + column * 4;
                for (int i = 0; i < sums.Length; i++)
                    sums[i].Write(output.Slice(start + i * 4, 4), area);
            }
        }
    }

    private static void AddWholeColumns(ReadOnlySpan<byte> pixels, int column, Span<PixelSum> sums,
        int boxWidth, int rowWeight)
    {
        int step = boxWidth * 4;
        int offset = column * step;
        for (int i = 0; i < sums.Length; i++)
        {
            ref var sum = ref sums[i];
            int end = offset + step;
            for (; offset < end; offset += 4)
                sum.Add(pixels.Slice(offset, 4), rowWeight);
        }
    }

    private static void AddPartialColumns(ReadOnlySpan<byte> pixels, int column, Span<PixelSum> sums,
        int boxWidth, int pixelWidth, int rowWeight)
    {
        long left = (long)column * boxWidth;
        int offset = (int)(left / pixelWidth) * 4;
        int available = pixelWidth - (int)(left % pixelWidth);
        for (int i = 0; i < sums.Length; i++)
        {
            ref var sum = ref sums[i];
            int remaining = boxWidth;
            while (remaining > 0)
            {
                int covered = Math.Min(remaining, available);
                sum.Add(pixels.Slice(offset, 4), (long)covered * rowWeight);
                remaining -= covered;
                available -= covered;
                if (available == 0)
                {
                    offset += 4;
                    available = pixelWidth;
                }
            }
        }
    }

    private struct PixelSum
    {
        // BGRA 和 RGBA 都按原始通道顺序累加，保留预乘透明度，避免透明边缘变暗。
        private long _first, _green, _third, _alpha;

        public void Add(ReadOnlySpan<byte> pixel, long weight)
        {
            _first += pixel[0] * weight;
            _green += pixel[1] * weight;
            _third += pixel[2] * weight;
            _alpha += pixel[3] * weight;
        }

        public readonly void Write(Span<byte> pixel, long area)
        {
            long half = area / 2;
            pixel[0] = (byte)((_first + half) / area);
            pixel[1] = (byte)((_green + half) / area);
            pixel[2] = (byte)((_third + half) / area);
            pixel[3] = (byte)((_alpha + half) / area);
        }
    }
}
