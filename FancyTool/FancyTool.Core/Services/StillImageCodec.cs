using FancyToolAva.Utils;
using FFmpeg.AutoGen;
using SkiaSharp;
#if WINDOWS
using Windows.Graphics.Imaging;
#endif

namespace FancyToolAva.Services;

/// <summary>Skia 没有编码器的静态图片格式。所有原生帧和数据包只在单次转换内持有。</summary>
internal static class StillImageCodec
{
    internal const long MaxPixels = 128L * 1024 * 1024;

    internal static void CheckSize(int width, int height)
    {
        if (width < 1 || height < 1 || (long)width * height > MaxPixels)
            throw new InvalidDataException(LocalizationRegistry.Get("ImageConvert.Msg_ImageTooLarge"));
    }

    private static InvalidDataException DecodeError() =>
        new(LocalizationRegistry.Get("ImageConvert.Msg_DecodeFailed"));

    private static InvalidOperationException EncodeError(string format) =>
        new(LocalizationRegistry.Get("ImageConvert.Msg_EncodeFailed", format));

    internal static async Task<SKBitmap> DecodeAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
#if WINDOWS
        // Windows HEIF 编码器用 clean aperture 表示实际图像区域，解复用出的 HEVC 帧可能含填充。
        if (Path.GetExtension(path).ToLowerInvariant() is ".heic" or ".heif")
        {
            try
            {
                using var input = File.OpenRead(path);
                using var stream = input.AsRandomAccessStream();
                var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(ct).ConfigureAwait(false);
                int width = checked((int)decoder.OrientedPixelWidth);
                int height = checked((int)decoder.OrientedPixelHeight);
                CheckSize(width, height);
                var provider = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                    new BitmapTransform(), ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb)
                    .AsTask(ct).ConfigureAwait(false);
                byte[] bytes = provider.DetachPixelData();
                if (bytes.Length != checked(width * height * 4)) throw DecodeError();
                var result = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
                System.Runtime.InteropServices.Marshal.Copy(bytes, 0, result.GetPixels(), bytes.Length);
                return result;
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                ct.ThrowIfCancellationRequested();
            }
        }
#else
        await Task.CompletedTask;
#endif
        using var codec = SKCodec.Create(path);
        if (codec != null) return DecodeChecked(codec, ct);
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".dds" or ".tif" or ".tiff" or ".jxl" or ".heic" or ".heif" => DecodeNative(path, ct),
            _ => throw DecodeError()
        };
    }

    internal static async Task<SKBitmap> DecodeAsync(byte[] bytes, int count, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var stream = new MemoryStream(bytes, 0, count, writable: false);
        using var codec = SKCodec.Create(stream);
        if (codec != null) return DecodeChecked(codec, ct);

        // 系统 HEIF 解码和 FFmpeg 需要文件路径。只接受已知图片签名，不信任 data URI 的类型。
        string extension = NativeExtension(bytes.AsSpan(0, count)) ?? throw DecodeError();
        using var source = new AtomicOutputFile(Path.Combine(Path.GetTempPath(), "image" + extension), privateFile: true);
        await File.WriteAllBytesAsync(source.TemporaryPath, bytes.AsMemory(0, count), ct).ConfigureAwait(false);
        return await DecodeAsync(source.TemporaryPath, ct).ConfigureAwait(false);
    }

    private static string? NativeExtension(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith("DDS "u8)) return ".dds";
        if (bytes.StartsWith("II*\0"u8) || bytes.StartsWith("MM\0*"u8)) return ".tiff";
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0x0A]) ||
            bytes.StartsWith("\0\0\0\fJXL "u8)) return ".jxl";
        if (bytes.Length >= 12 && bytes[4..8].SequenceEqual("ftyp"u8) &&
            (bytes[8..12].SequenceEqual("mif1"u8) || bytes[8..11].SequenceEqual("hei"u8) ||
             bytes[8..12].SequenceEqual("hevc"u8))) return ".heic";
        return null;
    }

    private static SKBitmap DecodeChecked(SKCodec codec, CancellationToken ct)
    {
        var info = codec.Info;
        CheckSize(info.Width, info.Height);
        var pixels = new SKBitmap(new SKImageInfo(info.Width, info.Height, SKColorType.Bgra8888,
            info.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Premul, info.ColorSpace));
        try
        {
            // SKBitmap.Decode 允许不完整的输入。批处理不得把损坏图片标记为成功。
            if (codec.GetPixels(pixels.Info, pixels.GetPixels()) != SKCodecResult.Success) throw DecodeError();
            ct.ThrowIfCancellationRequested();
            if (codec.EncodedOrigin == SKEncodedOrigin.TopLeft) return pixels;
            using (pixels) return Orient(pixels, codec.EncodedOrigin);
        }
        catch
        {
            pixels.Dispose();
            throw;
        }
    }

    private static SKBitmap Orient(SKBitmap source, SKEncodedOrigin origin)
    {
        int w = source.Width;
        int h = source.Height;
        bool swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var image = new SKBitmap(source.Info.WithSize(swap ? h : w, swap ? w : h));
        try
        {
            using var canvas = new SKCanvas(image);
            // 显式应用 EXIF 方向。导出时不依赖查看器再次读取元数据。
            switch (origin)
            {
                case SKEncodedOrigin.TopRight:
                    canvas.Translate(w, 0);
                    canvas.Scale(-1, 1);
                    break;
                case SKEncodedOrigin.BottomRight:
                    canvas.Translate(w, h);
                    canvas.RotateDegrees(180);
                    break;
                case SKEncodedOrigin.BottomLeft:
                    canvas.Translate(0, h);
                    canvas.Scale(1, -1);
                    break;
                case SKEncodedOrigin.LeftTop:
                    canvas.RotateDegrees(90);
                    canvas.Scale(1, -1);
                    break;
                case SKEncodedOrigin.RightTop:
                    canvas.Translate(h, 0);
                    canvas.RotateDegrees(90);
                    break;
                case SKEncodedOrigin.RightBottom:
                    canvas.Translate(h, w);
                    canvas.RotateDegrees(90);
                    canvas.Scale(-1, 1);
                    break;
                case SKEncodedOrigin.LeftBottom:
                    canvas.Translate(0, w);
                    canvas.RotateDegrees(-90);
                    break;
            }
            canvas.DrawBitmap(source, 0, 0);
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    private static unsafe SKBitmap DecodeNative(string path, CancellationToken ct)
    {
        if (!FFmpegNative.TryLoad(out var error)) throw error!;
        using var input = new FfmpegInput(Path.GetFullPath(path), ct, timeoutSeconds: 30);
        AVFormatContext* fmt = input.Context;
        AVCodec* decoder = null;
        int index = ffmpeg.av_find_best_stream(fmt, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, &decoder, 0);
        if (index < 0 || decoder == null) throw DecodeError();
        var info = fmt->streams[index]->codecpar;
        if (info->codec_id is not (AVCodecID.AV_CODEC_ID_TIFF or AVCodecID.AV_CODEC_ID_DDS
            or AVCodecID.AV_CODEC_ID_JPEGXL or AVCodecID.AV_CODEC_ID_HEVC or AVCodecID.AV_CODEC_ID_AV1))
            throw DecodeError();
        if (info->width > 0 && info->height > 0) CheckSize(info->width, info->height);
        AVCodecContext* context = ffmpeg.avcodec_alloc_context3(decoder);
        AVFrame* frame = ffmpeg.av_frame_alloc();
        AVPacket* packet = ffmpeg.av_packet_alloc();
        try
        {
            if (context == null || frame == null || packet == null) throw new OutOfMemoryException();
            FfmpegFile.Check(ffmpeg.avcodec_parameters_to_context(context, info), "image parameters");
            context->max_pixels = MaxPixels;
            context->thread_count = 1;
            FfmpegFile.Check(ffmpeg.avcodec_open2(context, decoder, null), "image decoder");
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int read = ffmpeg.av_read_frame(fmt, packet);
                if (read < 0)
                {
                    FfmpegFile.CheckRead(read, fmt, ct);
                    FfmpegFile.Check(ffmpeg.avcodec_send_packet(context, null), "image flush");
                }
                else
                {
                    bool selected = packet->stream_index == index;
                    if (selected) FfmpegFile.Check(ffmpeg.avcodec_send_packet(context, packet), "image packet");
                    ffmpeg.av_packet_unref(packet);
                    if (!selected) continue;
                }
                if (FfmpegFile.Received(ffmpeg.avcodec_receive_frame(context, frame), "image frame"))
                    return ReadFrame(frame, ct);
                if (read < 0) throw DecodeError();
            }
        }
        finally
        {
            ffmpeg.av_packet_free(&packet);
            ffmpeg.av_frame_free(&frame);
            ffmpeg.avcodec_free_context(&context);
        }
    }

    private static unsafe SKBitmap ReadFrame(AVFrame* frame, CancellationToken ct)
    {
        CheckSize(frame->width, frame->height);
        ct.ThrowIfCancellationRequested();
        SwsContext* scale = ffmpeg.sws_alloc_context();
        AVFrame* converted = ffmpeg.av_frame_alloc();
        try
        {
            if (scale == null || converted == null) throw new OutOfMemoryException();
            converted->width = frame->width;
            converted->height = frame->height;
            converted->format = (int)AVPixelFormat.AV_PIX_FMT_BGRA;
            FfmpegFile.Check(ffmpeg.av_frame_get_buffer(converted, 32), "image buffer");
            FfmpegFile.Check(ffmpeg.sws_scale_frame(scale, converted, frame), "image color");
            var src = new SKImageInfo(frame->width, frame->height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            using var pixels = new SKPixmap(src, (nint)converted->data[0], converted->linesize[0]);
            var result = new SKBitmap(src.WithAlphaType(SKAlphaType.Premul));
            if (pixels.ReadPixels(result.Info, result.GetPixels(), result.RowBytes)) return result;
            result.Dispose();
            throw DecodeError();
        }
        finally
        {
            ffmpeg.av_frame_free(&converted);
            ffmpeg.sws_freeContext(scale);
        }
    }

    internal static unsafe SKBitmap Resize(SKBitmap source, int width, int height, string filter, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // swscale 对不足四个源像素的轴会退化为取单点，细线及图标改用精确面积平均。
        if (filter.Equals("box", StringComparison.OrdinalIgnoreCase)
            || (source.Width < 4 && width < source.Width) || (source.Height < 4 && height < source.Height))
            return AreaResampler.Resize(source, width, height, ct);
        if (!FFmpegNative.TryLoad(out var error)) throw error!;
        double* parameters = stackalloc double[2];
        SwsFlags method;
        switch (filter.ToLowerInvariant())
        {
            case "lanczos":
                method = SwsFlags.SWS_LANCZOS;
                parameters[0] = 3;
                parameters[1] = 0;
                break;
            case "triangle":
                method = SwsFlags.SWS_BILINEAR;
                parameters = null;
                break;
            default:
                method = SwsFlags.SWS_BICUBIC;
                (parameters[0], parameters[1]) = filter.ToLowerInvariant() switch
                {
                    "catrom" => (0d, 0.5d),
                    "cubic" => (1d, 0d),
                    "mitchell" => (1d / 3, 1d / 3),
                    _ => throw new ArgumentOutOfRangeException(nameof(filter))
                };
                break;
        }
        // 逐通道缩放，避免 BGRA 到 YUV 的中间转换改变纯色或让透明度 128 变为 129。
        if (source.ColorType is not (SKColorType.Bgra8888 or SKColorType.Rgba8888)
            || source.AlphaType is not (SKAlphaType.Premul or SKAlphaType.Opaque))
            throw DecodeError();
        const AVPixelFormat format = AVPixelFormat.AV_PIX_FMT_GRAY8;
        SwsFlags flags = method | SwsFlags.SWS_ACCURATE_RND | SwsFlags.SWS_BITEXACT;
        var result = new SKBitmap();
        SwsContext* scale = ffmpeg.sws_getCachedContext(null, source.Width, source.Height, format, width, height,
            format, (int)flags, null, null, parameters);
        try
        {
            if (scale == null) throw new InvalidDataException(LocalizationRegistry.Get("ImageConvert.Msg_ImageTooLarge"));
            if (!result.TryAllocPixels(source.Info.WithSize(width, height))) throw new OutOfMemoryException();
            // 四个通道依次复用两张单通道暂存图。行尾按 64 字节对齐，留出 SIMD 读写空间。
            int srcStride = (source.Width + 63) & ~63;
            int dstStride = (width + 63) & ~63;
            if ((long)srcStride * (source.Height + 1) > int.MaxValue)
                throw new InvalidDataException(LocalizationRegistry.Get("ImageConvert.Msg_ImageTooLarge"));
            using var input = new SKBitmap(new SKImageInfo(source.Width, source.Height + 1, SKColorType.Gray8, SKAlphaType.Opaque), srcStride);
            using var output = new SKBitmap(new SKImageInfo(width, height + 1, SKColorType.Gray8, SKAlphaType.Opaque), dstStride);
            byte*[] src = [(byte*)input.GetPixels(), null, null, null];
            byte*[] dst = [(byte*)output.GetPixels(), null, null, null];
            int[] srcLines = [srcStride, 0, 0, 0];
            int[] dstLines = [dstStride, 0, 0, 0];
            var pixels = (byte*)source.GetPixels();
            var resized = (byte*)result.GetPixels();
            int sourcePitch = source.RowBytes;
            int targetPitch = result.RowBytes;
            int sourceHeight = source.Height;
            int sourceWidth = source.Width;
            bool opaque = source.AlphaType == SKAlphaType.Opaque;
            for (int channel = 0; channel < (opaque ? 3 : 4); channel++)
            {
                ct.ThrowIfCancellationRequested();
                for (int y = 0; y < sourceHeight; y++)
                {
                    if ((y & 127) == 0) ct.ThrowIfCancellationRequested();
                    byte* row = pixels + y * sourcePitch + channel;
                    byte* plane = src[0] + y * srcStride;
                    for (int x = 0; x < sourceWidth; x++)
                        plane[x] = row[x * 4];
                }
                int lines = ffmpeg.sws_scale(scale, src, srcLines, 0, sourceHeight, dst, dstLines);
                if (lines != height) throw DecodeError();
                for (int y = 0; y < height; y++)
                {
                    if ((y & 127) == 0) ct.ThrowIfCancellationRequested();
                    byte* row = resized + y * targetPitch;
                    byte* plane = dst[0] + y * dstStride;
                    if (channel < 3)
                    {
                        for (int x = 0; x < width; x++) row[x * 4 + channel] = plane[x];
                    }
                    else
                    {
                        // 负旁瓣可令预乘后的颜色超过透明度。写入 A 时恢复 RGB <= A 的约束。
                        for (int x = 0; x < width; x++)
                        {
                            byte alpha = plane[x];
                            byte* pixel = row + x * 4;
                            pixel[0] = Math.Min(pixel[0], alpha);
                            pixel[1] = Math.Min(pixel[1], alpha);
                            pixel[2] = Math.Min(pixel[2], alpha);
                            pixel[3] = alpha;
                        }
                    }
                }
            }
            if (opaque)
            {
                for (int y = 0; y < height; y++)
                {
                    byte* row = resized + y * targetPitch;
                    for (int x = 0; x < width; x++) row[x * 4 + 3] = 255;
                }
            }
            GC.KeepAlive(source);
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
        finally { ffmpeg.sws_freeContext(scale); }
    }

    internal static async Task EncodeAsync(SKBitmap source, string path, string format, CancellationToken ct)
    {
        using var image = SKImage.FromBitmap(source);
        using var output = new FileStream(path, FileMode.Truncate, FileAccess.ReadWrite, FileShare.None);
        switch (format)
        {
            case "jpg" or "jpeg" or "png" or "webp":
                SKEncodedImageFormat kind = format switch
                {
                    "png" => SKEncodedImageFormat.Png,
                    "webp" => SKEncodedImageFormat.Webp,
                    _ => SKEncodedImageFormat.Jpeg
                };
                using (var encoded = image.Encode(kind, kind == SKEncodedImageFormat.Jpeg ? 90 : 100))
                {
                    if (encoded == null || encoded.Size == 0) throw EncodeError(format);
                    ct.ThrowIfCancellationRequested();
                    encoded.SaveTo(output);
                }
                break;
            case "dds":
                WriteDds(image, output, ct);
                break;
            case "heic" or "heif":
                await WriteHeicAsync(image, output, ct).ConfigureAwait(false);
                return;
            case "tiff" or "tif" or "jxl" or "bmp" or "gif":
                EncodeNative(image, output, format, ct);
                break;
            default:
                throw new NotSupportedException(EncodeError(format).Message);
        }
        if (output.Length == 0) throw EncodeError(format);
    }

    private static unsafe void EncodeNative(SKImage image, Stream output, string format, CancellationToken ct)
    {
        if (!FFmpegNative.TryLoad(out var error)) throw error!;
        string name = format switch { "jxl" => "libjxl", "tif" => "tiff", _ => format };
        AVCodec* encoder = ffmpeg.avcodec_find_encoder_by_name(name);
        if (encoder == null) throw EncodeError(format);
        AVCodecContext* context = ffmpeg.avcodec_alloc_context3(encoder);
        AVFrame* frame = ffmpeg.av_frame_alloc();
        AVPacket* packet = ffmpeg.av_packet_alloc();
        try
        {
            if (context == null || frame == null || packet == null) throw new OutOfMemoryException();
            context->width = image.Width;
            context->height = image.Height;
            context->time_base = new AVRational { num = 1, den = 1 };
            context->thread_count = 2;
            context->pix_fmt = format switch
            {
                "bmp" => AVPixelFormat.AV_PIX_FMT_BGRA,
                "gif" => AVPixelFormat.AV_PIX_FMT_RGB8,
                _ => AVPixelFormat.AV_PIX_FMT_RGBA
            };
            FfmpegFile.Check(ffmpeg.avcodec_open2(context, encoder, null), "image encoder");
            frame->width = image.Width;
            frame->height = image.Height;
            frame->format = (int)context->pix_fmt;
            frame->pts = 0;
            FfmpegFile.Check(ffmpeg.av_frame_get_buffer(frame, 32), "image buffer");
            if (format == "gif")
                WriteGifPaletteIndices(image, frame, ct);
            else
            {
                var info = new SKImageInfo(image.Width, image.Height,
                    format == "bmp" ? SKColorType.Bgra8888 : SKColorType.Rgba8888, SKAlphaType.Unpremul);
                if (!image.ReadPixels(info, (nint)frame->data[0], frame->linesize[0])) throw EncodeError(format);
            }
            ct.ThrowIfCancellationRequested();
            FfmpegFile.Check(ffmpeg.avcodec_send_frame(context, frame), "image encode");
            for (int pass = 0; pass < 2; pass++)
            {
                if (pass == 1) FfmpegFile.Check(ffmpeg.avcodec_send_frame(context, null), "image flush");
                while (FfmpegFile.Received(ffmpeg.avcodec_receive_packet(context, packet), "image output"))
                {
                    ct.ThrowIfCancellationRequested();
                    output.Write(new ReadOnlySpan<byte>(packet->data, packet->size));
                    ffmpeg.av_packet_unref(packet);
                }
            }
            if (format == "gif" && output.Position > 0) output.WriteByte(0x3b);
        }
        finally
        {
            ffmpeg.av_packet_free(&packet);
            ffmpeg.av_frame_free(&frame);
            ffmpeg.avcodec_free_context(&context);
        }
    }

    private static unsafe void WriteGifPaletteIndices(SKImage image, AVFrame* frame, CancellationToken ct)
    {
        // FFmpeg RGB8 的固定调色板为高位 R3、G3、低位 B2。按行转换，避免再分配整张图。
        using var row = new SKBitmap(image.Width, 1, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        for (int y = 0; y < image.Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            if (!image.ReadPixels(row.Info, row.GetPixels(), row.RowBytes, 0, y)) throw EncodeError("gif");
            var src = row.GetPixelSpan();
            byte* dst = frame->data[0] + y * frame->linesize[0];
            for (int x = 0; x < image.Width; x++)
            {
                int p = x * 4;
                dst[x] = (byte)((src[p] & 0xe0) | ((src[p + 1] >> 3) & 0x1c) | (src[p + 2] >> 6));
            }
        }
    }

    private static void WriteDds(SKImage image, Stream output, CancellationToken ct)
    {
        // DDS_HEADER，单级纹理，未压缩的 BGRA8，行间没有额外填充。
        using var writer = new BinaryWriter(output, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Write("DDS "u8);
        writer.Write(124);
        writer.Write(0x100f);
        writer.Write(image.Height);
        writer.Write(image.Width);
        writer.Write(image.Width * 4);
        for (int i = 0; i < 13; i++) writer.Write(0);
        writer.Write(32);
        writer.Write(0x41);
        writer.Write(0);
        writer.Write(32);
        writer.Write(0x00ff0000);
        writer.Write(0x0000ff00);
        writer.Write(0x000000ff);
        writer.Write(0xff000000u);
        writer.Write(0x1000);
        for (int i = 0; i < 4; i++) writer.Write(0);
        using var row = new SKBitmap(image.Width, 1, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        for (int y = 0; y < image.Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            if (!image.ReadPixels(row.Info, row.GetPixels(), row.RowBytes, 0, y)) throw EncodeError("dds");
            output.Write(row.GetPixelSpan());
        }
    }

    private static async Task WriteHeicAsync(SKImage image, FileStream output, CancellationToken ct)
    {
#if WINDOWS
        try
        {
            using var stream = output.AsRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.HeifEncoderId, stream).AsTask(ct).ConfigureAwait(false);
            using var pixels = new SKBitmap(image.Width, image.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            if (!image.ReadPixels(pixels.Info, pixels.GetPixels(), pixels.RowBytes)) throw EncodeError("heic");
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)image.Width, (uint)image.Height,
                96, 96, pixels.Bytes);
            await encoder.FlushAsync().AsTask(ct).ConfigureAwait(false);
            if (stream.Size == 0) throw EncodeError("heic");
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or NotImplementedException)
        {
            throw new NotSupportedException(LocalizationRegistry.Get("ImageConvert.Msg_HeicUnavailable"), ex);
        }
#else
        await Task.CompletedTask;
        throw new NotSupportedException(LocalizationRegistry.Get("ImageConvert.Msg_HeicUnavailable"));
#endif
    }
}
