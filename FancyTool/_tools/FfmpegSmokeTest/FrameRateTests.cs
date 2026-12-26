using FancyToolAva.Models;
using FancyToolAva.Services;
using FFmpeg.AutoGen;

namespace FfmpegSmokeTest;

internal static partial class Program
{
    private static void RunFrameRateCases(VideoTranscodeService service, string workDir)
    {
        string root = Path.Combine(workDir, "rates");
        Directory.CreateDirectory(root);
        string Out(string file) => Path.Combine(root, file);
        VideoTranscodeOptions Options(FpsMode mode) => new() { FpsMode = mode, FpsValue = 30, Preset = PresetLevel.Fast, Crf = 32 };
        foreach (int fps in new[] { 15, 24, 30, 50, 60 })
            WriteTestAvi(Out($"{fps}.avi"), 96, 64, fps, 2, sampleRate: 48000);

        foreach (var (fps, mode, expected) in new[]
                 {
                     (24, FpsMode.Peak, 24), (30, FpsMode.Peak, 30), (50, FpsMode.Peak, 30), (60, FpsMode.Peak, 30),
                     (24, FpsMode.Fixed, 30), (60, FpsMode.Fixed, 30), (60, FpsMode.SameAsSource, 60)
                 })
        {
            RunExtra($"{fps} fps -> {mode}", () =>
            {
                string output = Out($"{fps}-{mode}.mp4");
                service.TranscodeAsync(Out($"{fps}.avi"), output, Options(mode)).GetAwaiter().GetResult();
                CheckTiming(output, 2, expected * 2);
            });
        }

        RunExtra("Peak after sub-frame trim preserves video delay", () =>
        {
            string encoded = Out("source-24.mp4");
            service.TranscodeAsync(Out("24.avi"), encoded, Options(FpsMode.SameAsSource)).GetAwaiter().GetResult();
            var options = Options(FpsMode.Peak);
            options.TrimStartSeconds = 0.01;
            string output = Out("peak-trim.mp4");
            service.TranscodeAsync(encoded, output, options).GetAwaiter().GetResult();
            CheckTiming(output, 1.99, 47, videoStart: 1d / 24 - 0.01);
        });

        RunExtra("manual fractional Peak", () =>
        {
            var options = Options(FpsMode.Peak);
            options.FpsValue = 23.976;
            string output = Out("peak-fractional.mp4");
            service.TranscodeAsync(Out("60.avi"), output, options).GetAwaiter().GetResult();
            CheckTiming(output, 2, 48);
        });

        foreach (VideoCodec codec in new[] { VideoCodec.H265, VideoCodec.Mpeg4, VideoCodec.Av1Aom, VideoCodec.Av1Svt })
        {
            RunExtra($"Peak {codec}", () =>
            {
                var options = Options(FpsMode.Peak);
                options.VideoCodec = codec;
                string output = Out($"peak-{codec}.mp4");
                service.TranscodeAsync(Out("60.avi"), output, options).GetAwaiter().GetResult();
                CheckTiming(output, 2, 60);
            });
        }

        // 低速段接高速段，整体平均仅 30 fps，不能根据平均值提前跳过限帧。
        VideoConcatSegment[] segments = [new(Out("15.avi"), 1, 0, null), new(Out("60.avi"), 1, 0, 1)];
        string vfr = Out("vfr.mp4");
        RunExtra("VFR mixed-rate source", () =>
        {
            service.ConcatTranscodeAsync(segments, vfr, Options(FpsMode.SameAsSource)).GetAwaiter().GetResult();
            CheckTiming(vfr, 3, 90, 30);
        });
        foreach (bool concat in new[] { true, false })
        {
            RunExtra($"VFR 15+60 fps -> Peak (concat={concat})", () =>
            {
                string output = Out(concat ? "peak-concat.mp4" : "peak-vfr.mp4");
                if (concat)
                    service.ConcatTranscodeAsync(segments, output, Options(FpsMode.Peak)).GetAwaiter().GetResult();
                else
                    service.TranscodeAsync(vfr, output, Options(FpsMode.Peak)).GetAwaiter().GetResult();
                CheckTiming(output, 3, 60, 30);
            });
        }

        RunExtra("VFR same as source retains fast segment", () =>
        {
            string output = Out("same-vfr.mp4");
            service.TranscodeAsync(vfr, output, Options(FpsMode.SameAsSource)).GetAwaiter().GetResult();
            CheckTiming(output, 3, 90, 30);
        });

        static void CheckTiming(string path, double seconds, int count, int? firstTwoSeconds = null, double videoStart = 0)
        {
            var timings = ReadTrackTimings(path);
            var pts = ReadVideoTimes(path);
            Console.WriteLine($"timings {Path.GetFileName(path)}: {timings}, frames={pts.Count}, first2s={pts.Count(t => t < 2)}");
            if (pts.Count != count || pts.Distinct().Count() != count ||
                (firstTwoSeconds.HasValue && pts.Count(t => t < 2) != firstTwoSeconds) ||
                Math.Abs(timings.VideoStart - videoStart) > 0.002 || Math.Abs(timings.AudioStart) > 0.002 ||
                Math.Abs(timings.VideoStart + timings.VideoDuration - seconds) > 0.04 || Math.Abs(timings.AudioDuration - seconds) > 0.025)
                throw new InvalidOperationException($"Expected {count} frames, {seconds:F3}s and aligned audio");
        }
    }

    private static unsafe List<double> ReadVideoTimes(string file)
    {
        AVFormatContext* input = null;
        AVPacket* packet = ffmpeg.av_packet_alloc();
        try
        {
            if (packet == null || ffmpeg.avformat_open_input(&input, file, null, null) < 0 || ffmpeg.avformat_find_stream_info(input, null) < 0)
                throw new InvalidOperationException($"Cannot read {file}");
            int index = ffmpeg.av_find_best_stream(input, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, null, 0);
            if (index < 0) throw new InvalidOperationException($"No video stream in {file}");
            var pts = new List<double>();
            double tick = ffmpeg.av_q2d(input->streams[index]->time_base);
            int result;
            while ((result = ffmpeg.av_read_frame(input, packet)) >= 0)
            {
                if (packet->stream_index == index) pts.Add(packet->pts * tick);
                ffmpeg.av_packet_unref(packet);
            }
            if (result != ffmpeg.AVERROR_EOF) throw new InvalidOperationException($"Cannot read packet in {file}");
            return pts;
        }
        finally
        {
            ffmpeg.av_packet_free(&packet);
            ffmpeg.avformat_close_input(&input);
        }
    }
}
