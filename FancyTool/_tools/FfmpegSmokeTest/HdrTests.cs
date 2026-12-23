using FFmpeg.AutoGen;
using FancyToolAva.Models;
using FancyToolAva.Services;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;

namespace FfmpegSmokeTest;

internal static partial class Program
{
    private static unsafe int RunHdrCapabilities()
    {
        foreach (string name in new[] { "zscale", "tonemap", "libplacebo", "lut3d", "geq", "setparams" })
            Console.WriteLine($"HDR filter {name}: {ffmpeg.avfilter_get_by_name(name) != null}");
        return 0;
    }

    private static int RunHdrCases(VideoTranscodeService service, string workDir)
    {
        ffmpeg.av_log_set_level(ffmpeg.AV_LOG_ERROR);
        string source = Path.Combine(workDir, "hdr-white-source.avi");
        WriteTestAvi(source, 96, 64, 5, 1, whitePatch: true);
        string hdr = Path.Combine(workDir, "sdr-to-hdr.mp4");
        string sdr = Path.Combine(workDir, "hdr-to-sdr.mp4");
        VideoTranscodeOptions Options(VideoHdrOutput mode, VideoCodec codec = VideoCodec.H265) => new()
        {
            HdrOutput = mode, VideoCodec = codec, AudioCodec = AudioCodec.None,
            Preset = PresetLevel.Ultrafast, Crf = 12
        };
        RunExtra("SDR to HDR: PQ, BT.2020, 10-bit and expanded 1000-nit highlights", () =>
        {
            service.TranscodeAsync(source, hdr, Options(VideoHdrOutput.ForceHdr)).GetAwaiter().GetResult();
            AssertHdr(service.ProbeAsync(hdr).GetAwaiter().GetResult()!);
            double nits = ReadPqWhite(hdr);
            if (nits is < 850 or > 1150) throw new InvalidOperationException($"Inverse tone mapping white = {nits:F2} nits, expected approximately 1000");
            Console.WriteLine($"  measured white: {nits:F2} nits");
        });
        RunExtra("HDR to SDR: real tone mapping and BT.709 metadata", () =>
        {
            service.TranscodeAsync(hdr, sdr, Options(VideoHdrOutput.ForceSdr)).GetAwaiter().GetResult();
            var info = service.ProbeAsync(sdr).GetAwaiter().GetResult()!;
            if (info.IsHdr || info.ColorPrimaries != "bt709" || info.ColorTransfer != "bt709") throw new InvalidOperationException($"Wrong SDR metadata: {info}");
            var preview = service.GetPreviewAsync(sdr, 0).GetAwaiter().GetResult()!;
            int offset = (8 * preview.Width + 8) * 4;
            if (preview.Pixels[offset] < 240 || preview.Pixels[offset + 1] < 240 || preview.Pixels[offset + 2] < 240)
                throw new InvalidOperationException("HDR highlights were relabeled instead of tone-mapped");
        });
        RunExtra("same as source retains HDR and ten-bit precision", () =>
        {
            string output = Path.Combine(workDir, "hdr-preserved.mp4");
            service.TranscodeAsync(hdr, output, Options(VideoHdrOutput.SameAsSource)).GetAwaiter().GetResult();
            AssertHdr(service.ProbeAsync(output).GetAwaiter().GetResult()!);
            if (Math.Abs(ReadPqWhite(output) - ReadPqWhite(hdr)) > 100) throw new InvalidOperationException("HDR passthrough changed luminance");
        });
        RunExtra("same as source keeps SDR", () =>
        {
            string output = Path.Combine(workDir, "sdr-preserved.mp4");
            service.TranscodeAsync(source, output, Options(VideoHdrOutput.SameAsSource)).GetAwaiter().GetResult();
            if (service.ProbeAsync(output).GetAwaiter().GetResult()!.IsHdr) throw new InvalidOperationException("SDR source became HDR");
        });
        RunExtra("HDR LUT uses custom model paths with Unicode and filter punctuation", () =>
        {
            string previous = AppPaths.ModelsDirectory;
            try
            {
                string modelPath = Path.Combine(workDir, "模型 HDR's [色彩], store");
                AppPaths.InitializeModelsDirectory(modelPath);
                string output = Path.Combine(workDir, "hdr-custom-cache.mp4");
                service.TranscodeAsync(source, output, Options(VideoHdrOutput.ForceHdr)).GetAwaiter().GetResult();
                AssertHdr(service.ProbeAsync(output).GetAwaiter().GetResult()!);
                if (!File.Exists(Path.Combine(modelPath, "ColorLuts", "bt2446a-1000nits-v1.cube")))
                    throw new InvalidOperationException("HDR LUT ignored the selected model root");
            }
            finally { AppPaths.InitializeModelsDirectory(previous); }
        });
        RunExtra("software H.264 uses High 10 for HDR", () =>
        {
            string output = Path.Combine(workDir, "hdr-x264.mp4");
            service.TranscodeAsync(source, output, Options(VideoHdrOutput.ForceHdr, VideoCodec.H264)).GetAwaiter().GetResult();
            AssertHdr(service.ProbeAsync(output).GetAwaiter().GetResult()!);
        });
        RunExtra("HDR encoder rejects eight-bit-only output", () =>
        {
            string output = Path.Combine(workDir, "hdr-incompatible.mp4");
            try
            {
                service.TranscodeAsync(source, output, Options(VideoHdrOutput.ForceHdr, VideoCodec.Mpeg4)).GetAwaiter().GetResult();
                throw new InvalidOperationException("Eight-bit encoder accepted HDR");
            }
            catch (InvalidOperationException ex) when (ex.Message == LocalizationRegistry.Get("VideoTranscode.Msg_HdrCodecUnsupported")) { }
            if (File.Exists(output)) throw new InvalidOperationException("Unsupported HDR left an output file");
        });
        RunExtra("HDR source previews are tone-mapped for the SDR UI", () =>
        {
            var preview = service.GetPreviewAsync(hdr, 0).GetAwaiter().GetResult()!;
            int offset = (8 * preview.Width + 8) * 4;
            if (preview.Pixels[offset] < 240) throw new InvalidOperationException("HDR preview highlights are not tone-mapped");
        });
        RunExtra("HDR GIF conversion maps luminance before palette generation", () =>
        {
            string output = Path.Combine(workDir, "hdr-to-gif.gif");
            service.TranscodeAsync(hdr, output, new VideoTranscodeOptions
            {
                Container = VideoContainer.Gif, VideoCodec = VideoCodec.Gif, HdrOutput = VideoHdrOutput.ForceSdr,
                AudioCodec = AudioCodec.None, GifWidth = 96, GifFps = 5
            }).GetAwaiter().GetResult();
            if (service.ProbeAsync(output).GetAwaiter().GetResult()!.IsHdr) throw new InvalidOperationException("GIF must be SDR");
        });
        RunExtra("HLG follows source, converts to PQ, and tone-maps to SDR", () =>
        {
            string hlg = Path.Combine(workDir, "hlg-source.mkv");
            WriteHlgFixture(hlg);
            string same = Path.Combine(workDir, "hlg-preserved.mp4");
            service.TranscodeAsync(hlg, same, Options(VideoHdrOutput.SameAsSource)).GetAwaiter().GetResult();
            var info = service.ProbeAsync(same).GetAwaiter().GetResult()!;
            if (!info.IsHdr || info.ColorTransfer != "arib-std-b67" || info.BitDepth < 10) throw new InvalidOperationException("HLG was not preserved");
            string pq = Path.Combine(workDir, "hlg-to-pq.mp4");
            service.TranscodeAsync(hlg, pq, Options(VideoHdrOutput.ForceHdr)).GetAwaiter().GetResult();
            AssertHdr(service.ProbeAsync(pq).GetAwaiter().GetResult()!);
            string sdrHlg = Path.Combine(workDir, "hlg-to-sdr.mp4");
            service.TranscodeAsync(hlg, sdrHlg, Options(VideoHdrOutput.ForceSdr)).GetAwaiter().GetResult();
            if (service.ProbeAsync(sdrHlg).GetAwaiter().GetResult()!.IsHdr) throw new InvalidOperationException("HLG to SDR failed");
        });
        RunExtra("HDR and AI super-resolution compose pre/post color mapping", () =>
        {
            var enhanced = new VideoTranscodeService(NullLogger<VideoTranscodeService>.Instance, new HdrTestSr());
            foreach (var mode in new[] { VideoHdrOutput.SameAsSource, VideoHdrOutput.ForceSdr })
            {
                string output = Path.Combine(workDir, "hdr-sr-" + mode + ".mp4");
                var options = Options(mode);
                options.SuperResolutionEnabled = true;
                enhanced.TranscodeAsync(hdr, output, options).GetAwaiter().GetResult();
                var info = enhanced.ProbeAsync(output).GetAwaiter().GetResult()!;
                if (info.Width != 192 || info.Height != 128 || info.IsHdr != (mode == VideoHdrOutput.SameAsSource))
                    throw new InvalidOperationException("Super-resolution changed output dynamic range or dimensions");
            }
        });
        RunExtra("HDR to SDR preserves contrast, saturation, and full-range black level", () =>
        {
            string pcPq = Path.Combine(workDir, "pq-full-range-bars.mp4");
            WriteFullRangePqFixture(pcPq);
            var pcPreview = service.GetPreviewAsync(pcPq, 0).GetAwaiter().GetResult()!;
            int blackOffset = (16 * pcPreview.Width + 16) * 4;
            if (pcPreview.Pixels[blackOffset] > 4 || pcPreview.Pixels[blackOffset + 1] > 4 || pcPreview.Pixels[blackOffset + 2] > 4)
                throw new InvalidOperationException($"Full-range HDR preview lifted black level: ({pcPreview.Pixels[blackOffset + 2]},{pcPreview.Pixels[blackOffset + 1]},{pcPreview.Pixels[blackOffset]})");
            int whiteOffset = (16 * pcPreview.Width + pcPreview.Width / 2 + 8) * 4;
            if (pcPreview.Pixels[whiteOffset + 2] is < 210 or > 240)
                throw new InvalidOperationException($"203-nit white mis-mapped in preview: {pcPreview.Pixels[whiteOffset + 2]}");
            int redOffset = (pcPreview.Height - 16) * pcPreview.Width * 4 + 16 * 4;
            int r = pcPreview.Pixels[redOffset + 2], g = pcPreview.Pixels[redOffset + 1], b = pcPreview.Pixels[redOffset];
            double sat = r == 0 ? 0 : (Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b))) / (double)Math.Max(r, Math.Max(g, b));
            if (sat < 0.85)
                throw new InvalidOperationException($"Saturated HDR red was desaturated in preview: rgb=({r},{g},{b}) sat={sat:F2}");

            string sdrOut = Path.Combine(workDir, "pq-pc-to-sdr.mp4");
            service.TranscodeAsync(pcPq, sdrOut, Options(VideoHdrOutput.ForceSdr)).GetAwaiter().GetResult();
            var sdrInfo = service.ProbeAsync(sdrOut).GetAwaiter().GetResult()!;
            if (sdrInfo.IsHdr || sdrInfo.ColorPrimaries != "bt709" || sdrInfo.ColorTransfer != "bt709" || sdrInfo.ColorRange != "tv")
                throw new InvalidOperationException($"Wrong SDR tags for full-range HDR source: {sdrInfo}");
            var sdrPreview = service.GetPreviewAsync(sdrOut, 0).GetAwaiter().GetResult()!;
            if (sdrPreview.Pixels[blackOffset + 2] > 4)
                throw new InvalidOperationException($"Full-range HDR->SDR lifted black level: {sdrPreview.Pixels[blackOffset + 2]}");
            if (sdrPreview.Pixels[whiteOffset + 2] is < 210 or > 240)
                throw new InvalidOperationException($"203-nit white mis-mapped in HDR->SDR: {sdrPreview.Pixels[whiteOffset + 2]}");
            int sr = sdrPreview.Pixels[redOffset + 2], sg = sdrPreview.Pixels[redOffset + 1], sb = sdrPreview.Pixels[redOffset];
            double sSat = Math.Max(sr, Math.Max(sg, sb)) == 0 ? 0 : (Math.Max(sr, Math.Max(sg, sb)) - Math.Min(sr, Math.Min(sg, sb))) / (double)Math.Max(sr, Math.Max(sg, sb));
            if (sSat < 0.85)
                throw new InvalidOperationException($"Saturated HDR red was desaturated in HDR->SDR: rgb=({sr},{sg},{sb}) sat={sSat:F2}");
            if (ffmpeg.av_log_get_level() != ffmpeg.AV_LOG_ERROR)
                throw new InvalidOperationException($"Expected AV_LOG_ERROR, got {ffmpeg.av_log_get_level()}");
        });
        Console.WriteLine($"HDR smoke tests: {_runCount} cases, {_failures} failures");
        return _failures == 0 ? 0 : 1;
    }

    private static void AssertHdr(VideoProbeInfo info)
    {
        if (!info.IsHdr || info.BitDepth < 10 || info.ColorPrimaries != "bt2020" || info.ColorTransfer != "smpte2084"
            || info.ColorSpace != "bt2020nc" || info.ColorRange != "tv")
            throw new InvalidOperationException($"Wrong HDR output: depth={info.BitDepth}, {info.ColorPrimaries}/{info.ColorTransfer}/{info.ColorSpace}/{info.ColorRange}");
    }

    private static unsafe double ReadPqWhite(string path)
    {
        AVFormatContext* input = null;
        AVCodecContext* decoder = null;
        AVPacket* packet = ffmpeg.av_packet_alloc();
        AVFrame* frame = ffmpeg.av_frame_alloc();
        try
        {
            int ret = ffmpeg.avformat_open_input(&input, path, null, null);
            if (ret < 0) throw new InvalidOperationException("Cannot open luminance fixture");
            ffmpeg.avformat_find_stream_info(input, null);
            int index = ffmpeg.av_find_best_stream(input, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, null, 0);
            var parameters = input->streams[index]->codecpar;
            var codec = ffmpeg.avcodec_find_decoder(parameters->codec_id);
            decoder = ffmpeg.avcodec_alloc_context3(codec);
            ffmpeg.avcodec_parameters_to_context(decoder, parameters);
            if (ffmpeg.avcodec_open2(decoder, codec, null) < 0) throw new InvalidOperationException("Cannot decode luminance fixture");
            while (ffmpeg.av_read_frame(input, packet) >= 0)
            {
                if (packet->stream_index == index)
                {
                    ffmpeg.avcodec_send_packet(decoder, packet);
                    if (ffmpeg.avcodec_receive_frame(decoder, frame) >= 0)
                    {
                        if ((AVPixelFormat)frame->format != AVPixelFormat.AV_PIX_FMT_YUV420P10LE) throw new InvalidOperationException("Expected 10-bit planar luminance");
                        int code = *(ushort*)(frame->data[0] + 8 * frame->linesize[0] + 8 * 2);
                        double signal = Math.Clamp((code - 64) / 876.0, 0, 1);
                        double p = Math.Pow(signal, 1 / (2523.0 / 32));
                        return 10000 * Math.Pow(Math.Max(p - 3424.0 / 4096, 0) / (2413.0 / 128 - 2392.0 / 128 * p), 1 / (2610.0 / 16384));
                    }
                }
                ffmpeg.av_packet_unref(packet);
            }
            throw new InvalidOperationException("Luminance fixture did not decode");
        }
        finally
        {
            ffmpeg.av_frame_free(&frame);
            ffmpeg.av_packet_free(&packet);
            if (decoder != null) ffmpeg.avcodec_free_context(&decoder);
            if (input != null) ffmpeg.avformat_close_input(&input);
        }
    }

    private static unsafe void WriteFullRangePqFixture(string path, int width = 96, int height = 64, int count = 4, int fps = 4)
    {
        AVFormatContext* output = null;
        AVCodecContext* encoder = null;
        AVFilterGraph* graph = null;
        AVFrame* input = ffmpeg.av_frame_alloc();
        AVFrame* converted = ffmpeg.av_frame_alloc();
        AVPacket* packet = ffmpeg.av_packet_alloc();
        try
        {
            input->width = width;
            input->height = height;
            input->format = (int)AVPixelFormat.AV_PIX_FMT_GBRPF32LE;
            if (ffmpeg.av_frame_get_buffer(input, 32) < 0) throw new OutOfMemoryException();
            // 上半区：0 nit 黑 + 203 nit 白；下半区：高饱和亮红（2.0 linear）
            for (int y = 0; y < height; y++)
            {
                float* gRow = (float*)(input->data[0] + y * input->linesize[0]);
                float* bRow = (float*)(input->data[1] + y * input->linesize[1]);
                float* rRow = (float*)(input->data[2] + y * input->linesize[2]);
                for (int x = 0; x < width; x++)
                {
                    if (y < height / 2)
                    {
                        float v = x < width / 2 ? 0f : 1f;
                        rRow[x] = gRow[x] = bRow[x] = v;
                    }
                    else
                    {
                        rRow[x] = 2f;
                        gRow[x] = 0f;
                        bRow[x] = 0f;
                    }
                }
            }
            graph = ffmpeg.avfilter_graph_alloc();
            var srcFilter = ffmpeg.avfilter_get_by_name("buffer");
            var sinkFilter = ffmpeg.avfilter_get_by_name("buffersink");
            var src = ffmpeg.avfilter_graph_alloc_filter(graph, srcFilter, "in");
            var sink = ffmpeg.avfilter_graph_alloc_filter(graph, sinkFilter, "out");
            if (ffmpeg.avfilter_init_str(src, $"video_size={width}x{height}:pix_fmt={(int)AVPixelFormat.AV_PIX_FMT_GBRPF32LE}:time_base=1/{fps}:pixel_aspect=1/1:frame_rate={fps}/1:colorspace=0:range=2") < 0
                || ffmpeg.avfilter_init_str(sink, null) < 0)
                throw new InvalidOperationException("Cannot init full-range PQ fixture graph");
            AVFilterInOut* outputs = ffmpeg.avfilter_inout_alloc();
            AVFilterInOut* inputs = ffmpeg.avfilter_inout_alloc();
            outputs->name = ffmpeg.av_strdup("in"); outputs->filter_ctx = src; outputs->pad_idx = 0; outputs->next = null;
            inputs->name = ffmpeg.av_strdup("out"); inputs->filter_ctx = sink; inputs->pad_idx = 0; inputs->next = null;
            try
            {
                if (ffmpeg.avfilter_graph_parse_ptr(graph, "zscale=pin=bt709:tin=linear:min=gbr:rin=full:p=bt2020:t=smpte2084:m=bt2020nc:r=full:npl=203,format=yuv420p10le", &inputs, &outputs, null) < 0
                    || ffmpeg.avfilter_graph_config(graph, null) < 0)
                    throw new InvalidOperationException("Cannot configure full-range PQ fixture graph");
            }
            finally { ffmpeg.avfilter_inout_free(&inputs); ffmpeg.avfilter_inout_free(&outputs); }
            input->pts = 0;
            if (ffmpeg.av_buffersrc_add_frame_flags(src, input, (int)AvBuffersrcFlag.AV_BUFFERSRC_FLAG_KEEP_REF) < 0
                || ffmpeg.av_buffersink_get_frame(sink, converted) < 0)
                throw new InvalidOperationException("Cannot convert full-range PQ fixture frame");

            ffmpeg.avformat_alloc_output_context2(&output, null, "mp4", path);
            var codec = ffmpeg.avcodec_find_encoder_by_name("libx265");
            encoder = ffmpeg.avcodec_alloc_context3(codec);
            encoder->width = width; encoder->height = height;
            encoder->time_base = new AVRational { num = 1, den = fps };
            encoder->framerate = new AVRational { num = fps, den = 1 };
            encoder->pix_fmt = AVPixelFormat.AV_PIX_FMT_YUV420P10LE;
            encoder->color_primaries = AVColorPrimaries.AVCOL_PRI_BT2020;
            encoder->color_trc = AVColorTransferCharacteristic.AVCOL_TRC_SMPTE2084;
            encoder->colorspace = AVColorSpace.AVCOL_SPC_BT2020_NCL;
            encoder->color_range = AVColorRange.AVCOL_RANGE_JPEG;
            encoder->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
            ffmpeg.av_opt_set(encoder->priv_data, "preset", "ultrafast", 0);
            ffmpeg.av_opt_set(encoder->priv_data, "tune", "zerolatency", 0);
            ffmpeg.av_opt_set(encoder->priv_data, "profile", "main10", 0);
            ffmpeg.av_opt_set(encoder->priv_data, "x265-params", "log-level=error:range=full:hdr-opt=1:master-display=G(13250,34500)B(7500,3000)R(34000,16000)WP(15635,16450)L(10000000,1):max-cll=1000,400", 0);
            if (ffmpeg.avcodec_open2(encoder, codec, null) < 0) throw new InvalidOperationException("Cannot open full-range PQ encoder");
            var stream = ffmpeg.avformat_new_stream(output, null);
            stream->time_base = encoder->time_base;
            ffmpeg.avcodec_parameters_from_context(stream->codecpar, encoder);
            if (ffmpeg.avio_open(&output->pb, path, ffmpeg.AVIO_FLAG_WRITE) < 0 || ffmpeg.avformat_write_header(output, null) < 0)
                throw new InvalidOperationException("Cannot write full-range PQ fixture");
            converted->color_primaries = encoder->color_primaries; converted->color_trc = encoder->color_trc;
            converted->colorspace = encoder->colorspace; converted->color_range = encoder->color_range;
            for (int i = 0; i < count; i++)
            {
                converted->pts = i;
                if (ffmpeg.avcodec_send_frame(encoder, converted) < 0) throw new InvalidOperationException("Cannot encode full-range PQ fixture");
                WriteFixturePackets(output, encoder, stream, packet);
            }
            ffmpeg.avcodec_send_frame(encoder, null);
            WriteFixturePackets(output, encoder, stream, packet);
            ffmpeg.av_write_trailer(output);
        }
        finally
        {
            ffmpeg.av_frame_free(&input); ffmpeg.av_frame_free(&converted); ffmpeg.av_packet_free(&packet);
            if (graph != null) ffmpeg.avfilter_graph_free(&graph);
            if (encoder != null) ffmpeg.avcodec_free_context(&encoder);
            if (output != null) { if (output->pb != null) ffmpeg.avio_closep(&output->pb); ffmpeg.avformat_free_context(output); }
        }
    }

    private static unsafe void WriteHlgFixture(string path, int width = 96, int height = 64, int count = 5, int fps = 5, bool pq = false, bool colorBars = false)
    {
        AVFormatContext* output = null;
        AVCodecContext* encoder = null;
        AVFrame* frame = ffmpeg.av_frame_alloc();
        AVPacket* packet = ffmpeg.av_packet_alloc();
        try
        {
            ffmpeg.avformat_alloc_output_context2(&output, null, "matroska", path);
            var codec = ffmpeg.avcodec_find_encoder_by_name("libx265");
            encoder = ffmpeg.avcodec_alloc_context3(codec);
            encoder->width = width; encoder->height = height;
            encoder->time_base = new AVRational { num = 1, den = fps };
            encoder->framerate = new AVRational { num = fps, den = 1 };
            encoder->pix_fmt = AVPixelFormat.AV_PIX_FMT_YUV420P10LE;
            encoder->color_primaries = AVColorPrimaries.AVCOL_PRI_BT2020;
            encoder->color_trc = pq ? AVColorTransferCharacteristic.AVCOL_TRC_SMPTE2084 : AVColorTransferCharacteristic.AVCOL_TRC_ARIB_STD_B67;
            encoder->colorspace = AVColorSpace.AVCOL_SPC_BT2020_NCL;
            encoder->color_range = AVColorRange.AVCOL_RANGE_MPEG;
            encoder->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
            ffmpeg.av_opt_set(encoder->priv_data, "preset", "ultrafast", 0);
            ffmpeg.av_opt_set(encoder->priv_data, "tune", "zerolatency", 0);
            ffmpeg.av_opt_set(encoder->priv_data, "profile", "main10", 0);
            ffmpeg.av_opt_set(encoder->priv_data, "x265-params", "log-level=error", 0);
            if (ffmpeg.avcodec_open2(encoder, codec, null) < 0) throw new InvalidOperationException("Cannot create HLG fixture");
            var stream = ffmpeg.avformat_new_stream(output, null);
            stream->time_base = encoder->time_base;
            ffmpeg.avcodec_parameters_from_context(stream->codecpar, encoder);
            if (ffmpeg.avio_open(&output->pb, path, ffmpeg.AVIO_FLAG_WRITE) < 0 || ffmpeg.avformat_write_header(output, null) < 0)
                throw new InvalidOperationException("Cannot write HLG fixture");
            frame->width = width; frame->height = height; frame->format = (int)encoder->pix_fmt;
            frame->color_primaries = encoder->color_primaries; frame->color_trc = encoder->color_trc;
            frame->colorspace = encoder->colorspace; frame->color_range = encoder->color_range;
            if (ffmpeg.av_frame_get_buffer(frame, 32) < 0) throw new OutOfMemoryException();
            (double r, double g, double b) Bar(int x)
            {
                int patch = x * 16 / width;
                double level = patch < 8 ? .75 : .9;
                int bits = patch % 8;
                return ((bits & 1) != 0 ? level : 0, (bits & 2) != 0 ? level : 0, (bits & 4) != 0 ? level : 0);
            }
            for (int i = 0; i < count; i++)
            {
                ffmpeg.av_frame_make_writable(frame);
                for (int y = 0; y < height; y++)
                    for (int x = 0; x < width; x++)
                    {
                        double level = 876d * x / (width - 1);
                        if (colorBars)
                        {
                            var rgb = Bar(x);
                            level = 876 * (.2627 * rgb.r + .6780 * rgb.g + .0593 * rgb.b);
                        }
                        ((ushort*)(frame->data[0] + y * frame->linesize[0]))[x] = (ushort)Math.Round(64 + level);
                    }
                for (uint plane = 1; plane <= 2; plane++)
                    for (int y = 0; y < height / 2; y++)
                        for (int x = 0; x < width / 2; x++)
                        {
                            double chroma = 0;
                            if (colorBars)
                            {
                                var rgb = Bar(x * 2);
                                double luma = .2627 * rgb.r + .6780 * rgb.g + .0593 * rgb.b;
                                chroma = plane == 1 ? (rgb.b - luma) / 1.8814 : (rgb.r - luma) / 1.4746;
                            }
                            ((ushort*)(frame->data[plane] + y * frame->linesize[plane]))[x] = (ushort)Math.Round(512 + 896 * chroma);
                        }
                frame->pts = i;
                if (ffmpeg.avcodec_send_frame(encoder, frame) < 0) throw new InvalidOperationException("Cannot encode HLG fixture");
                WriteFixturePackets(output, encoder, stream, packet);
            }
            ffmpeg.avcodec_send_frame(encoder, null);
            WriteFixturePackets(output, encoder, stream, packet);
            ffmpeg.av_write_trailer(output);
        }
        finally
        {
            ffmpeg.av_frame_free(&frame); ffmpeg.av_packet_free(&packet);
            if (encoder != null) ffmpeg.avcodec_free_context(&encoder);
            if (output != null) { if (output->pb != null) ffmpeg.avio_closep(&output->pb); ffmpeg.avformat_free_context(output); }
        }
    }

    private static unsafe void WriteFixturePackets(AVFormatContext* output, AVCodecContext* encoder, AVStream* stream, AVPacket* packet)
    {
        while (ffmpeg.avcodec_receive_packet(encoder, packet) >= 0)
        {
            if (packet->duration <= 0) packet->duration = 1;
            ffmpeg.av_packet_rescale_ts(packet, encoder->time_base, stream->time_base);
            packet->stream_index = stream->index;
            if (ffmpeg.av_interleaved_write_frame(output, packet) < 0) throw new InvalidOperationException("Cannot mux HLG fixture");
            ffmpeg.av_packet_unref(packet);
        }
    }

    // Isolate color-pipeline composition from neural inference, which is already
    // covered by SuperResolutionTests against the real Windows ML models.
    private sealed class HdrTestSr : IVideoSuperResolutionService
    {
        public event Action<ModelDownloadProgress>? DownloadProgressChanged { add { } remove { } }
        public event Action<VideoSrDevice>? DeviceChanged { add { } remove { } }
        public bool IsModelAvailable(VideoSrModel model) => true;
        public Task EnsureModelAsync(VideoSrModel model, CancellationToken ct = default) => Task.CompletedTask;
        public Task InstallAccelerationAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<IVideoFrameUpscaler> CreateSessionAsync(VideoTranscodeOptions options, CancellationToken ct = default)
            => Task.FromResult<IVideoFrameUpscaler>(new HdrTestUpscaler());
    }

    private sealed class HdrTestUpscaler : IVideoFrameUpscaler
    {
        public VideoSrDevice Device => new("test", false);
        public SKBitmap Upscale(SKBitmap source, int scale, CancellationToken ct)
        {
            var output = new SKBitmap(new SKImageInfo(source.Width * scale, source.Height * scale, SKColorType.Bgra8888, SKAlphaType.Opaque));
            using var canvas = new SKCanvas(output);
            canvas.DrawBitmap(source, new SKRect(0, 0, output.Width, output.Height));
            return output;
        }
        public void Dispose() { }
    }
}
