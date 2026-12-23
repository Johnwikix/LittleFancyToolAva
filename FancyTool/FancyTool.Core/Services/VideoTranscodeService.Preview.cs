using System.Diagnostics;
using System.Runtime.InteropServices;
using FancyToolAva.Models;
using FFmpeg.AutoGen;

namespace FancyToolAva.Services;

public sealed unsafe partial class VideoTranscodeService
{
    private sealed record PreviewReadState(CancellationToken Token, long Deadline);

    private static readonly AVIOInterruptCB_callback PreviewInterrupt = static opaque =>
    {
        var state = (PreviewReadState)GCHandle.FromIntPtr((nint)opaque).Target!;
        return state.Token.IsCancellationRequested || Stopwatch.GetTimestamp() >= state.Deadline ? 1 : 0;
    };

    /// <inheritdoc />
    public Task<VideoPreviewFrame?> GetPreviewAsync(string inputPath, double positionSeconds, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(positionSeconds);
        if (!double.IsFinite(positionSeconds)) throw new ArgumentOutOfRangeException(nameof(positionSeconds));
        return Task.Run(() => ReadPreview(inputPath, positionSeconds, ct), ct);
    }

    private static VideoPreviewFrame? ReadPreview(string inputPath, double position, CancellationToken ct)
    {
        if (!FFmpegNative.TryLoad(out var error)) throw new InvalidOperationException("FFmpeg unavailable", error);
        AVFormatContext* input = ffmpeg.avformat_alloc_context();
        AVCodecContext* decoder = null;
        AVPacket* packet = ffmpeg.av_packet_alloc();
        AVFrame* frame = ffmpeg.av_frame_alloc();
        AVFrame* lastFrame = ffmpeg.av_frame_alloc();
        AVDictionary* options = null;
        var handle = GCHandle.Alloc(new PreviewReadState(ct, Stopwatch.GetTimestamp() + 10 * Stopwatch.Frequency));
        using var converter = new PreviewConverter();
        try
        {
            if (input == null || packet == null || frame == null || lastFrame == null) throw new OutOfMemoryException();
            input->interrupt_callback = new AVIOInterruptCB { callback = PreviewInterrupt, opaque = (void*)GCHandle.ToIntPtr(handle) };
            ffmpeg.av_dict_set(&options, "protocol_whitelist", "file", 0);
            int ret = ffmpeg.avformat_open_input(&input, inputPath, null, &options);
            ct.ThrowIfCancellationRequested();
            if (ret < 0) throw FFmpegNative.CreateException(ret, "Cannot open preview source");
            ret = ffmpeg.avformat_find_stream_info(input, null);
            ct.ThrowIfCancellationRequested();
            if (ret < 0) throw FFmpegNative.CreateException(ret, "Cannot read preview source");
            int index = ffmpeg.av_find_best_stream(input, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, null, 0);
            if (index < 0) return null;
            AVStream* stream = input->streams[index];
            decoder = OpenDecoder(stream);
            decoder->pkt_timebase = stream->time_base;
            double origin = GetTimelineOrigin(input, stream);
            double fps = ffmpeg.av_q2d(stream->avg_frame_rate);
            double step = 1 / (fps > 0 ? fps : 30);
            double lastPosition = 0;
            double fallbackPosition = origin;
            if (position > 0)
            {
                double seekPosition = Math.Max(0, position - 1);
                long target = (long)Math.Round((origin + seekPosition) / ffmpeg.av_q2d(stream->time_base));
                ret = ffmpeg.av_seek_frame(input, index, target, ffmpeg.AVSEEK_FLAG_BACKWARD);
                if (ret >= 0) fallbackPosition = origin + seekPosition;
            }

            bool flushing = false;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                ret = ffmpeg.avcodec_receive_frame(decoder, frame);
                if (ret >= 0)
                {
                    long pts = frame->best_effort_timestamp;
                    double seconds = pts == ffmpeg.AV_NOPTS_VALUE ? fallbackPosition : pts * ffmpeg.av_q2d(stream->time_base);
                    fallbackPosition = seconds + step;
                    lastPosition = Math.Max(0, seconds - origin);
                    if (lastPosition + 0.000001 >= position)
                        return converter.Convert(frame, lastPosition);
                    ffmpeg.av_frame_unref(lastFrame);
                    ffmpeg.av_frame_ref(lastFrame, frame);
                    ffmpeg.av_frame_unref(frame);
                    continue;
                }
                if (ret == ffmpeg.AVERROR_EOF || flushing) break;
                if (ret != ErrEagain) throw FFmpegNative.CreateException(ret, "Preview decode failed");
                do
                {
                    ret = ffmpeg.av_read_frame(input, packet);
                    ct.ThrowIfCancellationRequested();
                    if (ret < 0) break;
                    if (packet->stream_index == index) break;
                    ffmpeg.av_packet_unref(packet);
                } while (true);
                if (ret < 0)
                {
                    CheckReadError(ret, inputPath);
                    ffmpeg.avcodec_send_packet(decoder, null);
                    flushing = true;
                }
                else
                {
                    ret = ffmpeg.avcodec_send_packet(decoder, packet);
                    ffmpeg.av_packet_unref(packet);
                    if (ret < 0) throw FFmpegNative.CreateException(ret, "Preview decode failed");
                }
            }
            return lastFrame->width > 0 ? converter.Convert(lastFrame, lastPosition) : null;
        }
        finally
        {
            ffmpeg.av_dict_free(&options);
            ffmpeg.av_frame_free(&lastFrame);
            ffmpeg.av_frame_free(&frame);
            ffmpeg.av_packet_free(&packet);
            if (decoder != null) ffmpeg.avcodec_free_context(&decoder);
            if (input != null) ffmpeg.avformat_close_input(&input);
            handle.Free();
        }
    }

    private static double GetTimelineOrigin(AVFormatContext* input, AVStream* video)
        => input->start_time != ffmpeg.AV_NOPTS_VALUE ? input->start_time / (double)ffmpeg.AV_TIME_BASE
            : video->start_time != ffmpeg.AV_NOPTS_VALUE ? video->start_time * ffmpeg.av_q2d(video->time_base) : 0;

    /// <summary>Reuses scaling and pixel buffers while delivering at most sixty live previews per second.</summary>
    private sealed class PreviewConverter : IDisposable
    {
        private SwsContext* _scale;
        private AVFrame* _scaleFrame;
        private bool _scaleReusable;
        private CudaVideoContext? _cudaPreview;
        private CudaVideoContext.CudaBuffer? _cudaPreviewPixels;
        private CudaColorLut? _cudaPreviewLut;
        private VideoColor _cudaPreviewColor;
        private long _lastReport;
        private byte[]? _pixels;
        private AVFrame* _lastFrame;
        private double _lastPosition;
        private bool _pendingFinal;
        private AVFilterGraph* _hdrGraph;
        private AVFilterContext* _hdrSource;
        private AVFilterContext* _hdrSink;
        private AVFrame* _hdrFrame;
        private (int Width, int Height, int Format, VideoColor Color) _hdrInput;

        public void Report(AVFrame* frame, double position, IProgress<VideoPreviewFrame>? preview)
        {
            if (preview == null || preview is IVideoPreviewSink { WantsFrame: false }) return;
            _lastFrame = _lastFrame == null ? ffmpeg.av_frame_alloc() : _lastFrame;
            if (_lastFrame == null) return;
            ffmpeg.av_frame_unref(_lastFrame);
            if (ffmpeg.av_frame_ref(_lastFrame, frame) < 0) return;
            _lastPosition = position;
            _pendingFinal = true;
            long now = Stopwatch.GetTimestamp();
            if (_lastReport != 0 && now - _lastReport < Stopwatch.Frequency / 60) return;
            _lastReport = now;
            // Preview failures must not abort a successful conversion.
            Publish(frame, position, preview);
        }

        public void Flush(IProgress<VideoPreviewFrame>? preview)
        {
            if (_pendingFinal && _lastFrame != null && preview != null && preview is not IVideoPreviewSink { WantsFrame: false })
                Publish(_lastFrame, _lastPosition, preview);
        }

        private void Publish(AVFrame* frame, double position, IProgress<VideoPreviewFrame> preview)
        {
            try
            {
                if (preview is IVideoPreviewSink sink)
                {
                    var converted = Convert(frame, position, reusable: true);
                    sink.Publish(converted.Pixels, converted.Width, converted.Height, position);
                }
                else preview.Report(Convert(frame, position));
                _pendingFinal = false;
            }
            catch { /* Preview failures never abort encoding. */ }
        }

        public VideoPreviewFrame Convert(AVFrame* frame, double position, bool reusable = false)
        {
            if (frame->format == (int)AVPixelFormat.AV_PIX_FMT_CUDA) return ConvertCuda(frame, position, reusable);
            if (ReadColor(frame).IsHdr) frame = ToneMapPreview(frame);
            var (width, height) = PreviewSize(frame);
            int length = checked(width * height * 4);
            byte[] pixels = reusable ? _pixels?.Length == length ? _pixels : _pixels = new byte[length] : new byte[length];
            int rowBytes = width * 4;
            // HDR 色调映射或已对齐的 BGRA 帧无需再次经过 sws_scale。
            if (frame->format == (int)AVPixelFormat.AV_PIX_FMT_BGRA && frame->width == width && frame->height == height && frame->linesize[0] >= rowBytes)
            {
                fixed (byte* data = pixels) CopyBgraRows(frame->data[0], frame->linesize[0], data, rowBytes, height);
                return new VideoPreviewFrame(pixels, width, height, position);
            }
            if (_scale == null || _scaleReusable != reusable)
            {
                if (_scale != null) ffmpeg.sws_freeContext(_scale);
                _scale = ffmpeg.sws_alloc_context();
                if (_scale == null) throw new OutOfMemoryException();
                // 实时预览优先速度（多线程 + 最近邻下采样），避免默认单线程缩放拖慢转码。
                _scale->flags = (uint)(reusable ? SwsFlags.SWS_POINT : SwsFlags.SWS_FAST_BILINEAR);
                _scale->threads = 0;
                _scaleReusable = reusable;
            }
            if (_scaleFrame == null || _scaleFrame->width != width || _scaleFrame->height != height)
            {
                var old = _scaleFrame;
                ffmpeg.av_frame_free(&old);
                _scaleFrame = ffmpeg.av_frame_alloc();
                if (_scaleFrame == null) throw new OutOfMemoryException();
                _scaleFrame->format = (int)AVPixelFormat.AV_PIX_FMT_BGRA;
                _scaleFrame->width = width;
                _scaleFrame->height = height;
                int alloc = ffmpeg.av_frame_get_buffer(_scaleFrame, 32);
                if (alloc < 0) throw FFmpegNative.CreateException(alloc, "Cannot allocate preview frame");
            }
            int ret = ffmpeg.sws_scale_frame(_scale, _scaleFrame, frame);
            if (ret < 0) throw FFmpegNative.CreateException(ret, "Cannot scale preview frame");
            fixed (byte* data = pixels) CopyBgraRows(_scaleFrame->data[0], _scaleFrame->linesize[0], data, rowBytes, height);
            return new VideoPreviewFrame(pixels, width, height, position);
        }

        private static void CopyBgraRows(byte* source, int sourceStride, byte* destination, int rowBytes, int height)
        {
            if (sourceStride == rowBytes)
                Buffer.MemoryCopy(source, destination, checked((long)rowBytes * height), checked((long)rowBytes * height));
            else
                for (int y = 0; y < height; y++)
                    Buffer.MemoryCopy(source + (long)y * sourceStride, destination + (long)y * rowBytes, rowBytes, rowBytes);
        }

        private VideoPreviewFrame ConvertCuda(AVFrame* frame, double position, bool reusable)
        {
            var (width, height) = PreviewSize(frame);
            var context = (AVHWFramesContext*)frame->hw_frames_ctx->data;
            if (context->sw_format is not (AVPixelFormat.AV_PIX_FMT_NV12 or AVPixelFormat.AV_PIX_FMT_BGRA or AVPixelFormat.AV_PIX_FMT_P010LE))
                throw new NotSupportedException("CUDA preview format");
            _cudaPreview ??= new CudaVideoContext(0);
            if (_cudaPreviewPixels == null || _cudaPreviewPixels.Frame.Width != width || _cudaPreviewPixels.Frame.Height != height)
            {
                _cudaPreviewPixels?.Dispose();
                _cudaPreviewPixels = _cudaPreview.Allocate(width, height);
            }
            int length = checked(width * height * 4);
            byte[] pixels = reusable ? _pixels?.Length == length ? _pixels : _pixels = new byte[length] : new byte[length];
            var device = (CudaDeviceHeader*)context->device_ctx->hwctx;
            _cudaPreview.WaitDecoder(device->Stream);
            var color = ReadColor(frame);
            if (color.IsHdr || context->sw_format == AVPixelFormat.AV_PIX_FMT_P010LE)
            {
                if (_cudaPreviewLut == null || color != _cudaPreviewColor)
                {
                    _cudaPreviewLut?.Dispose();
                    _cudaPreviewLut = new(_cudaPreview, color, VideoColor.SdrRgb);
                    _cudaPreviewColor = color;
                }
                _cudaPreview.HdrPreview((nint)frame->data[0], (nint)frame->data[1], frame->linesize[0], frame->linesize[1],
                    frame->width, frame->height, CudaPixelKind(frame), CudaMatrix(color), color.Range == AVColorRange.AVCOL_RANGE_JPEG,
                    _cudaPreviewLut.Get(frame), CudaColorLut.Size, _cudaPreviewPixels.Frame, pixels);
            }
            else _cudaPreview.Preview((nint)frame->data[0], (nint)frame->data[1], frame->linesize[0], frame->linesize[1],
                frame->width, frame->height, _cudaPreviewPixels.Frame, context->sw_format == AVPixelFormat.AV_PIX_FMT_NV12,
                color.Matrix == AVColorSpace.AVCOL_SPC_BT709, color.Range == AVColorRange.AVCOL_RANGE_JPEG, pixels);
            return new VideoPreviewFrame(pixels, width, height, position);
        }

        private static (int Width, int Height) PreviewSize(AVFrame* frame)
        {
            double aspect = frame->sample_aspect_ratio.num > 0 && frame->sample_aspect_ratio.den > 0
                ? ffmpeg.av_q2d(frame->sample_aspect_ratio) : 1;
            double displayWidth = frame->width * aspect;
            double ratio = Math.Min(1, Math.Min(640 / displayWidth, 360.0 / frame->height));
            int width = Math.Max(1, (int)Math.Round(displayWidth * ratio));
            int height = Math.Max(1, (int)Math.Round(frame->height * ratio));
            return (width, height);
        }

        public void Dispose()
        {
            ReleaseHdrPreview();
            var frame = _lastFrame;
            ffmpeg.av_frame_free(&frame);
            _lastFrame = null;
            _pixels = null;
            if (_scale != null) ffmpeg.sws_freeContext(_scale);
            _scale = null;
            var scaleFrame = _scaleFrame;
            ffmpeg.av_frame_free(&scaleFrame);
            _scaleFrame = null;
            var pixels = _cudaPreviewPixels;
            var cuda = _cudaPreview;
            _cudaPreviewPixels = null;
            _cudaPreview = null;
            var lut = _cudaPreviewLut;
            _cudaPreviewLut = null;
            try { lut?.Dispose(); }
            finally
            {
                try { pixels?.Dispose(); }
                finally { cuda?.Dispose(); }
            }
        }

        private AVFrame* ToneMapPreview(AVFrame* frame)
        {
            var color = ReadColor(frame);
            var input = (frame->width, frame->height, frame->format, color);
            if (_hdrGraph == null || input != _hdrInput)
            {
                ReleaseHdrPreview();
                _hdrGraph = ffmpeg.avfilter_graph_alloc();
                _hdrFrame = ffmpeg.av_frame_alloc();
                if (_hdrGraph == null || _hdrFrame == null) throw new OutOfMemoryException();
                var decoder = new AVCodecContext
                {
                    width = frame->width, height = frame->height, pix_fmt = (AVPixelFormat)frame->format,
                    sample_aspect_ratio = frame->sample_aspect_ratio,
                    color_primaries = frame->color_primaries, color_trc = frame->color_trc,
                    colorspace = frame->colorspace, color_range = frame->color_range
                };
                var stream = new AVStream { time_base = new AVRational { num = 1, den = 90000 } };
                _hdrSource = CreateBufferSource(_hdrGraph, &decoder, &stream);
                _hdrSink = CreateBufferSink(_hdrGraph);
                AVBufferRef* unused = null;
                var (width, height) = PreviewSize(frame);
                if (!BindGraphAndConfigure(_hdrGraph, _hdrSource, _hdrSink,
                    $"scale={width}:{height}:flags=fast_bilinear,setsar=1," + BuildColorFilters(color, VideoColor.SdrRgb) + ",format=bgra", false, "", &unused))
                    throw new InvalidOperationException("Cannot tone-map HDR preview");
                _hdrInput = input;
            }
            ffmpeg.av_frame_unref(_hdrFrame);
            int ret = ffmpeg.av_buffersrc_add_frame_flags(_hdrSource, frame, (int)AvBuffersrcFlag.AV_BUFFERSRC_FLAG_KEEP_REF);
            if (ret < 0) throw FFmpegNative.CreateException(ret, "Cannot submit HDR preview");
            ret = ffmpeg.av_buffersink_get_frame(_hdrSink, _hdrFrame);
            if (ret < 0) throw FFmpegNative.CreateException(ret, "Cannot read HDR preview");
            return _hdrFrame;
        }

        private void ReleaseHdrPreview()
        {
            var frame = _hdrFrame;
            ffmpeg.av_frame_free(&frame);
            _hdrFrame = null;
            var graph = _hdrGraph;
            ffmpeg.avfilter_graph_free(&graph);
            _hdrGraph = null;
            _hdrSource = _hdrSink = null;
        }
    }
}
