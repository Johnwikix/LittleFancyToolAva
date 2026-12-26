using FancyToolAva.Utils;
using System.Text;
using FFmpeg.AutoGen;
using FancyToolAva.Models;
using Microsoft.Extensions.Logging;

namespace FancyToolAva.Services;

/// <summary>
/// 进程内视频转码（参考 music_player FFmpegAudioConverter 的直调 DLL 管线）：
/// avformat 解复用 → avcodec 解码 → avfilter 滤镜图（crop/去隔行/降噪/缩放/fps/像素格式，
/// GIF 走 palettegen/paletteuse 复杂图）→ avcodec 编码（软编 libx264/x265/aom/svtav1/vpx，
/// 硬编 nvenc/qsv/amf/vaapi）→ avformat 封装。音频经 swresample 重采样（可选增益）后编码。
/// 无 ffmpeg.exe 子进程，无外部 ffprobe；滤镜串与旧 CLI 参数一一对应。
/// </summary>
public sealed unsafe partial class VideoTranscodeService : IVideoTranscodeService
{
    private readonly ILogger<VideoTranscodeService> _logger;
    private readonly IVideoSuperResolutionService? _superResolution;
    private readonly IVideoInterpolationService? _interpolation;

    private const int ProbeTimeoutSec = 15;
    private static readonly int[] OpusRates = [8000, 12000, 16000, 24000, 48000];
    // AVERROR(EAGAIN)：EAGAIN 在 Windows(FFmpeg 兼容层) 与 POSIX 均为 11，AutoGen 未导出常量
    private const int ErrEagain = -11;

    public VideoTranscodeService(ILogger<VideoTranscodeService> logger, IVideoSuperResolutionService? superResolution = null,
        IVideoInterpolationService? interpolation = null)
    {
        _logger = logger;
        _superResolution = superResolution;
        _interpolation = interpolation;
    }

    // ══════════════════════════════ 探测 ══════════════════════════════

    private sealed record SourceInfo(VideoProbeInfo Probe, string? PixFmt);

    public Task<VideoProbeInfo?> ProbeAsync(string inputPath, CancellationToken ct = default)
    {
        return Task.Run<VideoProbeInfo?>(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(inputPath)) throw new FileNotFoundException(inputPath);
            if (!FFmpegNative.TryLoad(out Exception? loadError))
                throw new InvalidOperationException(LocalizationRegistry.Get("VideoTranscode.Msg_FfmpegLoadFailed", loadError!.Message));
            return ProbeInternal(inputPath, ct).Probe;
        }, ct);
    }

    /// <summary>打开容器读取流信息：时长/分辨率/帧率/编解码器/码率/容器 + 源像素格式。</summary>
    private static SourceInfo ProbeInternal(string input, CancellationToken ct)
    {
        using var file = new FfmpegInput(input, ct, ProbeTimeoutSec, 5 * 1024 * 1024, 5);
        AVFormatContext* fmt = file.Context;
        long durationMs = fmt->duration > 0 ? (long)(fmt->duration * 1000.0 / ffmpeg.AV_TIME_BASE) : 0;
        long bitRate = fmt->bit_rate > 0 ? fmt->bit_rate : 0;
        string container = PtrToString(fmt->iformat->name).Split(',')[0];

        int width = 0, height = 0;
        double fps = 0;
        string vCodec = "", aCodec = "";
        string? pixFmt = null;
        bool hasVideo = false, hasAudio = false;
        long? frameCount = null;
        string colorPrimaries = "", colorTransfer = "", colorSpace = "", colorRange = "";
        int bitDepth = 0;

        for (uint i = 0; i < fmt->nb_streams; i++)
        {
            AVStream* s = fmt->streams[i];
            AVCodecParameters* par = s->codecpar;
            if (par->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO && !hasVideo)
            {
                hasVideo = true;
                vCodec = ffmpeg.avcodec_get_name(par->codec_id);
                width = par->width;
                height = par->height;
                frameCount = s->nb_frames > 0 ? s->nb_frames : null;
                colorPrimaries = ffmpeg.av_color_primaries_name(par->color_primaries) ?? "";
                colorTransfer = ffmpeg.av_color_transfer_name(par->color_trc) ?? "";
                colorSpace = ffmpeg.av_color_space_name(par->color_space) ?? "";
                colorRange = ffmpeg.av_color_range_name(par->color_range) ?? "";
                AVRational fr = s->avg_frame_rate;
                if (fr.num <= 0 || fr.den <= 0) fr = s->r_frame_rate;
                if (fr.num > 0 && fr.den > 0) fps = ffmpeg.av_q2d(fr);
                if (par->format >= 0)
                {
                    string? n = ffmpeg.av_get_pix_fmt_name((AVPixelFormat)par->format);
                    if (!string.IsNullOrEmpty(n)) pixFmt = n;
                    var descriptor = ffmpeg.av_pix_fmt_desc_get((AVPixelFormat)par->format);
                    if (descriptor != null) bitDepth = descriptor->comp[0].depth;
                }
            }
            else if (par->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO && !hasAudio)
            {
                hasAudio = true;
                aCodec = ffmpeg.avcodec_get_name(par->codec_id);
            }
        }

        var probe = new VideoProbeInfo(input, durationMs, width, height, fps, vCodec, aCodec, container, bitRate, hasAudio, hasVideo)
        {
            PixelFormat = pixFmt ?? "", BitDepth = bitDepth, ColorPrimaries = colorPrimaries,
            ColorTransfer = colorTransfer, ColorSpace = colorSpace, ColorRange = colorRange, FrameCount = frameCount
        };
        return new SourceInfo(probe, pixFmt);
    }

    internal static string PtrToString(byte* p)
    {
        if (p == null) return "";
        int len = 0;
        while (p[len] != 0) len++;
        return len == 0 ? "" : Encoding.ASCII.GetString(p, len);
    }

    // ══════════════════════════════ 转码入口 ══════════════════════════════

    /// <inheritdoc />
    public Task TranscodeAsync(string inputPath, string outputPath, VideoTranscodeOptions options,
        IProgress<double>? progress = null, CancellationToken ct = default, IProgress<VideoPreviewFrame>? preview = null,
        IProgress<VideoEncodingProgress>? statistics = null)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(inputPath)) throw new FileNotFoundException(inputPath);
            if (!FFmpegNative.TryLoad(out Exception? loadError))
                throw new InvalidOperationException(LocalizationRegistry.Get("VideoTranscode.Msg_FfmpegLoadFailed", loadError!.Message));
            ct.ThrowIfCancellationRequested();

            AtomicOutputFile.EnsureDifferentPaths(inputPath, outputPath);
            var src = ProbeInternal(inputPath, ct);
            long durationMs = src.Probe.DurationMs;
            ValidateTrim(options, durationMs);
            ValidateInterpolation(options, src.Probe);
            using var upscaler = options.SuperResolutionEnabled
                ? (_superResolution ?? throw new InvalidOperationException(LocalizationRegistry.Get("Common.Msg_FfmpegFailed", "IVideoSuperResolutionService")))
                    .CreateSessionAsync(options, ct).GetAwaiter().GetResult() : null;

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
            using var output = new AtomicOutputFile(outputPath);
            string tmpPath = output.TemporaryPath;

            bool videoCopy = options.VideoCodec == VideoCodec.Copy && options.Container != VideoContainer.Gif;
            string encoderName = videoCopy ? "(stream copy)" : MapVideoEncoderName(options);
            bool twoPass = options.TwoPassEnabled
                && options.RateControl == RateControlMode.Bitrate
                && options.Container != VideoContainer.Gif
                && options.HardwareBackend == HardwareBackend.Software
                && !videoCopy
                && encoderName is "libx264" or "libx265";

            if (twoPass)
            {
                using var files = new TwoPassFiles();
                string passLog = files.Stats;
                string pass1Out = files.Output;
                _logger.LogInformation("FFmpeg in-process 2-pass pass1: {Input} encoder={Enc}", inputPath, encoderName);
                ConvertOnce(inputPath, pass1Out, options, src.PixFmt, src.Probe.Fps, pass: 1, passLogFile: passLog,
                    durationMs, new ScaledProgress(progress, 0, 0.5), ct, preview, upscaler, statistics);
                _logger.LogInformation("FFmpeg in-process 2-pass pass2: {Input} -> {Output}", inputPath, outputPath);
                ConvertOnce(inputPath, tmpPath, options, src.PixFmt, src.Probe.Fps, pass: 2, passLogFile: passLog,
                    durationMs, new ScaledProgress(progress, 0.5, 0.5), ct, preview, upscaler, statistics);
            }
            else
            {
                _logger.LogInformation("FFmpeg in-process transcode: {Input} -> {Output} encoder={Enc} muxer={Fmt}",
                    inputPath, outputPath, encoderName, GetMuxerName(options.Container));
                try
                {
                    ConvertOnce(inputPath, tmpPath, options, src.PixFmt, src.Probe.Fps, pass: 0, passLogFile: null,
                        durationMs, progress, ct, preview, upscaler, statistics);
                }
                catch (CudaDecoderFallbackException)
                {
                    // 部分编解码配置直到首帧才发现不受 NVDEC 支持。完整重启避免硬件/软件帧声明不一致，音频也从头重放。
                    ct.ThrowIfCancellationRequested();
                    _logger.LogInformation("NVDEC format negotiation selected software; restarting with software decoding");
                    ConvertOnce(inputPath, tmpPath, options, src.PixFmt, src.Probe.Fps, pass: 0, passLogFile: null,
                        durationMs, progress, ct, preview, upscaler, statistics, disableNvdec: true);
                }
            }

            output.Commit(ct, options.OverwriteOutput);
            progress?.Report(1.0);
            _logger.LogInformation("Transcode done: {Input} -> {Output}", inputPath, outputPath);
        }, ct);
    }

    /// <summary>单次完整管线执行（两通编码时 pass=1/2，pass=0 表示单通）。</summary>
    private void ConvertOnce(string inputPath, string outputPath, VideoTranscodeOptions o, string? sourcePixFmt,
        double sourceFps, int pass, string? passLogFile, long durationMs, IProgress<double>? progress, CancellationToken ct,
        IProgress<VideoPreviewFrame>? preview, IVideoFrameUpscaler? upscaler, IProgress<VideoEncodingProgress>? statistics, bool disableNvdec = false)
    {
        ct.ThrowIfCancellationRequested();

        // ── 0. 流复制（stream copy）模式：不解码不重编码，packet 直通 ──
        // 冲突组合在入口整体拒绝，防止 UI 之外的调用绕过互斥约定（trim 除外：按关键帧近似裁剪）。
        bool videoCopy = o.VideoCodec == VideoCodec.Copy && o.Container != VideoContainer.Gif;
        if (videoCopy && (o.SuperResolutionEnabled || o.InterpolationMode != VideoInterpolationMode.None
            || o.ScaleMode != ScaleMode.None || o.CropEnabled || o.FpsMode != FpsMode.SameAsSource
            || o.Deinterlace != DeinterlaceMode.None || o.Denoise != DenoiseMode.None
            || o.HdrOutput != VideoHdrOutput.SameAsSource || o.TwoPassEnabled
            || o.HardwareBackend != HardwareBackend.Software))
            throw new InvalidOperationException(LocalizationRegistry.Get("VideoTranscode.Msg_CopyConflictingOptions"));
        bool audioCopy = o.AudioCodec == AudioCodec.Copy && o.Container != VideoContainer.Gif;
        if (audioCopy && o.AudioGainDb != 0)
            throw new InvalidOperationException(LocalizationRegistry.Get("VideoTranscode.Msg_CopyConflictingOptions"));

        using var input = new FfmpegInput(inputPath, ct);
        AVFormatContext* inFmt = input.Context;
        AVCodecContext* vDec = null;
        AVCodecContext* aDec = null;
        AVFormatContext* ofmt = null;
        AVCodecContext* vEnc = null;
        AVCodecContext* aEnc = null;
        AVFilterGraph* graph = null;
        AVFilterContext* srcCtx = null;
        AVFilterContext* sinkCtx = null;
        AVBufferRef* hwDevice = null;
        AVBufferRef* hwFrames = null;
        SwrContext* swr = null;
        AVPacket* pkt = ffmpeg.av_packet_alloc();
        AVPacket* encPkt = ffmpeg.av_packet_alloc();
        AVFrame* decFrame = ffmpeg.av_frame_alloc();
        AVFrame* filtFrame = ffmpeg.av_frame_alloc();
        AVFrame* swrFrame = ffmpeg.av_frame_alloc();
        AudioFrameFeeder? audioFeeder = null;
        AVStream* vOutStream = null;
        AVStream* aOutStream = null;
        bool outputOpened = false;
        using var previewConverter = new PreviewConverter();
        VideoSrPipeline? srPipeline = null;
        VideoInterpolationPipeline? interpolationPipeline = null;
        bool upscaleFirst = false;
        QueuedVideoPipeline? queued = null;
        CudaVideoPlan? cudaPlan = null;
        CudaVideoContext? decodeCuda = null;
        bool conversionFailed = false;
        VideoPipelineMetrics? metrics = null;

        try
        {
            if (pkt == null || encPkt == null || decFrame == null || filtFrame == null || swrFrame == null)
                throw new OutOfMemoryException();
            int ret;
            int vIdx = ffmpeg.av_find_best_stream(inFmt, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, null, 0);
            if (vIdx < 0) throw new InvalidOperationException(LocalizationRegistry.Get("VideoTranscode.Msg_NoVideoStream"));
            AVStream* vInStream = inFmt->streams[vIdx];

            bool wantAudio = o.Container != VideoContainer.Gif && o.AudioCodec != AudioCodec.None;
            int aIdx = wantAudio
                ? ffmpeg.av_find_best_stream(inFmt, AVMediaType.AVMEDIA_TYPE_AUDIO, -1, -1, null, 0)
                : -1;
            audioCopy &= aIdx >= 0; // 源里没有音频流时无从复制，等同丢弃

            if (!videoCopy)
            {
                if (!disableNvdec && o.HardwareBackend == HardwareBackend.Nvidia && CanDecodeCuda(vInStream))
                {
                    try
                    {
                        decodeCuda = new CudaVideoContext(0);
                        AVBufferRef* device = CreateCudaDevice(decodeCuda);
                        try { vDec = OpenDecoder(vInStream, device); }
                        finally { ffmpeg.av_buffer_unref(&device); }
                        _logger.LogInformation("Video decoder: NVDEC (CUDA primary device 0)");
                    }
                    catch (Exception error) when (error is not OperationCanceledException)
                    { _logger.LogWarning(error, "NVDEC initialization unavailable; using software decoder"); }
                }
                if (vDec == null) vDec = OpenDecoder(vInStream);
                vDec->pkt_timebase = vInStream->time_base;
            }
            if (aIdx >= 0 && !audioCopy) aDec = OpenAudioDecoderStream(inFmt->streams[aIdx]);

            // ── 2. 输出封装 ──
            ffmpeg.avformat_alloc_output_context2(&ofmt, null, GetMuxerName(o.Container), outputPath);
            if (ofmt == null) throw new InvalidOperationException(LocalizationRegistry.Get("Common.Msg_FfmpegFailed", $"avformat_alloc_output_context2/{o.Container}"));
            if (o.Container == VideoContainer.Gif)
                TrySetOpt(ofmt->priv_data, "loop", o.GifLoop <= 0 ? "0" : o.GifLoop.ToString());

            if (videoCopy)
            {
                // ── 3. 视频流直通：codec 参数从输入流整体拷贝，不查询编码器 ──
                vOutStream = ffmpeg.avformat_new_stream(ofmt, null);
                if (vOutStream == null) throw new OutOfMemoryException();
                EnsureCopyCodecSupported(ofmt, vInStream->codecpar->codec_id, o.Container);
                int copyRet = ffmpeg.avcodec_parameters_copy(vOutStream->codecpar, vInStream->codecpar);
                FfmpegFile.Check(copyRet, "avcodec_parameters_copy/video");
                vOutStream->codecpar->codec_tag = 0; // 输入容器的 tag 对目标 muxer 未必合法（如 mp4a 进 Matroska）
                vOutStream->time_base = vInStream->time_base;
            }
            else
            {
            // ── 3. 视频编码器查询 + 像素格式对齐（需先于滤镜图：format 滤镜与编码器能力必须一致）──
            var sourceColor = ReadColor(vDec);
            var outputColor = ResolveOutputColor(o, sourceColor);
            string encoderName = MapVideoEncoderName(o);
            AVCodec* vCodecPtr = ffmpeg.avcodec_find_encoder_by_name(encoderName);
            if (vCodecPtr == null)
                throw new InvalidOperationException(LocalizationRegistry.Get("VideoTranscode.Msg_EncoderUnavailable", encoderName));
            string? targetPixFmt = null;
            if (o.Container != VideoContainer.Gif && !IsVaapiBackend(o.HardwareBackend))
                targetPixFmt = AlignTargetPixFmt(vCodecPtr, o, sourcePixFmt, outputColor.IsHdr);
            else if (IsVaapiBackend(o.HardwareBackend) && outputColor.IsHdr) targetPixFmt = "p010le";

            // ── 3b. 视频滤镜图（缓冲源参数来自解码器上下文）──
            cudaPlan = CudaVideoPlan.TryCreate(vDec, vInStream, o, sourceFps, durationMs, upscaler, _interpolation, ct);
            if (cudaPlan != null)
            {
                _logger.LogInformation("Video frames: NVDEC → CUDA pixels/SR/RIFE → NVENC, GPU resident");
                vEnc = ffmpeg.avcodec_alloc_context3(vCodecPtr);
                if (vEnc == null) throw new OutOfMemoryException();
                var outputLink = new AVFilterLink { w = cudaPlan.Width, h = cudaPlan.Height,
                    format = (int)AVPixelFormat.AV_PIX_FMT_CUDA, sample_aspect_ratio = vDec->sample_aspect_ratio };
                ConfigureVideoEncoder(vEnc, o, pass, passLogFile, &outputLink, null, ofmt, sourceFps, null, outputColor.IsHdr);
                vEnc->hw_frames_ctx = ffmpeg.av_buffer_ref(cudaPlan.EncoderPool.Frames);
                if (vEnc->hw_frames_ctx == null) throw new OutOfMemoryException();
            }
            else
            {
                var filterDecoder = *vDec;
                if (vDec->hw_device_ctx != null) filterDecoder.pix_fmt = CudaDownloadFormat((AVPixelFormat)vInStream->codecpar->format);
                AVCodecContext* filterInput = &filterDecoder;
                graph = ffmpeg.avfilter_graph_alloc();
                if (graph == null) throw new OutOfMemoryException();
                upscaleFirst = upscaler != null && UpscaleBeforeInterpolation(o, vDec);
                if (upscaleFirst)
                {
                    srPipeline = new VideoSrPipeline(filterInput, vInStream, o, upscaler!);
                    var format = srPipeline.OutputFormat;
                    var decoded = ProcessedDecoder(format->w * o.SuperResolutionScale, format->h * o.SuperResolutionScale, format->sample_aspect_ratio);
                    var decodedStream = new AVStream { time_base = format->time_base, avg_frame_rate = vInStream->avg_frame_rate };
                    interpolationPipeline = new VideoInterpolationPipeline(&decoded, &decodedStream, o, sourceFps, durationMs, _interpolation, ct, true);
                }
                else if (o.InterpolationMode != VideoInterpolationMode.None)
                    interpolationPipeline = new VideoInterpolationPipeline(filterInput, vInStream, o, sourceFps, durationMs, _interpolation, ct);
                if (upscaler != null && !upscaleFirst)
                {
                    if (interpolationPipeline != null)
                    {
                        var decoded = ProcessedDecoder(interpolationPipeline.Width, interpolationPipeline.Height, interpolationPipeline.Aspect);
                        var decodedStream = new AVStream { time_base = interpolationPipeline.TimeBase,
                            avg_frame_rate = new AVRational { num = interpolationPipeline.TimeBase.den, den = interpolationPipeline.TimeBase.num } };
                        srPipeline = new VideoSrPipeline(&decoded, &decodedStream, o, upscaler, true);
                    }
                    else srPipeline = new VideoSrPipeline(filterInput, vInStream, o, upscaler);
                }
                if (srPipeline != null && !upscaleFirst)
                {
                    var format = srPipeline.OutputFormat;
                    srcCtx = CreateBufferSource(graph, filterInput, vInStream, format->w * o.SuperResolutionScale,
                        format->h * o.SuperResolutionScale, AVPixelFormat.AV_PIX_FMT_BGRA, format->time_base, format->sample_aspect_ratio);
                }
                else if (interpolationPipeline != null)
                    srcCtx = CreateBufferSource(graph, filterInput, vInStream, interpolationPipeline.Width, interpolationPipeline.Height,
                        AVPixelFormat.AV_PIX_FMT_BGRA, interpolationPipeline.TimeBase, interpolationPipeline.Aspect);
                else srcCtx = CreateBufferSource(graph, filterInput, vInStream);
                sinkCtx = CreateBufferSink(graph);

                var outputFilters = o;
                if (upscaler != null || interpolationPipeline != null)
                {
                    outputFilters = o.WithTrim(0, null);
                    outputFilters.CropEnabled = false;
                    outputFilters.Deinterlace = DeinterlaceMode.None;
                    outputFilters.Denoise = DenoiseMode.None;
                    outputFilters.FpsMode = FpsMode.SameAsSource;
                    if (interpolationPipeline?.ScaleApplied == true) outputFilters.ScaleMode = ScaleMode.None;
                }
                string filterDesc = BuildFilterDescription(outputFilters, targetPixFmt,
                    BuildColorFilters(upscaler != null || interpolationPipeline != null ? VideoColor.SdrRgb : sourceColor, outputColor));
                if (!BindGraphAndConfigure(graph, srcCtx, sinkCtx, filterDesc,
                        IsVaapiBackend(o.HardwareBackend), "/dev/dri/renderD128", &hwDevice))
                    throw new InvalidOperationException(LocalizationRegistry.Get("Common.Msg_FfmpegFailed", $"avfilter_graph_config/{filterDesc}"));

                // hwupload 之后 sink 协商出 hw 帧格式：为 vaapi 编码器派生同源 hw_frames_ctx
                if (hwDevice != null)
                {
                    AVFilterLink* sinkLink = sinkCtx->inputs[0];
                    hwFrames = ffmpeg.av_hwframe_ctx_alloc(hwDevice);
                    if (hwFrames == null) throw new OutOfMemoryException();
                    AVHWFramesContext* fc = (AVHWFramesContext*)hwFrames->data;
                    fc->format = (AVPixelFormat)sinkLink->format;
                    fc->sw_format = outputColor.IsHdr ? AVPixelFormat.AV_PIX_FMT_P010LE : AVPixelFormat.AV_PIX_FMT_NV12;
                    fc->width = sinkLink->w;
                    fc->height = sinkLink->h;
                    if (ffmpeg.av_hwframe_ctx_init(hwFrames) < 0)
                        throw new InvalidOperationException(LocalizationRegistry.Get("Common.Msg_FfmpegFailed", "av_hwframe_ctx_init/VAAPI"));
                }

                // ── 4. 视频编码器 ──
                vEnc = ffmpeg.avcodec_alloc_context3(vCodecPtr);
                if (vEnc == null) throw new OutOfMemoryException();
                ConfigureVideoEncoder(vEnc, o, pass, passLogFile,
                    sinkCtx->inputs[0], hwDevice != null ? hwFrames : null, ofmt, sourceFps, targetPixFmt, outputColor.IsHdr);
            }
            SetEncoderColor(vEnc, vInStream->codecpar, outputColor, outputColor.IsHdr && (!sourceColor.IsHdr || upscaler != null || interpolationPipeline != null || o.InterpolationMode != VideoInterpolationMode.None));
            using (cudaPlan != null ? VideoGpuWorkGate.Enter(ct) : default)
                ret = ffmpeg.avcodec_open2(vEnc, vCodecPtr, null);
            if (ret < 0) throw new FfmpegOperationException($"avcodec_open2/{encoderName}", ret);

            vOutStream = ffmpeg.avformat_new_stream(ofmt, null);
            if (vOutStream == null) throw new OutOfMemoryException();
            vOutStream->time_base = vEnc->time_base;
            FfmpegFile.Check(ffmpeg.avcodec_parameters_from_context(vOutStream->codecpar, vEnc), "avcodec_parameters_from_context");
            }

            // ── 5. 音频编码器 ──
            if (audioCopy)
            {
                AVStream* aInStream = inFmt->streams[aIdx];
                aOutStream = ffmpeg.avformat_new_stream(ofmt, null);
                if (aOutStream == null) throw new OutOfMemoryException();
                EnsureCopyCodecSupported(ofmt, aInStream->codecpar->codec_id, o.Container);
                int copyRet = ffmpeg.avcodec_parameters_copy(aOutStream->codecpar, aInStream->codecpar);
                FfmpegFile.Check(copyRet, "avcodec_parameters_copy/audio");
                aOutStream->codecpar->codec_tag = 0; // 同视频：tag 由目标 muxer 重选
                aOutStream->time_base = aInStream->time_base;
            }
            else if (aDec != null)
            {
                aEnc = SetupAudioEncoder(ofmt, aDec, o, out aOutStream, out swr);
                audioFeeder = new AudioFrameFeeder(aEnc, ofmt, aOutStream);
            }

            // ── 6. 打开输出、写文件头 ──
            if ((ofmt->oformat->flags & ffmpeg.AVFMT_NOFILE) == 0)
            {
                ret = ffmpeg.avio_open(&ofmt->pb, outputPath, ffmpeg.AVIO_FLAG_WRITE);
                FfmpegFile.Check(ret, "avio_open");
                outputOpened = true;
            }
            ret = ffmpeg.avformat_write_header(ofmt, null);
            FfmpegFile.Check(ret, "avformat_write_header");

            // ── 7. 主循环：解复用 → 解码 → 滤镜 → 编码 → 封装 ──
            // 视频直通从关键帧起步，另一条流也必须使用该起点；仅音频直通时沿用精确视频裁剪窗口。
            double start = videoCopy && o.TrimStartSeconds > 0
                ? FindCopyStart(inFmt, vInStream, pkt, o.TrimStartSeconds, ct)
                : o.TrimStartSeconds;
            var timeline = new TrimTimeline(inFmt, vInStream, o, durationMs, aDec != null || audioCopy, start);
            bool copyVideoStarted = false, copyAudioStarted = false;
            double totalSec = double.IsFinite(timeline.End) ? timeline.End - timeline.Start : 0;
            // 无 pts 的解码帧按源帧率推算（帧时间戳统一用输入流 time_base，直通解码器）
            double srcFps = ffmpeg.av_q2d(vInStream->avg_frame_rate);
            if (!(srcFps > 0) || !double.IsFinite(srcFps)) srcFps = 30;
            double streamTbSec = ffmpeg.av_q2d(vInStream->time_base);
            long frameStep = Math.Max(1, (long)Math.Round((1.0 / srcFps) / Math.Max(1e-9, streamTbSec)));
            double decodeStart = SeekForDecode(inFmt, vInStream, pkt, timeline.Start, ct,
                rewind: videoCopy && o.TrimStartSeconds > 0);
            long nextPts = (long)Math.Round(decodeStart / streamTbSec);
            AVRational audioTimeBase = aIdx >= 0 ? inFmt->streams[aIdx]->time_base : default;
            if (aIdx >= 0) timeline.NextAudioPts = (long)Math.Round(decodeStart / ffmpeg.av_q2d(audioTimeBase));

            var encodingProgress = statistics == null ? null : new EncodingProgress(progress, statistics,
                totalSec, videoCopy ? srcFps : ffmpeg.av_q2d(vEnc->framerate), pass == 0 ? 1 : pass, pass == 0 ? 1 : 2,
                ExactOutputFrameCount(vInStream->nb_frames, o));
            if (encodingProgress != null) progress = encodingProgress;
            if (!videoCopy) metrics = VideoPipelineMetrics.Begin();
            if (cudaPlan != null || srPipeline != null || interpolationPipeline != null)
            {
                queued = new QueuedVideoPipeline(srPipeline, interpolationPipeline, upscaleFirst,
                    srcCtx, sinkCtx, vEnc, ofmt, vOutStream, totalSec, progress, previewConverter, preview, timeline.Start, ct, cudaPlan?.Stages, cudaPlan?.TimeBase ?? default);
                if (audioFeeder != null) audioFeeder.QueuePacket = queued.SendPacket;
            }
            while ((ret = ffmpeg.av_read_frame(inFmt, pkt)) >= 0)
            {
                ct.ThrowIfCancellationRequested();
                if (pkt->stream_index == vIdx && !timeline.VideoEnded)
                {
                    FfmpegFile.CheckPacket(pkt);
                    if (videoCopy)
                    {
                        if (WriteCopiedPacket(pkt, vInStream, vOutStream, ofmt, timeline, video: true,
                                ref copyVideoStarted, ref timeline.VideoEnded, progress, queued))
                            (progress as EncodingProgress)?.ReportFrame();
                    }
                    else
                    {
                        ret = SendVideoPacket(vDec, pkt);
                        if (ret == ErrEagain)
                        {
                            // 解码器输出满：先排空再重送一次（数据包不得丢弃）
                            ProcessVideoFrames(vDec, decFrame, filtFrame, srcCtx, sinkCtx, vEnc, ofmt, vOutStream, encPkt, totalSec, progress, ref nextPts, frameStep, vInStream->time_base, timeline, previewConverter, preview, interpolationPipeline == null && o.InterpolationMode == VideoInterpolationMode.None, ct, queued);
                            ret = SendVideoPacket(vDec, pkt);
                        }
                        FfmpegFile.Check(ret, "avcodec_send_packet/video");
                        ffmpeg.av_packet_unref(pkt);
                        ProcessVideoFrames(vDec, decFrame, filtFrame, srcCtx, sinkCtx, vEnc, ofmt, vOutStream, encPkt, totalSec, progress, ref nextPts, frameStep, vInStream->time_base, timeline, previewConverter, preview, interpolationPipeline == null && o.InterpolationMode == VideoInterpolationMode.None, ct, queued);
                    }
                }
                else if (pkt->stream_index == aIdx && !timeline.AudioEnded && (aDec != null || audioCopy))
                {
                    FfmpegFile.CheckPacket(pkt);
                    if (audioCopy)
                    {
                        WriteCopiedPacket(pkt, inFmt->streams[aIdx], aOutStream, ofmt, timeline, video: false,
                            ref copyAudioStarted, ref timeline.AudioEnded, null, queued);
                    }
                    else
                    {
                        ret = ffmpeg.avcodec_send_packet(aDec, pkt);
                        if (ret == ErrEagain)
                        {
                            ProcessAudioFrames(aDec, decFrame, swrFrame, aEnc, swr, audioFeeder!, o.AudioGainDb, audioTimeBase, timeline);
                            ret = ffmpeg.avcodec_send_packet(aDec, pkt);
                        }
                        FfmpegFile.Check(ret, "avcodec_send_packet/audio");
                        ffmpeg.av_packet_unref(pkt);
                        ProcessAudioFrames(aDec, decFrame, swrFrame, aEnc, swr, audioFeeder!, o.AudioGainDb, audioTimeBase, timeline);
                    }
                }
                else
                {
                    ffmpeg.av_packet_unref(pkt);
                }
                if (timeline.VideoEnded && timeline.AudioEnded) break;
            }
            FfmpegFile.CheckRead(ret, inFmt, ct);

            // ── 8. 冲洗：解码器 → 滤镜图 → 音频 → 编码器（流复制无编码器，仅音频链路可能存在）──
            if (!videoCopy)
            {
                FfmpegFile.Check(SendVideoPacket(vDec, null), "avcodec_send_packet/video/flush");
                ProcessVideoFrames(vDec, decFrame, filtFrame, srcCtx, sinkCtx, vEnc, ofmt, vOutStream, encPkt, totalSec, progress, ref nextPts, frameStep, vInStream->time_base, timeline, previewConverter, preview, interpolationPipeline == null && o.InterpolationMode == VideoInterpolationMode.None, ct, queued);
                if (queued != null) queued.CompleteVideo();
                else
                {
                    FfmpegFile.Check(ffmpeg.av_buffersrc_add_frame(srcCtx, null), "av_buffersrc_add_frame/flush");
                    DrainSinkInto(sinkCtx, filtFrame, vEnc, ofmt, vOutStream, encPkt, totalSec, progress, ct);
                    FfmpegFile.Check(ffmpeg.avcodec_send_frame(vEnc, null), "avcodec_send_frame/video/flush");
                    DrainPackets(vEnc, ofmt, vOutStream, encPkt, vEnc->time_base);
                }
            }

            if (aDec != null)
            {
                FfmpegFile.Check(ffmpeg.avcodec_send_packet(aDec, null), "avcodec_send_packet/audio/flush");
                ProcessAudioFrames(aDec, decFrame, swrFrame, aEnc, swr, audioFeeder!, o.AudioGainDb, audioTimeBase, timeline);
                FlushSwr(swr, swrFrame, aEnc, audioFeeder!, o.AudioGainDb);
                audioFeeder!.Flush();
            }

            queued?.Finish();
            ct.ThrowIfCancellationRequested();
            FfmpegFile.Finish(ofmt);
            if (vOutStream->nb_frames == 0)
                throw new InvalidOperationException(LocalizationRegistry.Get("VideoTranscode.Msg_NoVideoStream"));
            previewConverter.Flush(preview);
            encodingProgress?.Flush(completed: true);
        }
        catch
        {
            conversionFailed = true;
            queued?.ThrowIfFailed();
            throw;
        }
        finally
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo? cleanupFailure = null;
            void Release(IDisposable? resource)
            {
                try { resource?.Dispose(); }
                catch (Exception error)
                {
                    cleanupFailure ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error);
                    _logger.LogWarning(error, "Video resource cleanup failed");
                }
            }
            Release(queued);
            Release(metrics);
            Release(audioFeeder);
            // 预览可能持有解码器的最后一个 CUDA 帧引用，须先于借用主上下文的拥有者释放。
            Release(previewConverter);
            Release(srPipeline);
            Release(interpolationPipeline);
            Release(cudaPlan);
            ffmpeg.av_frame_free(&swrFrame);
            ffmpeg.av_frame_free(&filtFrame);
            ffmpeg.av_frame_free(&decFrame);
            ffmpeg.av_packet_free(&encPkt);
            ffmpeg.av_packet_free(&pkt);
            if (swr != null) ffmpeg.swr_free(&swr);
            if (hwFrames != null) ffmpeg.av_buffer_unref(&hwFrames);
            if (hwDevice != null) ffmpeg.av_buffer_unref(&hwDevice);
            if (graph != null) ffmpeg.avfilter_graph_free(&graph);
            if (aEnc != null) ffmpeg.avcodec_free_context(&aEnc);
            if (vEnc != null)
            {
                using var gpuWork = vEnc->pix_fmt == AVPixelFormat.AV_PIX_FMT_CUDA ? VideoGpuWorkGate.Enter() : default;
                ffmpeg.avcodec_free_context(&vEnc);
            }
            if (ofmt != null)
            {
                if (outputOpened && ofmt->pb != null && (ofmt->oformat->flags & ffmpeg.AVFMT_NOFILE) == 0)
                    ffmpeg.avio_closep(&ofmt->pb);
                ffmpeg.avformat_free_context(ofmt);
            }
            if (aDec != null) ffmpeg.avcodec_free_context(&aDec);
            if (vDec != null)
            {
                using var gpuWork = vDec->hw_device_ctx != null ? VideoGpuWorkGate.Enter() : default;
                ffmpeg.avcodec_free_context(&vDec);
            }
            Release(decodeCuda);
            if (!conversionFailed) cleanupFailure?.Throw();
        }
    }

    private static int ReceiveEncodedPacket(AVCodecContext* encoder, AVPacket* packet)
    {
        using var gpuWork = encoder->pix_fmt == AVPixelFormat.AV_PIX_FMT_CUDA ? VideoGpuWorkGate.Enter() : default;
        return ffmpeg.avcodec_receive_packet(encoder, packet);
    }

    private static int SendVideoPacket(AVCodecContext* decoder, AVPacket* packet)
    {
        long stamp = VideoPipelineMetrics.Start();
        using var gpuWork = decoder->hw_device_ctx != null ? VideoGpuWorkGate.Enter() : default;
        int result = ffmpeg.avcodec_send_packet(decoder, packet);
        VideoPipelineMetrics.Record(VideoPipelineMetrics.Phase.DecodeSubmit, stamp);
        return result;
    }

    private static AVCodecContext* OpenDecoder(AVStream* stream, AVBufferRef* cudaDevice = null)
    {
        AVCodec* codec = ffmpeg.avcodec_find_decoder(stream->codecpar->codec_id);
        if (codec == null)
            throw new InvalidOperationException(LocalizationRegistry.Get("Common.Msg_FfmpegFailed", $"avcodec_find_decoder/{ffmpeg.avcodec_get_name(stream->codecpar->codec_id)}"));
        AVCodecContext* ctx = ffmpeg.avcodec_alloc_context3(codec);
        if (ctx == null) throw new OutOfMemoryException();
        try
        {
            int ret = ffmpeg.avcodec_parameters_to_context(ctx, stream->codecpar);
            FfmpegFile.Check(ret, "avcodec_parameters_to_context");
            ctx->thread_count = cudaDevice == null ? 0 : 1;
            if (cudaDevice != null)
            {
                ctx->hw_device_ctx = ffmpeg.av_buffer_ref(cudaDevice);
                if (ctx->hw_device_ctx == null) throw new OutOfMemoryException();
                ctx->get_format = CudaDecoderFormat;
                ctx->extra_hw_frames = 12;
            }
            int opened;
            using (cudaDevice != null ? VideoGpuWorkGate.Enter() : default) opened = ffmpeg.avcodec_open2(ctx, codec, null);
            FfmpegFile.Check(opened, "avcodec_open2");
            return ctx;
        }
        catch
        {
            ffmpeg.avcodec_free_context(&ctx);
            throw;
        }
    }

    /// <summary>打开音频解码器并规范化声道布局（WAV/PCM 解码器常给出 UNSPEC 顺序布局，规范化后 swr 配置比较才不会报 INPUT_CHANGED）。</summary>
    private static AVCodecContext* OpenAudioDecoderStream(AVStream* stream)
    {
        AVCodecContext* ctx = OpenDecoder(stream);
        ctx->pkt_timebase = stream->time_base;
        if (ctx->ch_layout.order == AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC)
        {
            int channels = Math.Max(1, ctx->ch_layout.nb_channels);
            ffmpeg.av_channel_layout_uninit(&ctx->ch_layout);
            ffmpeg.av_channel_layout_default(&ctx->ch_layout, channels);
        }
        return ctx;
    }

    // ── 帧/包流动 ──

    /// <summary>排空解码器输出帧并推送进滤镜图 → 编码 → 封装；无 pts 的帧按 frameStep 推算。</summary>
    private static void ProcessVideoFrames(AVCodecContext* vDec, AVFrame* decFrame, AVFrame* filtFrame,
        AVFilterContext* srcCtx, AVFilterContext* sinkCtx, AVCodecContext* vEnc,
        AVFormatContext* ofmt, AVStream* stream, AVPacket* pkt,
        double totalSec, IProgress<double>? progress, ref long nextPts, long frameStep, AVRational inputTimeBase,
        TrimTimeline timeline, PreviewConverter previewConverter, IProgress<VideoPreviewFrame>? preview,
        bool previewSource, CancellationToken ct,
        QueuedVideoPipeline? queued = null)
    {
        AVFrame* software = null;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                long decodeStamp = VideoPipelineMetrics.Start();
                int decoded;
                using (vDec->hw_device_ctx != null ? VideoGpuWorkGate.Enter(ct) : default)
                    decoded = ffmpeg.avcodec_receive_frame(vDec, decFrame);
                VideoPipelineMetrics.Record(VideoPipelineMetrics.Phase.Decode, decodeStamp);
                if (decoded >= 0 && decFrame->format == (int)AVPixelFormat.AV_PIX_FMT_CUDA)
                    VideoPipelineMetrics.Record(VideoPipelineMetrics.Phase.CudaDecode, decodeStamp);
                if (decoded is ErrEagain || decoded == ffmpeg.AVERROR_EOF) break;
                FfmpegFile.Check(decoded, "avcodec_receive_frame/video");
                if (vDec->hw_device_ctx != null && decFrame->format != (int)AVPixelFormat.AV_PIX_FMT_CUDA)
                    throw new CudaDecoderFallbackException();
                if (decFrame->best_effort_timestamp != ffmpeg.AV_NOPTS_VALUE)
                    decFrame->pts = decFrame->best_effort_timestamp;
                if (decFrame->pts == ffmpeg.AV_NOPTS_VALUE)
                {
                    decFrame->pts = nextPts;
                    nextPts += frameStep;
                }
                else
                {
                    nextPts = decFrame->pts + frameStep;
                }
                if (timeline.KeepVideo(decFrame, inputTimeBase, out double position, frameStep))
                {
                    var forward = decFrame;
                    if (decFrame->format == (int)AVPixelFormat.AV_PIX_FMT_CUDA && queued?.UsesCudaFrames != true)
                    {
                        if (software == null) software = ffmpeg.av_frame_alloc();
                        if (software == null) throw new OutOfMemoryException();
                        ffmpeg.av_frame_unref(software);
                        long transferStamp = VideoPipelineMetrics.Start();
                        int transferred;
                        using (VideoGpuWorkGate.Enter(ct)) transferred = ffmpeg.av_hwframe_transfer_data(software, decFrame, 0);
                        FfmpegFile.Check(transferred, "av_hwframe_transfer_data");
                        transferred = ffmpeg.av_frame_copy_props(software, decFrame);
                        FfmpegFile.Check(transferred, "av_frame_copy_props");
                        VideoPipelineMetrics.Record(VideoPipelineMetrics.Phase.DecodeDownload, transferStamp);
                        forward = software;
                    }
                    if (previewSource) previewConverter.Report(forward, position, preview);
                    if (queued != null) queued.Send(forward);
                    else
                    {
                        PushVideoFrame(srcCtx, sinkCtx, forward, filtFrame, vEnc, ofmt, stream, pkt, totalSec, progress, ct);
                    }
                }
                ffmpeg.av_frame_unref(decFrame);
            }
        }
        finally { ffmpeg.av_frame_free(&software); }
    }

    private static void PushVideoFrame(AVFilterContext* srcCtx, AVFilterContext* sinkCtx, AVFrame* decFrame,
        AVFrame* filtFrame, AVCodecContext* vEnc, AVFormatContext* ofmt, AVStream* stream, AVPacket* pkt,
        double totalSec, IProgress<double>? progress, CancellationToken ct, QueuedVideoPipeline? queued = null)
    {
        long encodeStamp = VideoPipelineMetrics.Start();
        int ret = ffmpeg.av_buffersrc_add_frame_flags(srcCtx, decFrame, (int)AvBuffersrcFlag.AV_BUFFERSRC_FLAG_KEEP_REF);
        FfmpegFile.Check(ret, "av_buffersrc_add_frame_flags");
        // 每帧送入后立即排空 sink（滤镜内部缓冲有限）
        DrainSinkInto(sinkCtx, filtFrame, vEnc, ofmt, stream, pkt, totalSec, progress, ct, queued);
        VideoPipelineMetrics.Record(VideoPipelineMetrics.Phase.Encode, encodeStamp);
    }

    private static void DrainSinkInto(AVFilterContext* sinkCtx, AVFrame* filtFrame, AVCodecContext* vEnc,
        AVFormatContext* ofmt, AVStream* stream, AVPacket* pkt, double totalSec, IProgress<double>? progress, CancellationToken ct, QueuedVideoPipeline? queued = null)
    {
        AVRational sinkTb = sinkCtx->inputs[0]->time_base;
        while (FfmpegFile.Received(ffmpeg.av_buffersink_get_frame(sinkCtx, filtFrame), "av_buffersink_get_frame"))
        {
            ct.ThrowIfCancellationRequested();
            PrepareFrameForEncoding(filtFrame, vEnc);
            filtFrame->pts = ffmpeg.av_rescale_q(filtFrame->pts, sinkTb, vEnc->time_base);
            if (filtFrame->duration > 0) filtFrame->duration = ffmpeg.av_rescale_q(filtFrame->duration, sinkTb, vEnc->time_base);
            int ret = ffmpeg.avcodec_send_frame(vEnc, filtFrame);
            FfmpegFile.Check(ret, "avcodec_send_frame/video");
            if (totalSec > 0 && filtFrame->pts != ffmpeg.AV_NOPTS_VALUE)
                progress?.Report(FrameFraction(ffmpeg.av_q2d(vEnc->time_base) * filtFrame->pts, totalSec));
            ffmpeg.av_frame_unref(filtFrame);
            DrainPackets(vEnc, ofmt, stream, pkt, vEnc->time_base, queued);
            (progress as EncodingProgress)?.ReportFrame();
        }
    }

    private static void ProcessAudioFrames(AVCodecContext* aDec, AVFrame* decFrame, AVFrame* swrFrame,
        AVCodecContext* aEnc, SwrContext* swr, AudioFrameFeeder feeder, double gainDb,
        AVRational inputTimeBase, TrimTimeline timeline)
    {
        while (FfmpegFile.Received(ffmpeg.avcodec_receive_frame(aDec, decFrame), "avcodec_receive_frame/audio"))
        {
            if (timeline.KeepAudio(decFrame, inputTimeBase, feeder))
                ConvertAudioFrame(decFrame, swrFrame, aEnc, swr, feeder, gainDb);
            ffmpeg.av_frame_unref(decFrame);
        }
    }

    /// <summary>探测真正能直接复制的起始关键帧。SeekForDecode 随后重新定位，保证能读取覆盖边界的音频包。</summary>
    private static double FindCopyStart(AVFormatContext* input, AVStream* video, AVPacket* packet,
        double requestedStart, CancellationToken ct)
    {
        double origin = GetTimelineOrigin(input, video);
        if (PtrToString(input->iformat->name) == "mpegts")
            return FindTransportKey(input, video, packet, origin, requestedStart, ct, nearest: true).KeyTime ?? 0;
        double tick = ffmpeg.av_q2d(video->time_base);
        long target = (long)Math.Round((origin + requestedStart) / tick);
        if (ffmpeg.av_seek_frame(input, video->index, target, ffmpeg.AVSEEK_FLAG_BACKWARD) < 0)
            return 0;
        return ReadKeyTime(input, video, packet, origin, requestedStart, ct, nearest: true) ?? 0;
    }

    private static double? ReadKeyTime(AVFormatContext* input, AVStream* video, AVPacket* packet,
        double origin, double limit, CancellationToken ct, bool nearest)
    {
        double tick = ffmpeg.av_q2d(video->time_base);
        double? keyTime = null;
        int result;
        while ((result = ffmpeg.av_read_frame(input, packet)) >= 0)
        {
            ct.ThrowIfCancellationRequested();
            bool selected = packet->stream_index == video->index;
            bool key = (packet->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0;
            long pts = packet->pts != ffmpeg.AV_NOPTS_VALUE ? packet->pts : packet->dts;
            long dts = packet->dts != ffmpeg.AV_NOPTS_VALUE ? packet->dts : pts;
            ffmpeg.av_packet_unref(packet);
            if (!selected || pts == ffmpeg.AV_NOPTS_VALUE) continue;
            if (dts * tick - origin > limit + 0.000001) break;
            if (key && pts * tick - origin <= limit + 0.000001)
            {
                keyTime = Math.Max(0, pts * tick - origin);
                if (!nearest) break;
            }
        }
        FfmpegFile.CheckRead(result, input, ct);
        return keyTime;
    }

    /// <summary>
    /// 通常提前一秒读取，以保留跨界音频包。MPEG-TS 的 seek 按解码时间落点，
    /// 不保证从可解码的关键帧开始，长 GOP 需扩展回退范围。片头直接保留解复用器预读的数据。
    /// </summary>
    private static double SeekForDecode(AVFormatContext* input, AVStream* video, AVPacket* packet,
        double start, CancellationToken ct, bool rewind = false)
    {
        double origin = GetTimelineOrigin(input, video);
        if (start <= 1 && !rewind) return origin;
        if (PtrToString(input->iformat->name) == "mpegts")
        {
            var found = FindTransportKey(input, video, packet, origin, start, ct, nearest: false);
            FfmpegFile.Check(SeekTransport(input, video, origin, found.Position), "av_seek_frame");
            return origin + found.Position;
        }

        double position = Math.Max(0, start - 1);
        long target = (long)Math.Round((origin + position) / ffmpeg.av_q2d(video->time_base));
        int result = ffmpeg.av_seek_frame(input, video->index, target, ffmpeg.AVSEEK_FLAG_BACKWARD);
        if (result >= 0) return origin + position;
        if (rewind) FfmpegFile.Check(result, "av_seek_frame");
        return origin;
    }

    // TS 的索引不能保证后退到关键帧。解码只需找到能起步的窗口，复制则需窗口内离起点最近的关键帧。
    private static (double Position, double? KeyTime) FindTransportKey(AVFormatContext* input, AVStream* video,
        AVPacket* packet, double origin, double start, CancellationToken ct, bool nearest)
    {
        for (double lookback = 1; ; lookback *= 2)
        {
            ct.ThrowIfCancellationRequested();
            double position = Math.Max(0, start - lookback);
            if (position == 0 && !nearest) return (0, null);
            int result = SeekTransport(input, video, origin, position);
            if (result < 0 && position > 0) continue;
            FfmpegFile.Check(result, "av_seek_frame");
            double? key = ReadKeyTime(input, video, packet, origin, start, ct, nearest);
            if (key != null || position == 0) return (position, key);
        }
    }

    private static int SeekTransport(AVFormatContext* input, AVStream* video, double origin, double position)
    {
        // 首个 I 帧 DTS 可能早于容器 start_time，按 PTS 回退到 0 仍会丢掉首帧。
        if (position == 0) return ffmpeg.av_seek_frame(input, -1, 0, ffmpeg.AVSEEK_FLAG_BYTE);
        long target = (long)Math.Round((origin + position) / ffmpeg.av_q2d(video->time_base));
        return ffmpeg.av_seek_frame(input, video->index, target, ffmpeg.AVSEEK_FLAG_BACKWARD);
    }

    /// <summary>按同一播放时间原点平移 pts/dts，保留 B 帧解码提前量、音轨偏移和编码器预卷。</summary>
    private static bool WriteCopiedPacket(AVPacket* pkt, AVStream* inStream, AVStream* outStream, AVFormatContext* ofmt,
        TrimTimeline timeline, bool video, ref bool started, ref bool ended, IProgress<double>? progress,
        QueuedVideoPipeline? queued)
    {
        try
        {
            if (ended) return false;
            long dts = pkt->dts != ffmpeg.AV_NOPTS_VALUE ? pkt->dts : pkt->pts;
            if (dts == ffmpeg.AV_NOPTS_VALUE) return false;
            long pts = pkt->pts != ffmpeg.AV_NOPTS_VALUE ? pkt->pts : dts;
            AVRational inTb = inStream->time_base;
            double tick = ffmpeg.av_q2d(inTb);
            double start = timeline.Origin + timeline.Start;
            if (dts * tick >= timeline.Origin + timeline.End - 0.000001)
            {
                ended = true;
                return false;
            }
            if (!started)
            {
                if (video && (pkt->flags & ffmpeg.AV_PKT_FLAG_KEY) == 0) return false;
                if (timeline.Start > 0 && pts * tick + 0.000001 < start) return false;
                started = true;
            }
            long originTs = (long)Math.Round(start / tick);
            if (pkt->pts != ffmpeg.AV_NOPTS_VALUE) pkt->pts -= originTs;
            if (pkt->dts != ffmpeg.AV_NOPTS_VALUE) pkt->dts -= originTs;
            // 部分 MPEG-TS 视频包没有时长。MP4 缺少最后一包的时长会把最后一帧标成丢弃。
            if (video && pkt->duration <= 0)
            {
                var rate = inStream->avg_frame_rate;
                if (rate.num <= 0 || rate.den <= 0) rate = inStream->r_frame_rate;
                if (rate.num > 0 && rate.den > 0)
                    pkt->duration = Math.Max(1, ffmpeg.av_rescale_q(1, new AVRational { num = rate.den, den = rate.num }, inTb));
            }
            ffmpeg.av_packet_rescale_ts(pkt, inTb, outStream->time_base);
            pkt->stream_index = outStream->index;
            pkt->pos = -1;
            // 使用并发视频管线时，音频直通也必须交给唯一封装线程。
            if (queued != null) queued.SendPacket(pkt);
            else FfmpegFile.Check(ffmpeg.av_interleaved_write_frame(ofmt, pkt), "av_interleaved_write_frame/copy");
            if (progress != null)
                progress.Report(FrameFraction((dts - originTs) * tick, timeline.End - timeline.Start));
            return true;
        }
        finally
        {
            ffmpeg.av_packet_unref(pkt);
        }
    }

    // 完成信号只由原子提交成功后的入口发布。
    private static double FrameFraction(double seconds, double totalSeconds)
        => totalSeconds > 0 ? Math.Clamp(seconds / totalSeconds, 0, 0.999) : 0;

    /// <summary>流复制前预检 muxer 是否声明支持该编码（avformat_query_codec 返回 0 = 明确不支持；负值视为未知放行，交给 muxer 实际报错）。</summary>
    private static void EnsureCopyCodecSupported(AVFormatContext* ofmt, AVCodecID codecId, VideoContainer container)
    {
        if (ffmpeg.avformat_query_codec(ofmt->oformat, codecId, ffmpeg.FF_COMPLIANCE_NORMAL) == 0)
            throw new InvalidOperationException(LocalizationRegistry.Get("VideoTranscode.Msg_CopyCodecUnsupported",
                ffmpeg.avcodec_get_name(codecId), container.ToString().ToUpperInvariant()));
    }

    private static void DrainPackets(AVCodecContext* enc, AVFormatContext* ofmt, AVStream* stream,
        AVPacket* pkt, AVRational encTb, QueuedVideoPipeline? queued = null)
    {
        while (FfmpegFile.Received(ReceiveEncodedPacket(enc, pkt), "avcodec_receive_packet/video"))
        {
            // Neural frames can arrive without a duration; preserve the final sample's length in the muxer.
            if (pkt->duration <= 0 && enc->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO && enc->framerate.num > 0 && enc->framerate.den > 0)
                pkt->duration = Math.Max(1, ffmpeg.av_rescale_q(1, new AVRational { num = enc->framerate.den, den = enc->framerate.num }, encTb));
            ffmpeg.av_packet_rescale_ts(pkt, encTb, stream->time_base);
            pkt->stream_index = stream->index;
            if (queued != null) queued.SendPacket(pkt);
            else
            {
                int result = ffmpeg.av_interleaved_write_frame(ofmt, pkt);
                if (result < 0) throw FFmpegNative.CreateException(result, LocalizationRegistry.Get("VideoTranscode.Msg_PipelineFailed", "av_interleaved_write_frame"));
            }
            ffmpeg.av_packet_unref(pkt);
        }
    }

    // ── 滤镜图搭建 ──

    private static AVFilterContext* CreateBufferSource(AVFilterGraph* graph, AVCodecContext* dec, AVStream* stream,
        int width = 0, int height = 0, AVPixelFormat? pixelFormat = null, AVRational? timeBase = null, AVRational? aspect = null,
        AVColorSpace? colorspace = null, AVColorRange? range = null)
    {
        AVFilter* srcFilter = ffmpeg.avfilter_get_by_name("buffer");
        if (srcFilter == null) throw new InvalidOperationException(LocalizationRegistry.Get("Common.Msg_FfmpegFailed", "avfilter_get_by_name/buffer"));
        AVFilterContext* ctx = ffmpeg.avfilter_graph_alloc_filter(graph, srcFilter, "in");
        if (ctx == null) throw new InvalidOperationException(LocalizationRegistry.Get("Common.Msg_FfmpegFailed", "avfilter_graph_alloc_filter/buffer"));

        AVRational tb = timeBase ?? stream->time_base;
        if (tb.num <= 0 || tb.den <= 0) tb = new AVRational { num = 1, den = 90000 };
        AVRational fr = stream->avg_frame_rate;
        if (fr.num <= 0 || fr.den <= 0) fr = new AVRational { num = 0, den = 1 };
        AVRational sar = aspect ?? dec->sample_aspect_ratio;
        if (sar.num <= 0 || sar.den <= 0) sar = new AVRational { num = 1, den = 1 };

        AVPixelFormat effectiveFmt = pixelFormat ?? dec->pix_fmt;
        var descriptor = ffmpeg.av_pix_fmt_desc_get(effectiveFmt);
        bool isRgb = descriptor != null && (descriptor->flags & ffmpeg.AV_PIX_FMT_FLAG_RGB) != 0;
        // 显式传入 colorspace/range：避免 NVDEC 的 p010le/nv12 在自动插入 swscale 转为平面格式时
        // 把 full range (pc) 误压为 limited (tv) 导致黑位抬高发灰；RGB 覆写格式不得沿用 YUV 解码器标签。
        AVColorSpace effectiveCs = colorspace ?? (isRgb ? AVColorSpace.AVCOL_SPC_RGB : dec->colorspace);
        AVColorRange effectiveRange = range ?? (isRgb ? AVColorRange.AVCOL_RANGE_JPEG : dec->color_range);

        string args = $"video_size={Math.Max(width > 0 ? width : dec->width, 1)}x{Math.Max(height > 0 ? height : dec->height, 1)}:" +
                      $"pix_fmt={(int)effectiveFmt}:" +
                      $"time_base={tb.num}/{tb.den}:pixel_aspect={sar.num}/{sar.den}:" +
                      $"frame_rate={fr.num}/{fr.den}";
        if (effectiveCs != AVColorSpace.AVCOL_SPC_UNSPECIFIED) args += $":colorspace={(int)effectiveCs}";
        if (effectiveRange != AVColorRange.AVCOL_RANGE_UNSPECIFIED) args += $":range={(int)effectiveRange}";
        FfmpegFile.Check(ffmpeg.avfilter_init_str(ctx, args), "avfilter_init_str/buffer");
        return ctx;
    }

    private static AVFilterContext* CreateBufferSink(AVFilterGraph* graph)
    {
        AVFilter* sinkFilter = ffmpeg.avfilter_get_by_name("buffersink");
        if (sinkFilter == null) throw new InvalidOperationException(LocalizationRegistry.Get("Common.Msg_FfmpegFailed", "avfilter_get_by_name/buffersink"));
        AVFilterContext* ctx = ffmpeg.avfilter_graph_alloc_filter(graph, sinkFilter, "out");
        if (ctx == null) throw new InvalidOperationException(LocalizationRegistry.Get("Common.Msg_FfmpegFailed", "avfilter_graph_alloc_filter/buffersink"));
        FfmpegFile.Check(ffmpeg.avfilter_init_str(ctx, null), "avfilter_init_str/buffersink");
        return ctx;
    }

    /// <summary>
    /// 把 buffersrc/buffersink 绑定到描述字符串两端并配置滤镜图（ffmpeg filtering 官方示例的
    /// 绑定方式：inout 节点 name 用隐式标签 "in"/"out" 匹配无标签端点）；
    /// 硬件路径在滤镜初始化前绑定设备；VAAPI 设备引用由调用方负责释放。返回 false 表示配置失败。
    /// </summary>
    private static bool BindGraphAndConfigure(AVFilterGraph* graph, AVFilterContext* src, AVFilterContext* sink,
        string description, bool vaapi, string vaapiDevice, AVBufferRef** outHwDevice, AVBufferRef* filterDevice = null)
    {
        if (vaapi)
        {
            AVBufferRef* device = null;
            int result = ffmpeg.av_hwdevice_ctx_create(&device, AVHWDeviceType.AV_HWDEVICE_TYPE_VAAPI, vaapiDevice, null, 0);
            if (result < 0 || device == null)
            {
                ffmpeg.av_buffer_unref(&device);
                return false;
            }
            *outHwDevice = device;
            filterDevice = device;
        }
        if (filterDevice != null)
            return BindHardwareFilterGraphAndConfigure(graph, src, sink, description, filterDevice);

        // 命名与官方示例一致：outputs = 图的开放输入（← buffersrc），inputs = 开放输出（→ buffersink）
        AVFilterInOut* outputs = ffmpeg.avfilter_inout_alloc();
        AVFilterInOut* inputs = ffmpeg.avfilter_inout_alloc();
        if (outputs == null || inputs == null)
        {
            if (outputs != null) ffmpeg.avfilter_inout_free(&outputs);
            if (inputs != null) ffmpeg.avfilter_inout_free(&inputs);
            return false;
        }
        try
        {
            outputs->name = ffmpeg.av_strdup("in");
            outputs->filter_ctx = src;
            outputs->pad_idx = 0;
            outputs->next = null;
            inputs->name = ffmpeg.av_strdup("out");
            inputs->filter_ctx = sink;
            inputs->pad_idx = 0;
            inputs->next = null;

            int ret = ffmpeg.avfilter_graph_parse_ptr(graph, description, &inputs, &outputs, null);
            if (ret < 0) return false;

            return ffmpeg.avfilter_graph_config(graph, null) >= 0;
        }
        finally
        {
            ffmpeg.avfilter_inout_free(&inputs);
            ffmpeg.avfilter_inout_free(&outputs);
        }
    }

    private static bool BindHardwareFilterGraphAndConfigure(AVFilterGraph* graph, AVFilterContext* src,
        AVFilterContext* sink, string description, AVBufferRef* device)
    {
        AVFilterGraphSegment* segment = null;
        AVFilterInOut* inputs = null;
        AVFilterInOut* outputs = null;
        try
        {
            // parse_ptr 会初始化 hwupload，设备必须在初始化之前绑定。
            int result = ffmpeg.avfilter_graph_segment_parse(graph, description, 0, &segment);
            if (result < 0) return false;
            result = ffmpeg.avfilter_graph_segment_create_filters(segment, 0);
            if (result < 0) return false;
            for (uint i = 0; i < graph->nb_filters; i++)
            {
                AVFilterContext* filter = graph->filters[i];
                if (filter->hw_device_ctx != null) continue;
                filter->hw_device_ctx = ffmpeg.av_buffer_ref(device);
                if (filter->hw_device_ctx == null) throw new OutOfMemoryException();
            }
            result = ffmpeg.avfilter_graph_segment_apply(segment, 0, &inputs, &outputs);
            if (result < 0 || inputs == null || outputs == null || inputs->next != null || outputs->next != null)
                return false;
            result = ffmpeg.avfilter_link(src, 0, inputs->filter_ctx, (uint)inputs->pad_idx);
            if (result < 0) return false;
            result = ffmpeg.avfilter_link(outputs->filter_ctx, (uint)outputs->pad_idx, sink, 0);
            return result >= 0 && ffmpeg.avfilter_graph_config(graph, null) >= 0;
        }
        finally
        {
            ffmpeg.avfilter_inout_free(&inputs);
            ffmpeg.avfilter_inout_free(&outputs);
            ffmpeg.avfilter_graph_segment_free(&segment);
        }
    }

    // ── 编码器配置 ──

    private static void ConfigureVideoEncoder(AVCodecContext* enc, VideoTranscodeOptions o,
        int pass, string? passLogFile, AVFilterLink* sinkLink, AVBufferRef* hwFrames, AVFormatContext* ofmt,
        double sourceFps, string? targetPixFmt, bool hdr = false)
    {
        string encoderName = MapVideoEncoderName(o);
        bool vaapi = IsVaapiBackend(o.HardwareBackend);

        enc->thread_count = 0;
        enc->width = sinkLink->w;
        enc->height = sinkLink->h;
        enc->sample_aspect_ratio = sinkLink->sample_aspect_ratio;
        if (enc->sample_aspect_ratio.num == 0 || enc->sample_aspect_ratio.den == 0)
            enc->sample_aspect_ratio = new AVRational { num = 1, den = 1 };

        double fps;
        if (o.InterpolationMode != VideoInterpolationMode.None)
            fps = InterpolationRate(o, sourceFps);
        else if (o.Container == VideoContainer.Gif)
            fps = o.GifFps > 0 ? o.GifFps : 15;
        else if (o.FpsMode == FpsMode.Fixed)
            fps = o.FpsValue;
        else if (o.FpsMode == FpsMode.Peak)
            fps = sourceFps > 0 ? Math.Min(sourceFps, o.FpsValue) : o.FpsValue;
        else
            fps = sourceFps > 0 ? sourceFps : 30;
        int ratePrecision = o.InterpolationMode == VideoInterpolationMode.None ? 4096
            : encoderName == "mpeg4" ? 65535 : 1_001_000;
        enc->framerate = ffmpeg.av_d2q(fps, ratePrecision);
        // 同源与限帧保留原 PTS，平均帧率的倒数无法区分变帧率素材的密集帧。AVI 仅有固定帧时钟。
        // 60000 兼顾常见帧距和 MPEG-4 Part 2 的 16 位分母上限。
        bool preserveTimestamps = o.FpsMode != FpsMode.Fixed && o.InterpolationMode == VideoInterpolationMode.None
            && o.Container is not (VideoContainer.Gif or VideoContainer.Avi);
        enc->time_base = preserveTimestamps
            ? new AVRational { num = 1, den = 60000 }
            : new AVRational { num = enc->framerate.den, den = enc->framerate.num };

        if (vaapi)
        {
            enc->pix_fmt = AVPixelFormat.AV_PIX_FMT_VAAPI;
            enc->hw_frames_ctx = ffmpeg.av_buffer_ref(hwFrames!);
            if (enc->hw_frames_ctx == null) throw new OutOfMemoryException();
        }
        else if (o.Container == VideoContainer.Gif)
        {
            enc->pix_fmt = AVPixelFormat.AV_PIX_FMT_PAL8;
        }
        else
        {
            enc->pix_fmt = targetPixFmt != null
                ? ffmpeg.av_get_pix_fmt(targetPixFmt)
                : (AVPixelFormat)sinkLink->format;
        }

        if ((ofmt->oformat->flags & ffmpeg.AVFMT_GLOBALHEADER) != 0)
            enc->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;

        if (o.RateControl == RateControlMode.Crf)
            ApplyQualityMode(enc, o, encoderName);
        else
            ApplyBitrateMode(enc, o, encoderName);

        ApplyEncoderPreset(enc, o, encoderName);
        string profile = o.Profile;
        if (hdr && string.IsNullOrEmpty(profile))
        {
            if (encoderName.Contains("hevc", StringComparison.Ordinal) || encoderName == "libx265") profile = "main10";
            else if (encoderName == "libx264") profile = "high10";
            else if (encoderName == "libvpx-vp9") profile = "2";
        }
        if (!string.IsNullOrEmpty(profile)) TrySetOpt(enc->priv_data, "profile", profile);
        if (!string.IsNullOrEmpty(o.Level))
        {
            if (!TrySetOpt(enc->priv_data, "level", o.Level))
                TrySetOpt(enc->priv_data, "level_idc", o.Level);
        }
        if (encoderName is "libvpx" or "libvpx-vp9")
        {
            TrySetOpt(enc->priv_data, "auto-alt-ref", "1");
            TrySetOpt(enc->priv_data, "lag-in-frames", "25");
        }

        if (pass is 1 or 2)
        {
            enc->flags |= pass == 1 ? ffmpeg.AV_CODEC_FLAG_PASS1 : ffmpeg.AV_CODEC_FLAG_PASS2;
            ArgumentNullException.ThrowIfNull(passLogFile);
            // x265 的私有统计路径由 x265-params 解析，盘符冒号需要转义。
            bool configured = encoderName == "libx265"
                ? TrySetOpt(enc->priv_data, "x265-params", "stats=" + passLogFile.Replace('\\', '/')
                    .Replace(":", "\\:").Replace("'", "\\'"))
                : TrySetOpt(enc->priv_data, "stats", passLogFile);
            if (!configured)
                throw new InvalidOperationException(LocalizationRegistry.Get("Common.Msg_FfmpegFailed", "stats"));
        }
    }

    /// <summary>CRF/质量模式：各编码器对应私有小项（等价 CLI -crf / -qp / -global_quality）。</summary>
    private static void ApplyQualityMode(AVCodecContext* enc, VideoTranscodeOptions o, string encoderName)
    {
        string crf = o.Crf.ToString(System.Globalization.CultureInfo.InvariantCulture);
        switch (encoderName)
        {
            case "libx264":
            case "libx265":
            case "libsvtav1":
            case "libaom-av1":
            case "libvpx":
            case "libvpx-vp9":
                TrySetOpt(enc->priv_data, "crf", crf);
                break;
            case "mpeg4":
                enc->flags |= ffmpeg.AV_CODEC_FLAG_QSCALE;
                enc->global_quality = ffmpeg.FF_QP2LAMBDA * Math.Clamp(o.Crf / 5, 1, 31);
                break;
            case "h264_nvenc":
            case "hevc_nvenc":
            case "av1_nvenc":
                TrySetOpt(enc->priv_data, "rc", "constqp");
                TrySetOpt(enc->priv_data, "constqp", crf);
                break;
            case "h264_qsv":
            case "hevc_qsv":
            case "av1_qsv":
                TrySetOpt(enc->priv_data, "global_quality", crf);
                break;
            case "h264_amf":
            case "hevc_amf":
            case "av1_amf":
                TrySetOpt(enc->priv_data, "qp_i", crf);
                TrySetOpt(enc->priv_data, "qp_p", crf);
                break;
            default:
                if (encoderName.EndsWith("_vaapi", StringComparison.Ordinal))
                {
                    enc->flags |= ffmpeg.AV_CODEC_FLAG_QSCALE;
                    enc->global_quality = o.Crf;
                }
                break;
        }
    }

    private static void ApplyBitrateMode(AVCodecContext* enc, VideoTranscodeOptions o, string encoderName)
    {
        enc->bit_rate = Math.Max(16, o.VideoBitrateKbps) * 1000L;
        if (o.VideoCodec is VideoCodec.H264 or VideoCodec.H265)
        {
            enc->rc_max_rate = enc->bit_rate;
            enc->rc_buffer_size = (int)Math.Min(int.MaxValue, enc->bit_rate * 2);
        }
        // aom/svt 码率模式下避免遗留 crf 私有项（新 ctx 本就无值，占位保持结构清晰）
        _ = encoderName;
    }

    private static void ApplyEncoderPreset(AVCodecContext* enc, VideoTranscodeOptions o, string encoderName)
    {
        switch (encoderName)
        {
            case "libx264":
            case "libx265":
                TrySetOpt(enc->priv_data, "preset", PresetName(o.Preset));
                break;
            case "libsvtav1":
                // svt 的 preset 是速度档数字（越大越快）
                TrySetOpt(enc->priv_data, "preset", o.Preset switch
                {
                    PresetLevel.Ultrafast => "10",
                    PresetLevel.Superfast => "9",
                    PresetLevel.Veryfast => "8",
                    PresetLevel.Faster => "7",
                    PresetLevel.Fast => "6",
                    PresetLevel.Medium => "5",
                    PresetLevel.Slow => "4",
                    PresetLevel.Slower => "3",
                    PresetLevel.Veryslow => "2",
                    _ => "1"
                });
                break;
            case "libaom-av1":
                TrySetOpt(enc->priv_data, "cpu-used", o.Preset switch
                {
                    PresetLevel.Ultrafast or PresetLevel.Superfast => "8",
                    PresetLevel.Veryfast => "7",
                    PresetLevel.Faster => "6",
                    PresetLevel.Fast => "5",
                    PresetLevel.Medium => "4",
                    PresetLevel.Slow => "3",
                    PresetLevel.Slower => "2",
                    _ => "1"
                });
                TrySetOpt(enc->priv_data, "usage", "goodq");
                break;
            case "h264_nvenc":
            case "hevc_nvenc":
            case "av1_nvenc":
                TrySetOpt(enc->priv_data, "preset", o.Preset switch
                {
                    PresetLevel.Ultrafast => "p1",
                    PresetLevel.Superfast => "p2",
                    PresetLevel.Veryfast => "p3",
                    PresetLevel.Faster or PresetLevel.Fast => "p4",
                    PresetLevel.Medium => "p5",
                    PresetLevel.Slow or PresetLevel.Slower => "p6",
                    _ => "p7"
                });
                break;
            case "h264_qsv":
            case "hevc_qsv":
            case "av1_qsv":
                TrySetOpt(enc->priv_data, "preset", o.Preset switch
                {
                    PresetLevel.Ultrafast or PresetLevel.Superfast or PresetLevel.Veryfast => "veryfast",
                    PresetLevel.Faster or PresetLevel.Fast => "fast",
                    PresetLevel.Medium => "medium",
                    _ => "slow"
                });
                break;
            case "h264_amf":
            case "hevc_amf":
            case "av1_amf":
                TrySetOpt(enc->priv_data, "quality", o.Preset switch
                {
                    PresetLevel.Ultrafast or PresetLevel.Superfast or PresetLevel.Veryfast => "speed",
                    PresetLevel.Faster or PresetLevel.Fast or PresetLevel.Medium => "balanced",
                    _ => "quality"
                });
                break;
        }
    }

    private static string PresetName(PresetLevel p) => p switch
    {
        PresetLevel.Ultrafast => "ultrafast",
        PresetLevel.Superfast => "superfast",
        PresetLevel.Veryfast => "veryfast",
        PresetLevel.Faster => "faster",
        PresetLevel.Fast => "fast",
        PresetLevel.Medium => "medium",
        PresetLevel.Slow => "slow",
        PresetLevel.Slower => "slower",
        PresetLevel.Veryslow => "veryslow",
        PresetLevel.Placebo => "placebo",
        _ => "medium"
    };

    private static bool TrySetOpt(void* obj, string name, string value)
        => obj != null && ffmpeg.av_opt_set(obj, name, value, 0) >= 0;

    // ── 音频管线（参考 FFmpegAudioConverter：swr 重采样 + 定长供帧器）──

    private static AVCodecContext* SetupAudioEncoder(AVFormatContext* ofmt, AVCodecContext* aDec, VideoTranscodeOptions o,
        out AVStream* outStream, out SwrContext* swr)
    {
        (AVCodecID codecId, AVSampleFormat fmt) map = o.AudioCodec switch
        {
            AudioCodec.Aac => (AVCodecID.AV_CODEC_ID_AAC, AVSampleFormat.AV_SAMPLE_FMT_FLTP),
            AudioCodec.Mp3 => (AVCodecID.AV_CODEC_ID_MP3, AVSampleFormat.AV_SAMPLE_FMT_S32P),
            AudioCodec.Opus => (AVCodecID.AV_CODEC_ID_OPUS, AVSampleFormat.AV_SAMPLE_FMT_FLTP),
            AudioCodec.Vorbis => (AVCodecID.AV_CODEC_ID_VORBIS, AVSampleFormat.AV_SAMPLE_FMT_FLTP),
            AudioCodec.Flac => (AVCodecID.AV_CODEC_ID_FLAC, AVSampleFormat.AV_SAMPLE_FMT_S32),
            AudioCodec.Ac3 => (AVCodecID.AV_CODEC_ID_AC3, AVSampleFormat.AV_SAMPLE_FMT_FLTP),
            // Copy 由 ConvertOnce 的直通分支处理，None 根本不会创建音频链路；到达这里说明调用方绕过了守卫
            AudioCodec.Copy or AudioCodec.None => throw new InvalidOperationException(LocalizationRegistry.Get("VideoTranscode.Msg_CopyConflictingOptions")),
            _ => (AVCodecID.AV_CODEC_ID_AAC, AVSampleFormat.AV_SAMPLE_FMT_FLTP)
        };

        int inRate = aDec->sample_rate != 0 ? aDec->sample_rate : 48000;
        int outRate = inRate;
        if (map.codecId == AVCodecID.AV_CODEC_ID_OPUS)
        {
            // Opus 只工作在 8/12/16/24/48 kHz
            int best = OpusRates[0];
            foreach (int r in OpusRates)
                if (Math.Abs(r - outRate) < Math.Abs(best - outRate)) best = r;
            outRate = best;
        }

        AVCodec* codec = ffmpeg.avcodec_find_encoder(map.codecId);
        if (codec == null) throw new InvalidOperationException(LocalizationRegistry.Get("VideoTranscode.Msg_EncoderUnavailable", map.codecId));
        AVCodecContext* enc = ffmpeg.avcodec_alloc_context3(codec);
        if (enc == null) throw new OutOfMemoryException();
        SwrContext* swrCtx = null;
        try
        {
            enc->sample_fmt = FfmpegAudio.AlignSampleFormat(enc, codec, map.fmt);
            enc->sample_rate = FfmpegAudio.SnapRateToEncoder(enc, codec, outRate);
            enc->bit_rate = map.codecId == AVCodecID.AV_CODEC_ID_FLAC
                ? 0 : Math.Max(16, o.AudioBitrateKbps) * 1000L;
            FfmpegAudio.SetEncoderChannelLayout(enc, codec, aDec);
            if (map.codecId == AVCodecID.AV_CODEC_ID_FLAC)
            {
                enc->bits_per_raw_sample = aDec->bits_per_raw_sample >= 24 ? 24 : 16;
                enc->compression_level = 8;
            }
            if ((ofmt->oformat->flags & ffmpeg.AVFMT_GLOBALHEADER) != 0)
                enc->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;

            FfmpegFile.Check(ffmpeg.avcodec_open2(enc, codec, null), $"avcodec_open2/{map.codecId}");
            outStream = ffmpeg.avformat_new_stream(ofmt, null);
            if (outStream == null) throw new OutOfMemoryException();
            outStream->time_base = new AVRational { num = 1, den = enc->sample_rate };
            FfmpegFile.Check(ffmpeg.avcodec_parameters_from_context(outStream->codecpar, enc), "avcodec_parameters_from_context");

            FfmpegFile.Check(ffmpeg.swr_alloc_set_opts2(&swrCtx,
                &enc->ch_layout, enc->sample_fmt, enc->sample_rate,
                &aDec->ch_layout, aDec->sample_fmt, aDec->sample_rate, 0, null), "swr_alloc_set_opts2");
            if (swrCtx == null) throw new OutOfMemoryException();
            FfmpegFile.Check(ffmpeg.swr_init(swrCtx), "swr_init");
            swr = swrCtx;
            return enc;
        }
        catch
        {
            // 构造完成前，上层 finally 尚未接管这两个上下文。
            if (swrCtx != null) ffmpeg.swr_free(&swrCtx);
            ffmpeg.avcodec_free_context(&enc);
            throw;
        }
    }

    private static void ConvertAudioFrame(AVFrame* decFrame, AVFrame* swrFrame, AVCodecContext* aEnc, SwrContext* swr,
        AudioFrameFeeder feeder, double gainDb)
    {
        ffmpeg.av_frame_unref(swrFrame);
        swrFrame->format = (int)aEnc->sample_fmt;
        swrFrame->sample_rate = aEnc->sample_rate;
        FfmpegFile.Check(ffmpeg.av_channel_layout_copy(&swrFrame->ch_layout, &aEnc->ch_layout), "av_channel_layout_copy");
        int ret = ffmpeg.swr_convert_frame(swr, swrFrame, decFrame);
        FfmpegFile.Check(ret, "swr_convert_frame");
        if (swrFrame->nb_samples == 0) return;
        if (Math.Abs(gainDb) > 0.01) ApplyGain(swrFrame, Math.Pow(10, gainDb / 20.0));
        feeder.Push(swrFrame);
    }

    private static void FlushSwr(SwrContext* swr, AVFrame* swrFrame, AVCodecContext* aEnc,
        AudioFrameFeeder feeder, double gainDb)
    {
        while (true)
        {
            ffmpeg.av_frame_unref(swrFrame);
            swrFrame->format = (int)aEnc->sample_fmt;
            swrFrame->sample_rate = aEnc->sample_rate;
            FfmpegFile.Check(ffmpeg.av_channel_layout_copy(&swrFrame->ch_layout, &aEnc->ch_layout), "av_channel_layout_copy");
            int ret = ffmpeg.swr_convert_frame(swr, swrFrame, null);
            FfmpegFile.Check(ret, "swr_convert_frame/flush");
            if (swrFrame->nb_samples == 0) break;
            if (Math.Abs(gainDb) > 0.01) ApplyGain(swrFrame, Math.Pow(10, gainDb / 20.0));
            feeder.Push(swrFrame);
            if (ffmpeg.swr_get_out_samples(swr, 0) <= 0) break;
        }
    }

    /// <summary>浮点/整型采样域线性增益（整型域做钳位）。</summary>
    private static void ApplyGain(AVFrame* frame, double linear)
    {
        int channels = frame->ch_layout.nb_channels;
        switch ((AVSampleFormat)frame->format)
        {
            case AVSampleFormat.AV_SAMPLE_FMT_FLT:
            {
                float* p = (float*)frame->data[0];
                int n = frame->nb_samples * channels;
                for (int i = 0; i < n; i++) p[i] = (float)(p[i] * linear);
                break;
            }
            case AVSampleFormat.AV_SAMPLE_FMT_FLTP:
            {
                for (int ch = 0; ch < channels; ch++)
                {
                    float* p = (float*)frame->extended_data[ch];
                    for (int i = 0; i < frame->nb_samples; i++) p[i] = (float)(p[i] * linear);
                }
                break;
            }
            case AVSampleFormat.AV_SAMPLE_FMT_S32:
            case AVSampleFormat.AV_SAMPLE_FMT_S32P:
            {
                bool planar = (AVSampleFormat)frame->format == AVSampleFormat.AV_SAMPLE_FMT_S32P;
                int planes = planar ? channels : 1;
                int perPlane = planar ? frame->nb_samples : frame->nb_samples * channels;
                for (int p = 0; p < planes; p++)
                {
                    int* d = (int*)frame->extended_data[p];
                    for (int i = 0; i < perPlane; i++)
                    {
                        double v = d[i] * linear;
                        d[i] = (int)Math.Clamp(v, int.MinValue, int.MaxValue);
                    }
                }
                break;
            }
            case AVSampleFormat.AV_SAMPLE_FMT_S16:
            case AVSampleFormat.AV_SAMPLE_FMT_S16P:
            {
                bool planar = (AVSampleFormat)frame->format == AVSampleFormat.AV_SAMPLE_FMT_S16P;
                int planes = planar ? channels : 1;
                int perPlane = planar ? frame->nb_samples : frame->nb_samples * channels;
                for (int p = 0; p < planes; p++)
                {
                    short* d = (short*)frame->extended_data[p];
                    for (int i = 0; i < perPlane; i++)
                    {
                        double v = d[i] * linear;
                        d[i] = (short)Math.Clamp(v, short.MinValue, short.MaxValue);
                    }
                }
                break;
            }
        }
    }

    /// <summary>
    /// 目标像素格式对齐编码器支持表：444 透传目标在 mpeg4/SVT-AV1/VP8 或显式 baseline/main/high
    /// profile 下不可用，逐级回落（想要格式 → yuv420p → 支持表首项）。
    /// </summary>
    private static string? AlignTargetPixFmt(AVCodec* codec, VideoTranscodeOptions o, string? sourcePixFmt, bool hdr = false)
    {
        string? want = hdr ? o.HardwareBackend == HardwareBackend.Software ? "yuv420p10le" : "p010le" : PickTargetPixFmt(o, sourcePixFmt);
        if (want == null) return null;
        AVPixelFormat wantFmt = ffmpeg.av_get_pix_fmt(want);

        void* cfg = null;
        int cnt = 0;
        int ret = ffmpeg.avcodec_get_supported_config(null, codec, AVCodecConfig.AV_CODEC_CONFIG_PIX_FORMAT, 0, &cfg, &cnt);
        if (ret < 0 || cfg == null || cnt <= 0) return want;
        AVPixelFormat* fmts = (AVPixelFormat*)cfg;

        bool hasWant = false, has420 = false;
        for (int i = 0; i < cnt; i++)
        {
            if (fmts[i] == wantFmt) hasWant = true;
            if (fmts[i] == AVPixelFormat.AV_PIX_FMT_YUV420P) has420 = true;
        }
        // baseline/main/high 等显式 profile 仅支持 420（422/444/10bit 需专门 profile 名），
        // 须在命中想要格式之前生效：444 源 + "high" 会让 x264 直接拒绝
        string prof = o.Profile ?? "";
        bool restrict420 = prof.Length > 0
            && !prof.Contains("422", StringComparison.OrdinalIgnoreCase)
            && !prof.Contains("444", StringComparison.OrdinalIgnoreCase)
            && !prof.Contains("10", StringComparison.Ordinal);
        if (hdr)
        {
            // HDR must never fall through to the existing 8-bit compatibility fallback.
            if (!hasWant || (restrict420 && o.VideoCodec is VideoCodec.H264 or VideoCodec.H265))
                throw new InvalidOperationException(LocalizationRegistry.Get("VideoTranscode.Msg_HdrCodecUnsupported"));
            return want;
        }
        if (restrict420 && has420) return "yuv420p";

        if (hasWant) return want;
        if (has420) return "yuv420p";
        string? n = ffmpeg.av_get_pix_fmt_name(fmts[0]);
        return string.IsNullOrEmpty(n) ? want : n;
    }

    // ══════════════════════════════ 滤镜串（与旧 CLI 参数构造等价）══════════════════════════════

    private static string BuildFilterDescription(VideoTranscodeOptions o, string? targetPixFmt, string? colorFilters = null)
    {
        if (o.Container == VideoContainer.Gif)
        {
            string fps = (o.GifFps > 0 ? o.GifFps : 15).ToString(System.Globalization.CultureInfo.InvariantCulture);
            string width = (o.GifWidth > 0 ? o.GifWidth : 480).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var parts = new List<string>();
            if (o.InterpolationMode == VideoInterpolationMode.None) parts.Add($"fps={fps}");
            parts.Add($"scale={width}:-1:flags=lanczos");
            if (!string.IsNullOrEmpty(colorFilters)) parts.Insert(0, colorFilters);
            if (o.CropEnabled) parts.Add($"crop=iw-{o.CropLeft + o.CropRight}:ih-{o.CropTop + o.CropBottom}:{o.CropLeft}:{o.CropTop}");
            if (o.Deinterlace != DeinterlaceMode.None) parts.Add(o.Deinterlace == DeinterlaceMode.Bwdif ? "bwdif" : "yadif");
            if (o.Denoise != DenoiseMode.None) parts.Add(GetDenoiseFilter(o.Denoise));
            string dither = o.GifDither switch
            {
                GifDither.None => "none",
                GifDither.Bayer => "bayer:bayer_scale=5",
                GifDither.FloydSteinberg => "floyd_steinberg",
                GifDither.Sierpinski => "sierra2_4a",
                _ => "bayer:bayer_scale=5"
            };
            string stats = o.GifStatsMode == "single" ? "single" : "diff";
            string baseFilters = string.Join(",", parts);
            return $"{baseFilters},split[s0][s1];[s0]palettegen=max_colors={o.GifMaxColors}:stats_mode={stats}[p];[s1][p]paletteuse=dither={dither}";
        }

        var filters = new List<string>();
        if (!string.IsNullOrEmpty(colorFilters)) filters.Add(colorFilters);
        if (o.CropEnabled)
            filters.Add($"crop=iw-{o.CropLeft + o.CropRight}:ih-{o.CropTop + o.CropBottom}:{o.CropLeft}:{o.CropTop}");
        if (o.Deinterlace != DeinterlaceMode.None)
            filters.Add(o.Deinterlace == DeinterlaceMode.Bwdif ? "bwdif" : "yadif");
        if (o.FpsMode == FpsMode.Peak)
        {
            // 以首帧为原点，每个时间窗只保留第一帧。允许半个源时钟刻度的量化误差。
            string rate = o.FpsValue.ToString(System.Globalization.CultureInfo.InvariantCulture);
            string bucket = $"(pts-start_pts+0.5)*TB*{rate}";
            string previous = $"(prev_selected_pts-start_pts+0.5)*TB*{rate}";
            filters.Add($"select='isnan(prev_selected_pts)+gt(floor({bucket}),floor({previous}))'");
        }
        if (o.Denoise != DenoiseMode.None)
            filters.Add(GetDenoiseFilter(o.Denoise));
        if (o.ScaleMode != ScaleMode.None)
            filters.Add(BuildScaleFilter(o));
        if (o.FpsMode == FpsMode.Fixed)
            filters.Add($"fps={o.FpsValue.ToString(System.Globalization.CultureInfo.InvariantCulture)}");

        if (IsVaapiBackend(o.HardwareBackend))
        {
            filters.Add($"format={targetPixFmt ?? "nv12"}");
            filters.Add("hwupload");
        }
        else
        {
            if (targetPixFmt != null) filters.Add($"format={targetPixFmt}");
        }

        return filters.Count > 0 ? string.Join(",", filters) : "null";
    }

    private static string BuildScaleFilter(VideoTranscodeOptions o)
    {
        return o.ScaleMode switch
        {
            // force_divisible_by=2：等比缩到奇数高度会让 yuv420p 编码器打开失败（100x75 → x264 报错）
            ScaleMode.FitWithin => $"scale=w={o.ScaleWidth}:h={o.ScaleHeight}:force_original_aspect_ratio=decrease:force_divisible_by=2:eval=frame:flags=lanczos",
            ScaleMode.Exact => $"scale={o.ScaleWidth}:{o.ScaleHeight}:flags=lanczos",
            ScaleMode.Width => $"scale={o.ScaleWidth}:-2:flags=lanczos",
            ScaleMode.Height => $"scale=-2:{o.ScaleHeight}:flags=lanczos",
            _ => $"scale={o.ScaleWidth}:{o.ScaleHeight}:flags=lanczos"
        };
    }

    private static string GetDenoiseFilter(DenoiseMode m) => m switch
    {
        DenoiseMode.Hqdn3dLight => "hqdn3d=4:3:6:4.5",
        DenoiseMode.Hqdn3dMedium => "hqdn3d=8:6:8:6",
        DenoiseMode.Hqdn3dStrong => "hqdn3d=12:8:12:8",
        _ => "hqdn3d"
    };

    // ══════════════════════════════ 编码器/封装器映射 ══════════════════════════════

    private static string GetMuxerName(VideoContainer c) => c switch
    {
        VideoContainer.Mp4 => "mp4",
        VideoContainer.Mkv => "matroska",
        VideoContainer.Mov => "mov",
        VideoContainer.Avi => "avi",
        VideoContainer.Gif => "gif",
        _ => "mp4"
    };

    internal static bool IsVaapiBackend(HardwareBackend hw)
        => (hw == HardwareBackend.Intel || hw == HardwareBackend.Amd) && !OperatingSystem.IsWindows();

    /// <summary>与旧 MapVideoCodec/MapHardwareEncoder 相同的映射，产出 avcodec_find_encoder_by_name 名称。</summary>
    internal static string MapVideoEncoderName(VideoTranscodeOptions o)
    {
        if (o.Container == VideoContainer.Gif) return "gif";
        if (o.HardwareBackend != HardwareBackend.Software)
        {
            bool vaapi = IsVaapiBackend(o.HardwareBackend);
            string? hw = (o.VideoCodec, o.HardwareBackend, vaapi) switch
            {
                (VideoCodec.H264, HardwareBackend.Nvidia, _) => "h264_nvenc",
                (VideoCodec.H265, HardwareBackend.Nvidia, _) => "hevc_nvenc",
                (VideoCodec.Av1Aom, HardwareBackend.Nvidia, _) => "av1_nvenc",
                (VideoCodec.Av1Svt, HardwareBackend.Nvidia, _) => "av1_nvenc",
                (VideoCodec.H264, HardwareBackend.Intel, false) => "h264_qsv",
                (VideoCodec.H265, HardwareBackend.Intel, false) => "hevc_qsv",
                (VideoCodec.Av1Aom, HardwareBackend.Intel, false) => "av1_qsv",
                (VideoCodec.Av1Svt, HardwareBackend.Intel, false) => "av1_qsv",
                (VideoCodec.H264, HardwareBackend.Amd, false) => "h264_amf",
                (VideoCodec.H265, HardwareBackend.Amd, false) => "hevc_amf",
                (VideoCodec.Av1Aom, HardwareBackend.Amd, false) => "av1_amf",
                (VideoCodec.Av1Svt, HardwareBackend.Amd, false) => "av1_amf",
                (VideoCodec.H264, _, true) => "h264_vaapi",
                (VideoCodec.H265, _, true) => "hevc_vaapi",
                (VideoCodec.Av1Aom, _, true) => "av1_vaapi",
                (VideoCodec.Av1Svt, _, true) => "av1_vaapi",
                (VideoCodec.Vp8, _, true) => "vp8_vaapi",
                (VideoCodec.Vp9, _, true) => "vp9_vaapi",
                _ => null
            };
            if (hw != null) return hw;
        }
        return o.VideoCodec switch
        {
            VideoCodec.H264 => "libx264",
            VideoCodec.H265 => "libx265",
            VideoCodec.Av1Aom => "libaom-av1",
            VideoCodec.Av1Svt => "libsvtav1",
            VideoCodec.Vp8 => "libvpx",
            VideoCodec.Vp9 => "libvpx-vp9",
            VideoCodec.Mpeg4 => "mpeg4",
            VideoCodec.Gif => "gif",
            // Copy 由 ConvertOnce 的直通分支处理；到达这里说明调用方绕过了守卫
            VideoCodec.Copy => throw new InvalidOperationException(LocalizationRegistry.Get("VideoTranscode.Msg_CopyConflictingOptions")),
            _ => "libx264"
        };
    }

    // ══════════════════════════════ 源像素格式 → 目标（10bit/422/444 透传，逻辑与旧版一致）══════════════════════════════

    private static (int W, int H, int Depth) ParsePixFmt(string pixFmt)
    {
        string s = pixFmt.Trim().ToLowerInvariant();
        int paren = s.IndexOf('(');
        if (paren >= 0) s = s.Substring(0, paren).Trim();
        return s switch
        {
            "yuv420p" => (1, 1, 8),
            "yuvj420p" => (1, 1, 8),
            "yuv420p10le" => (1, 1, 10),
            "yuv420p10be" => (1, 1, 10),
            "yuv420p12le" => (1, 1, 12),
            "yuv420p12be" => (1, 1, 12),
            "yuv420p16le" => (1, 1, 12),
            "yuv422p" => (1, 0, 8),
            "yuvj422p" => (1, 0, 8),
            "yuv422p10le" => (1, 0, 10),
            "yuv422p10be" => (1, 0, 10),
            "yuv422p12le" => (1, 0, 12),
            "yuv444p" => (0, 0, 8),
            "yuvj444p" => (0, 0, 8),
            "yuv444p10le" => (0, 0, 10),
            "yuv444p10be" => (0, 0, 10),
            "yuv444p12le" => (0, 0, 12),
            "nv12" => (1, 1, 8),
            "nv21" => (1, 1, 8),
            "p010le" => (1, 1, 10),
            "p010be" => (1, 1, 10),
            "p012le" => (1, 1, 12),
            "yuyv422" => (1, 0, 8),
            "y210le" => (1, 0, 10),
            "y212le" => (1, 0, 12),
            "vuya" => (0, 0, 8),
            "gbrp" => (0, 0, 8),
            "gbrp10le" => (0, 0, 10),
            "gbrp12le" => (0, 0, 12),
            "rgb24" => (0, 0, 8),
            "bgr24" => (0, 0, 8),
            "rgba" => (0, 0, 8),
            "bgra" => (0, 0, 8),
            _ => (1, 1, 8)
        };
    }

    private static string? PlanarPixFmtName(int w, int h, int d) => (w, h, d) switch
    {
        (1, 1, 8) => "yuv420p",
        (1, 1, 10) => "yuv420p10le",
        (1, 1, 12) => "yuv420p12le",
        (1, 0, 8) => "yuv422p",
        (1, 0, 10) => "yuv422p10le",
        (1, 0, 12) => "yuv422p12le",
        (0, 0, 8) => "yuv444p",
        (0, 0, 10) => "yuv444p10le",
        (0, 0, 12) => "yuv444p12le",
        _ => null
    };

    private static string? PickTargetPixFmt(VideoTranscodeOptions o, string? sourcePixFmt)
    {
        if (o.Container == VideoContainer.Gif) return null;
        if (IsVaapiBackend(o.HardwareBackend)) return null; // vaapi 经 format=nv12,hwupload
        if (string.IsNullOrWhiteSpace(sourcePixFmt)) return "yuv420p";

        var (srcW, srcH, srcDepth) = ParsePixFmt(sourcePixFmt);
        if (srcDepth < 8) srcDepth = 8;

        // QSV 系统内存路径（与旧版阶梯一致）
        if (o.HardwareBackend == HardwareBackend.Intel && OperatingSystem.IsWindows())
        {
            if (o.VideoCodec == VideoCodec.H265)
            {
                if (srcW == 1 && srcH == 0)
                {
                    if (srcDepth >= 10) return "y210le";
                    return "yuyv422";
                }
                if (srcDepth >= 10) return "p010le";
                return "nv12";
            }
            return "nv12";
        }

        bool allowHighDepth = o.VideoCodec != VideoCodec.H264;
        var depths = new List<int>();
        foreach (int d in new[] { srcDepth, 10, 8 })
            if (d <= srcDepth && !depths.Contains(d)) depths.Add(d);
        var chromas = new List<(int W, int H)> { (srcW, srcH) };
        if (srcW != 1 || srcH != 1) chromas.Add((1, 1));

        foreach ((int w, int h) in chromas)
        {
            foreach (int d in depths)
            {
                if (!allowHighDepth && d > 8) continue;
                string? name = PlanarPixFmtName(w, h, d);
                if (name != null) return name;
            }
        }
        return "yuv420p";
    }

    // ══════════════════════════════ 杂项 ══════════════════════════════

    /// <summary>每次两通编码独占统计文件及其伴随文件，避免 x265 在进程工作目录使用同名日志。</summary>
    private sealed class TwoPassFiles : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("fancytool-2pass-");
        public string Stats => Path.Combine(_directory.FullName, "stats");
        public string Output => Path.Combine(_directory.FullName, "pass1.tmp");

        public void Dispose()
        {
            // 只清理本次私有目录中的文件，禁止递归进入未知子目录。
            try
            {
                foreach (var file in _directory.EnumerateFiles())
                {
                    try { file.Delete(); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    { Serilog.Log.Warning(error, "清理两通编码临时文件失败 {Path}", file.FullName); }
                }
                _directory.Delete();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { Serilog.Log.Warning(error, "清理两通编码临时目录失败 {Directory}", _directory.FullName); }
        }
    }

    private sealed class ScaledProgress : IConcatProgress
    {
        private readonly IProgress<double>? _inner;
        private readonly double _offset;
        private readonly double _scale;
        public ScaledProgress(IProgress<double>? inner, double offset, double scale) { _inner = inner; _offset = offset; _scale = scale; }
        public void Report(double value) => _inner?.Report(_offset + value * _scale);
        public void BeginSegment(int index, double start, double duration) =>
            (_inner as IConcatProgress)?.BeginSegment(index, _offset + start * _scale, duration * _scale);
    }
}
