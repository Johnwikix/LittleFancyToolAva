using System.Globalization;
using System.Runtime.InteropServices;
using FancyToolAva.Utils;
using FancyToolAva.Models;
using FancyToolAva.Services;
using SkiaSharp;

namespace FancyToolAva.Cli.Commands;

internal static class VideoCommands
{
    public static void Register(Dictionary<string, Func<CliContext, Task<int>>> map)
    {
        map["video probe"] = ProbeAsync;
        map["video preview"] = PreviewAsync;
        map["video transcode"] = ctx => TranscodeAsync(ctx, concat: false);
        map["video concat"] = ctx => TranscodeAsync(ctx, concat: true);
    }

    private static async Task<int> ProbeAsync(CliContext ctx)
    {
        string input = ctx.Args.Require("--input", ctx.Zh ? "需要 -i/--input。" : "-i/--input is required.");
        if (!File.Exists(input)) throw new FileNotFoundException(null, input);
        var service = ctx.Get<IVideoTranscodeService>();
        VideoProbeInfo? probe = await service.ProbeAsync(input, ctx.CancellationToken).ConfigureAwait(false);
        if (probe is null) throw new InvalidOperationException(ctx.Zh ? "找不到媒体流。" : "No media streams were found.");
        if (ctx.Json)
        {
            ctx.WriteJson(new
            {
                filePath = probe.FilePath,
                durationMs = probe.DurationMs,
                width = probe.Width,
                height = probe.Height,
                fps = probe.Fps,
                videoCodec = probe.VideoCodec,
                audioCodec = probe.AudioCodec,
                container = probe.Container,
                bitRate = probe.BitRate,
                hasVideo = probe.HasVideo,
                hasAudio = probe.HasAudio,
                frameCount = probe.FrameCount,
                pixelFormat = probe.PixelFormat,
                bitDepth = probe.BitDepth,
                colorPrimaries = probe.ColorPrimaries,
                colorTransfer = probe.ColorTransfer,
                colorSpace = probe.ColorSpace,
                colorRange = probe.ColorRange,
                isHdr = probe.IsHdr,
            });
        }
        else
        {
            ctx.WriteResult(probe.Display);
        }
        return 0;
    }

    private static async Task<int> PreviewAsync(CliContext ctx)
    {
        string input = ctx.Args.Require("--input", ctx.Zh ? "需要 -i/--input。" : "-i/--input is required.");
        string output = ctx.Args.Require("--out", ctx.Zh ? "需要 -o/--out。" : "-o/--out is required.");
        double at = ctx.Args.GetDouble("--at", 0);
        if (at < 0) throw new CliUsageException(ctx.Zh ? "--at 不能小于零。" : "--at cannot be negative.");
        ctx.PrepareOutput(output);
        if (!File.Exists(input)) throw new FileNotFoundException(null, input);
        var service = ctx.Get<IVideoTranscodeService>();
        VideoPreviewFrame? frame = await service.GetPreviewAsync(input, at, ctx.CancellationToken).ConfigureAwait(false);
        if (frame is null) throw new InvalidOperationException(ctx.Zh ? "此位置没有可用的画面。" : "No frame is available at the requested position.");
        var info = new SKImageInfo(frame.Width, frame.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var bitmap = new SKBitmap(info);
        if (frame.Pixels.Length != bitmap.ByteCount || bitmap.GetPixels() == IntPtr.Zero)
            throw new InvalidDataException(ctx.Zh ? "预览缓冲区尺寸不匹配。" : "Invalid preview buffer size.");
        Marshal.Copy(frame.Pixels, 0, bitmap.GetPixels(), frame.Pixels.Length);
        using SKImage image = SKImage.FromBitmap(bitmap);
        using SKData data = image.Encode(SKEncodedImageFormat.Png, 100);
        await ctx.WriteFileAsync(output, data.ToArray()).ConfigureAwait(false);
        if (ctx.Json) ctx.WriteJson(new { input, output, width = frame.Width, height = frame.Height, positionSeconds = frame.PositionSeconds });
        else ctx.WriteResult(output);
        return 0;
    }

    private static async Task<int> TranscodeAsync(CliContext ctx, bool concat)
    {
        if (!concat)
        {
            var batch = new CliBatch(ctx, BatchInputFormats.Video);
            VideoTranscodeOptions options = BuildOptions(ctx, batch.Output ?? "out.mp4", concat: false);
            options.OverwriteOutput = batch.Overwrite;
            if (options.SuperResolutionEnabled || options.InterpolationMode == VideoInterpolationMode.Rife)
                ctx.LoadModelPreferences();
            var service = ctx.Get<IVideoTranscodeService>();
            string extension = ContainerExtension(options.Container);
            return await batch.RunAsync(input => Path.ChangeExtension(input, extension),
                (input, target, progress) => service.TranscodeAsync(input, target, options, progress, ctx.CancellationToken))
                .ConfigureAwait(false);
        }

        string output = ctx.Args.Require("--out", ctx.Zh ? "需要 -o/--out。" : "-o/--out is required.");
        VideoTranscodeOptions concatOptions = BuildOptions(ctx, output, concat: true);
        concatOptions.OverwriteOutput = ctx.Force;
        List<VideoConcatSegment> segments = ParseSegments(ctx);
        foreach (var segment in segments)
        {
            if (!File.Exists(segment.FilePath)) throw new FileNotFoundException(null, segment.FilePath);
            AtomicOutputFile.EnsureDifferentPaths(segment.FilePath, output);
        }
        ctx.PrepareOutput(output);
        var concatService = ctx.Get<IVideoTranscodeService>();
        await concatService.ConcatTranscodeAsync(segments, Path.GetFullPath(output), concatOptions,
            ctx.ProgressReporter, ctx.CancellationToken).ConfigureAwait(false);
        ctx.ProgressDone();
        if (ctx.Json)
            ctx.WriteJson(new { output, segments = segments.Select(s => new { s.FilePath, s.LoopCount, s.TrimStartSeconds, s.TrimEndSeconds }) });
        else
            ctx.WriteResult(output);
        return 0;
    }

    private static string ContainerExtension(VideoContainer container) => container switch
    {
        VideoContainer.Mkv => ".mkv",
        VideoContainer.Mov => ".mov",
        VideoContainer.Avi => ".avi",
        VideoContainer.Gif => ".gif",
        _ => ".mp4",
    };

    private static VideoTranscodeOptions BuildOptions(CliContext ctx, string output, bool concat)
    {
        VideoContainer container = ParseContainer(ctx, output);
        VideoCodec videoCodec = ParseVideoCodec(ctx, container);
        AudioCodec audioCodec = ParseAudioCodec(ctx, container);
        bool bitrateRequested = ctx.Args.Has("--video-bitrate") || ctx.Args.GetBool("--two-pass");
        string scaleMode = (ctx.Args.Has("--scale-width"), ctx.Args.Has("--scale-height")) switch
        {
            (true, true) => "fit",
            (true, false) => "width",
            (false, true) => "height",
            _ => "none",
        };
        var options = new VideoTranscodeOptions
        {
            Container = container,
            VideoCodec = videoCodec,
            AudioCodec = audioCodec,
            RateControl = ctx.Args.GetChoice("--rate-control", bitrateRequested ? "bitrate" : "crf", "crf", "bitrate") == "bitrate"
                ? RateControlMode.Bitrate : RateControlMode.Crf,
            Crf = ctx.Args.GetInt("--crf", 23),
            VideoBitrateKbps = ctx.Args.GetInt("--video-bitrate", 2500),
            TwoPassEnabled = ctx.Args.GetBool("--two-pass"),
            AudioBitrateKbps = ctx.Args.GetInt("--audio-bitrate", 128),
            Preset = ParsePreset(ctx),
            HardwareBackend = ctx.Args.GetChoice("--hardware", "software", "software", "nvidia", "intel", "amd") switch
            {
                "nvidia" => HardwareBackend.Nvidia,
                "intel" => HardwareBackend.Intel,
                "amd" => HardwareBackend.Amd,
                _ => HardwareBackend.Software,
            },
            Profile = ctx.Args.Get("--profile") ?? string.Empty,
            Level = ctx.Args.Get("--level") ?? string.Empty,
            AudioGainDb = ctx.Args.GetDouble("--audio-gain", 0),
            ScaleMode = ctx.Args.GetChoice("--scale-mode", scaleMode, "none", "fit", "exact", "width", "height") switch
            {
                "fit" => ScaleMode.FitWithin,
                "exact" => ScaleMode.Exact,
                "width" => ScaleMode.Width,
                "height" => ScaleMode.Height,
                _ => ScaleMode.None,
            },
            ScaleWidth = ctx.Args.GetInt("--scale-width", 1920),
            ScaleHeight = ctx.Args.GetInt("--scale-height", 1080),
            KeepAspect = !ctx.Args.GetBool("--no-keep-aspect"),
            FpsMode = ctx.Args.GetChoice("--fps-mode", ctx.Args.Has("--fps") ? "fixed" : "source", "source", "fixed", "peak") switch
            {
                "fixed" => FpsMode.Fixed,
                "peak" => FpsMode.Peak,
                _ => FpsMode.SameAsSource,
            },
            FpsValue = ctx.Args.GetDouble("--fps", 30),
            Deinterlace = ctx.Args.GetChoice("--deinterlace", "none", "none", "yadif", "bwdif") switch
            {
                "yadif" => DeinterlaceMode.Yadif,
                "bwdif" => DeinterlaceMode.Bwdif,
                _ => DeinterlaceMode.None,
            },
            Denoise = ctx.Args.GetChoice("--denoise", "none", "none", "light", "medium", "strong") switch
            {
                "light" => DenoiseMode.Hqdn3dLight,
                "medium" => DenoiseMode.Hqdn3dMedium,
                "strong" => DenoiseMode.Hqdn3dStrong,
                _ => DenoiseMode.None,
            },
            GifWidth = ctx.Args.GetInt("--gif-width", 480),
            GifFps = ctx.Args.GetInt("--gif-fps", 15),
            GifMaxColors = ctx.Args.GetInt("--gif-colors", 256),
            GifDither = ctx.Args.GetChoice("--gif-dither", "bayer", "none", "bayer", "floyd", "sierpinski") switch
            {
                "none" => GifDither.None,
                "floyd" => GifDither.FloydSteinberg,
                "sierpinski" => GifDither.Sierpinski,
                _ => GifDither.Bayer,
            },
            GifLoop = ctx.Args.GetInt("--gif-loop", 0),
            GifStatsMode = ctx.Args.GetChoice("--gif-stats", "diff", "diff", "single")!,
            TrimStartSeconds = concat ? 0 : ctx.Args.GetDouble("--trim-start", 0),
            TrimEndSeconds = concat ? null : ctx.Args.GetNullableDouble("--trim-end"),
            HdrOutput = ctx.Args.GetChoice("--hdr", "same", "same", "hdr", "sdr") switch
            {
                "hdr" => VideoHdrOutput.ForceHdr,
                "sdr" => VideoHdrOutput.ForceSdr,
                _ => VideoHdrOutput.SameAsSource,
            },
        };

        string? crop = ctx.Args.Get("--crop");
        if (!string.IsNullOrWhiteSpace(crop))
        {
            string[] parts = crop.Split(',');
            if (parts.Length != 4 || !parts.All(p => int.TryParse(p, out int n) && n is >= 0 and <= 8192))
                throw new CliUsageException(ctx.Zh ? "--crop 需按上、下、左、右提供四个 0–8192 的整数。" : "Use --crop top,bottom,left,right with values in 0–8192.");
            options.CropEnabled = true;
            options.CropTop = int.Parse(parts[0]);
            options.CropBottom = int.Parse(parts[1]);
            options.CropLeft = int.Parse(parts[2]);
            options.CropRight = int.Parse(parts[3]);
        }

        if (ctx.Args.GetBool("--sr"))
        {
            options.SuperResolutionEnabled = true;
            options.SuperResolutionModel = ModelsCommands.ParseVideoSrModel(ctx.Args.Get("--sr-model", "anime4k-cnn-s")!, ctx.Zh);
            options.SuperResolutionScale = ctx.Args.GetInt("--sr-scale", 2);
            if (options.SuperResolutionScale is not (2 or 4)) throw new CliUsageException(ctx.Zh ? "--sr-scale 必须为 2 或 4。" : "--sr-scale must be 2 or 4.");
            var definition = VideoSrModelCatalog.Get(options.SuperResolutionModel);
            string backend = ctx.Args.GetChoice("--sr-backend", "auto", "auto", "gpu", "directml", "vendor")!;
            if (backend == "directml" && !definition.RequiresDirectMl)
                throw new CliUsageException(LocalizationRegistry.Get("VideoTranscode.Sr_VendorGpuRequired"));
            if (backend == "vendor" && definition.RequiresDirectMl)
                throw new CliUsageException(ctx.Zh ? "此模型需要 DirectML。" : "This model requires DirectML.");
            // 服务在 GPU 路径中依据模型约束选择厂商 EP 或 DirectML，不接收 VendorGpu 请求值。
            options.SuperResolutionBackend = backend switch
            {
                "directml" => VideoSrBackend.DirectMl,
                "gpu" or "vendor" => VideoSrBackend.Gpu,
                _ => VideoSrBackend.Auto,
            };
            options.SuperResolutionUseFp16 = ctx.Args.GetBool("--sr-fp16");
            if (options.SuperResolutionUseFp16 && !definition.SupportsFp16)
                throw new CliUsageException(LocalizationRegistry.Get("VideoTranscode.Sr_Fp16Unavailable"));
        }
        else if (ctx.Args.Has("--sr-model") || ctx.Args.Has("--sr-backend") || ctx.Args.Has("--sr-scale") || ctx.Args.GetBool("--sr-fp16"))
        {
            throw new CliUsageException(ctx.Zh ? "视频超分选项需搭配 --sr。" : "Video super-resolution options require --sr.");
        }

        string interpolation = ctx.Args.GetChoice("--interpolate", "none", "none", "rife", "motion", "amd", "nvidia")!;
        options.InterpolationMode = interpolation switch
        {
            "rife" => VideoInterpolationMode.Rife,
            "motion" => VideoInterpolationMode.MotionCompensation,
            "amd" => VideoInterpolationMode.AmdOpticalFlow,
            "nvidia" => VideoInterpolationMode.NvidiaOpticalFlow,
            _ => VideoInterpolationMode.None,
        };
        if (options.InterpolationMode != VideoInterpolationMode.Rife &&
            (ctx.Args.Has("--interpolation-model") || ctx.Args.Has("--interpolation-backend") || ctx.Args.GetBool("--interpolation-cpu-fallback")))
            throw new CliUsageException(ctx.Zh ? "模型、执行后端和 CPU 回退选项需要 --interpolate rife。" : "Interpolation model, backend and CPU fallback require --interpolate rife.");
        if (options.InterpolationMode == VideoInterpolationMode.None &&
            (ctx.Args.Has("--interpolation-multiplier") || ctx.Args.GetBool("--no-scene-detection")))
            throw new CliUsageException(ctx.Zh ? "请先选择 --interpolate 插帧模式。" : "Select an interpolation mode with --interpolate first.");
        options.InterpolationModel = ctx.Args.GetChoice("--interpolation-model", "rife425-lite", "rife425-lite", "rife425") switch
        {
            "rife425" => VideoInterpolationModel.Rife425,
            _ => VideoInterpolationModel.Rife425Lite,
        };
        options.InterpolationMultiplier = ctx.Args.GetInt("--interpolation-multiplier", 2);
        if (options.InterpolationMultiplier is not (2 or 4 or 6))
            throw new CliUsageException(ctx.Zh ? "--interpolation-multiplier 必须为 2、4 或 6。" : "--interpolation-multiplier must be 2, 4, or 6.");
        options.InterpolationBackend = ctx.Args.GetChoice("--interpolation-backend", "auto", "auto", "npu", "gpu", "cpu") switch
        {
            "npu" => VideoSrBackend.PreferNpu,
            "gpu" => VideoSrBackend.Gpu,
            "cpu" => VideoSrBackend.Cpu,
            _ => VideoSrBackend.Auto,
        };
        options.InterpolationAllowCpuFallback = ctx.Args.GetBool("--interpolation-cpu-fallback");
        options.InterpolationSceneDetection = !ctx.Args.GetBool("--no-scene-detection");
        options.FrameProcessingOrder = ctx.Args.GetChoice("--processing-order", "auto", "auto", "interpolate-first", "upscale-first") switch
        {
            "interpolate-first" => VideoFrameProcessingOrder.InterpolationThenUpscale,
            "upscale-first" => VideoFrameProcessingOrder.UpscaleThenInterpolation,
            _ => VideoFrameProcessingOrder.Auto,
        };
        ValidateOptions(ctx, options, concat);
        return options;
    }

    private static void ValidateOptions(CliContext ctx, VideoTranscodeOptions options, bool concat)
    {
        if (options.TrimStartSeconds < 0 || options.TrimEndSeconds <= options.TrimStartSeconds)
            throw new CliUsageException(LocalizationRegistry.Get("VideoTranscode.Msg_InvalidTrim"));
        if (options.AudioGainDb is < -30 or > 30 || options.Crf is < 0 or > 63 ||
            options.VideoBitrateKbps is <= 0 or > 100000 || options.AudioBitrateKbps is <= 0 or > 1000)
            throw new CliUsageException(ctx.Zh ? "视频质量、码率或音频增益超出范围。" : "Video quality, bitrate or audio gain is out of range.");
        if (options.ScaleWidth is < 1 or > 8192 || options.ScaleHeight is < 1 or > 8192 || options.FpsValue is <= 0 or > 1000 ||
            options.GifFps is < 1 or > 100 || options.GifWidth is < 1 or > 8192 || options.GifMaxColors is < 2 or > 256 ||
            options.GifLoop is < 0 or > 65535)
            throw new CliUsageException(ctx.Zh ? "输出尺寸、帧率或 GIF 参数超出范围。" : "Output dimensions, frame rate or GIF setting is out of range.");
        if ((options.Container == VideoContainer.Gif) != (options.VideoCodec == VideoCodec.Gif) ||
            (options.Container == VideoContainer.Gif && options.AudioCodec != AudioCodec.None))
            throw new CliUsageException(ctx.Zh ? "GIF 必须使用 GIF 编码且不含音频。" : "GIF requires the GIF video codec and no audio.");
        if (options.TwoPassEnabled && (options.RateControl != RateControlMode.Bitrate || options.HardwareBackend != HardwareBackend.Software ||
                                       options.VideoCodec is not (VideoCodec.H264 or VideoCodec.H265)))
            throw new CliUsageException(ctx.Zh ? "两遍编码需要 H.264 或 H.265 软件编码及码率控制。" : "Two-pass encoding requires H.264 or H.265 software encoding and bitrate control.");
        if (options.RateControl == RateControlMode.Bitrate && ctx.Args.Has("--crf") ||
            options.RateControl == RateControlMode.Crf && ctx.Args.Has("--video-bitrate"))
            throw new CliUsageException(ctx.Zh ? "请按码率控制模式选择 --crf 或 --video-bitrate。" : "Choose --crf or --video-bitrate to match the rate control mode.");
        if (concat && (options.VideoCodec == VideoCodec.Copy || options.AudioCodec == AudioCodec.Copy))
            throw new CliUsageException(LocalizationRegistry.Get("VideoTranscode.Msg_CopyUnsupportedInConcat"));
    }

    private static List<VideoConcatSegment> ParseSegments(CliContext ctx)
    {
        var segments = new List<VideoConcatSegment>();
        string? file = null;
        int loops = 1;
        double start = 0;
        double? end = null;
        var fields = new HashSet<string>();
        foreach (var (name, value) in ctx.Args.Ordered)
        {
            if (name == "--segment")
            {
                FinishSegment();
                string[] parts = value!.Split(';');
                if (parts.Length > 4 || string.IsNullOrWhiteSpace(parts[0])) throw InvalidSegment();
                file = parts[0];
                loops = parts.Length > 1 ? ParseLoops(parts[1]) : 1;
                start = parts.Length > 2 ? ParseTime(parts[2]) : 0;
                end = parts.Length > 3 ? ParseTime(parts[3]) : null;
                fields.Clear();
            }
            else if (name is "--loop-count" or "--trim-start" or "--trim-end")
            {
                if (file is null || !fields.Add(name)) throw InvalidSegment();
                if (name == "--loop-count") loops = ParseLoops(value!);
                else if (name == "--trim-start") start = ParseTime(value!);
                else end = ParseTime(value!);
            }
        }
        FinishSegment();
        if (segments.Count == 0)
            throw new CliUsageException(ctx.Zh ? "至少需要一个 --segment。" : "At least one --segment is required.");
        return segments;

        void FinishSegment()
        {
            if (file is null) return;
            if (end <= start) throw InvalidSegment();
            segments.Add(new VideoConcatSegment(file, loops, start, end));
        }

        int ParseLoops(string value) =>
            int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n is >= 1 and <= 99
                ? n : throw InvalidSegment();

        double ParseTime(string value) =>
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) && double.IsFinite(n) && n >= 0
                ? n : throw InvalidSegment();

        CliUsageException InvalidSegment() => new(ctx.Zh
            ? "片段格式为 --segment 文件[;循环次数[;开始秒数;结束秒数]]，循环次数范围 1–99，结束时间须晚于开始时间。"
            : "Use --segment file[;loops[;start;end]] with 1–99 loops and 0 <= start < end.");
    }

    private static VideoContainer ParseContainer(CliContext ctx, string output)
    {
        string? value = ctx.Args.Get("--container");
        string container = value ?? Path.GetExtension(output).TrimStart('.');
        return container.ToLowerInvariant() switch
        {
            "mp4" or "m4v" => VideoContainer.Mp4,
            "mkv" => VideoContainer.Mkv,
            "mov" => VideoContainer.Mov,
            "avi" => VideoContainer.Avi,
            "gif" => VideoContainer.Gif,
            _ => throw new CliUsageException(ctx.Zh ? $"不支持的视频容器 {container}。" : $"Unsupported video container: {container}."),
        };
    }

    private static VideoCodec ParseVideoCodec(CliContext ctx, VideoContainer container)
    {
        string fallback = container == VideoContainer.Gif ? "gif" : "h264";
        return ctx.Args.GetChoice("--video-codec", fallback,
            "h264", "h265", "av1-aom", "av1-svt", "gif", "vp8", "vp9", "mpeg4", "copy") switch
        {
            "h265" => VideoCodec.H265,
            "av1-aom" => VideoCodec.Av1Aom,
            "av1-svt" => VideoCodec.Av1Svt,
            "gif" => VideoCodec.Gif,
            "vp8" => VideoCodec.Vp8,
            "vp9" => VideoCodec.Vp9,
            "mpeg4" => VideoCodec.Mpeg4,
            "copy" => VideoCodec.Copy,
            _ => VideoCodec.H264,
        };
    }

    private static AudioCodec ParseAudioCodec(CliContext ctx, VideoContainer container)
    {
        string fallback = container == VideoContainer.Gif ? "none" : "aac";
        return ctx.Args.GetChoice("--audio-codec", fallback,
            "aac", "mp3", "opus", "vorbis", "flac", "ac3", "none", "copy") switch
        {
            "mp3" => AudioCodec.Mp3,
            "opus" => AudioCodec.Opus,
            "vorbis" => AudioCodec.Vorbis,
            "flac" => AudioCodec.Flac,
            "ac3" => AudioCodec.Ac3,
            "none" => AudioCodec.None,
            "copy" => AudioCodec.Copy,
            _ => AudioCodec.Aac,
        };
    }

    private static PresetLevel ParsePreset(CliContext ctx) =>
        ctx.Args.GetChoice("--preset", "medium",
            "ultrafast", "superfast", "veryfast", "faster", "fast", "medium", "slow", "slower", "veryslow", "placebo") switch
        {
            "ultrafast" => PresetLevel.Ultrafast,
            "superfast" => PresetLevel.Superfast,
            "veryfast" => PresetLevel.Veryfast,
            "faster" => PresetLevel.Faster,
            "fast" => PresetLevel.Fast,
            "slow" => PresetLevel.Slow,
            "slower" => PresetLevel.Slower,
            "veryslow" => PresetLevel.Veryslow,
            "placebo" => PresetLevel.Placebo,
            _ => PresetLevel.Medium,
        };

}
