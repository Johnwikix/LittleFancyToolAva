using FancyToolAva.Models;
using FancyToolAva.Services;
using FFmpeg.AutoGen;
using Microsoft.Extensions.Logging.Abstractions;

namespace FfmpegSmokeTest;

internal static partial class Program
{
    /// <summary>使用真实编码器、文件和同步进度回调覆盖从解码到落盘的边界。</summary>
    private static void RunIntegrityCases(VideoTranscodeService service, string sample, string workDir)
    {
        string root = Path.Combine(workDir, "integrity");
        Directory.CreateDirectory(root);
        string Out(string name) => Path.Combine(root, name);
        VideoTranscodeOptions Options() => new() { Preset = PresetLevel.Ultrafast, Crf = 32, AudioBitrateKbps = 128 };
        var audio = new AudioConvertService(NullLogger<AudioConvertService>.Instance);

        RunExtra("stereo AAC retains channels", () =>
        {
            string source = Out("stereo.avi");
            WriteTestAvi(source, 160, 120, 10, 2, channels: 2);
            string output = Out("stereo.mp4");
            service.TranscodeAsync(source, output, Options()).GetAwaiter().GetResult();
            int? actual = audio.ProbeAsync(output).GetAwaiter().GetResult()?.Channels;
            if (actual != 2) throw new InvalidOperationException($"Expected stereo, got {actual} channels");
        });

        RunExtra("96 kHz surround snaps to MP3 stereo 48 kHz", () =>
        {
            string source = Out("surround.avi");
            WriteTestAvi(source, 160, 120, 10, 2, channels: 6, sampleRate: 96000);
            string output = Out("surround.mp4");
            var options = Options();
            options.AudioCodec = AudioCodec.Mp3;
            service.TranscodeAsync(source, output, options).GetAwaiter().GetResult();
            var probe = audio.ProbeAsync(output).GetAwaiter().GetResult();
            if (probe is not { Channels: 2, SampleRate: 48000 })
                throw new InvalidOperationException($"Expected stereo 48 kHz, got {probe?.Channels} ch {probe?.SampleRate} Hz");
        });

        RunExtra("video preserves unrelated tmp file", () =>
        {
            string neighbor = Out("kept.tmp.mp4");
            File.WriteAllText(neighbor, "keep");
            service.TranscodeAsync(sample, Out("kept.mp4"), Options()).GetAwaiter().GetResult();
            AssertPreserved(neighbor);
        });

        foreach (bool concat in new[] { false, true })
        {
            string name = concat ? "concat" : "video";
            Task Convert(string output, VideoTranscodeOptions options, CancellationToken ct = default,
                IProgress<VideoEncodingProgress>? statistics = null)
                => concat
                    ? service.ConcatTranscodeAsync([new VideoConcatSegment(sample, 1, 0, null)], output,
                        options, ct: ct, statistics: statistics)
                    : service.TranscodeAsync(sample, output, options, ct: ct, statistics: statistics);
            RunExtra($"{name} cancels before output commit", () =>
            {
                string output = Out($"{name}-canceled.mp4");
                File.WriteAllText(output, "keep");
                var initial = Directory.GetFiles(root).Order().ToArray();
                using var source = new CancellationTokenSource();
                try
                {
                    Convert(output, Options(), source.Token, new CancelOnCompletion(source)).GetAwaiter().GetResult();
                    throw new InvalidOperationException("Cancellation was ignored");
                }
                catch (OperationCanceledException) when (source.IsCancellationRequested) { }
                AssertPreserved(output);
                if (!Directory.GetFiles(root).Order().SequenceEqual(initial))
                    throw new InvalidOperationException("Temporary file left after cancellation");
                Convert(output, Options()).GetAwaiter().GetResult();
                Verify(output, VideoCodec.H264, AudioCodec.Aac);
            });

            RunExtra($"{name} respects no overwrite", () =>
            {
                string output = Out($"{name}-protected.mp4");
                File.WriteAllText(output, "keep");
                var options = Options();
                options.OverwriteOutput = false;
                try
                {
                    Convert(output, options).GetAwaiter().GetResult();
                    throw new InvalidOperationException("Existing output overwritten");
                }
                catch (IOException) { }
                AssertPreserved(output);
            });
        }

        RunExtra("empty video interval cannot replace a file", () =>
        {
            string output = Out("empty.mp4");
            File.WriteAllText(output, "keep");
            var options = Options();
            options.TrimStartSeconds = 0.01;
            options.TrimEndSeconds = 0.02;
            try { service.TranscodeAsync(sample, output, options).GetAwaiter().GetResult(); }
            catch (InvalidOperationException) { }
            AssertPreserved(output);
        });

        RunExtra("truncated input cannot replace a file", () =>
        {
            string source = Out("truncated.avi");
            File.Copy(sample, source, overwrite: true);
            using (var stream = File.OpenWrite(source)) stream.SetLength(stream.Length / 2 + 1024);
            string output = Out("truncated.mp4");
            File.WriteAllText(output, "keep");
            try { service.TranscodeAsync(source, output, Options()).GetAwaiter().GetResult(); }
            catch (InvalidOperationException) { }
            AssertPreserved(output);
        });

        RunExtra("concurrent no-overwrite writers commit exactly once", () =>
        {
            string target = Out($"race-{Guid.NewGuid():N}.mp4");
            var before = Directory.GetFiles(root).Order().ToArray();
            async Task<bool> ConvertAsync()
            {
                var options = Options();
                options.OverwriteOutput = false;
                try
                {
                    await service.TranscodeAsync(sample, target, options);
                    return true;
                }
                catch (IOException) { return false; }
            }
            bool[] committed = Task.WhenAll(ConvertAsync(), ConvertAsync()).GetAwaiter().GetResult();
            if (committed.Count(ok => ok) != 1
                || !Directory.GetFiles(root).Order().SequenceEqual(before.Append(target).Order()))
                throw new InvalidOperationException("Concurrent output lost the winner or left a temporary file");
            Verify(target, VideoCodec.H264, AudioCodec.Aac);
        });

        RunExtra("parallel x265 two-pass encodes isolate statistics", () =>
        {
            string[] Stats() => Directory.GetFiles(Directory.GetCurrentDirectory(), "x265_2pass.log*").Order().ToArray();
            var before = Stats();
            async Task ConvertAsync(int seconds)
            {
                string target = Out($"parallel-{seconds}.mkv");
                var options = new VideoTranscodeOptions
                {
                    Container = VideoContainer.Mkv, VideoCodec = VideoCodec.H265, AudioCodec = AudioCodec.None,
                    RateControl = RateControlMode.Bitrate, VideoBitrateKbps = 300 * seconds,
                    TwoPassEnabled = true, Preset = PresetLevel.Ultrafast, TrimEndSeconds = seconds,
                };
                await service.TranscodeAsync(sample, target, options);
                var probe = await service.ProbeAsync(target);
                if (probe is not { VideoCodec: "hevc", HasAudio: false }
                    || Math.Abs(probe.DurationMs - seconds * 1000) > 100)
                    throw new InvalidOperationException($"Unexpected x265 output: {probe}");
            }
            Task.WhenAll(ConvertAsync(1), ConvertAsync(2)).GetAwaiter().GetResult();
            if (!Stats().SequenceEqual(before)) throw new InvalidOperationException("x265 left statistics in the working directory");
        });

        RunExtra("mixed copy trim retains common A/V window", () =>
        {
            string source = Out("trim-source.mp4");
            service.TranscodeAsync(sample, source, Options()).GetAwaiter().GetResult();
            foreach (bool videoCopy in new[] { false, true })
            {
                string output = Out($"trim-{videoCopy}.mp4");
                var options = Options();
                if (videoCopy) options.VideoCodec = VideoCodec.Copy;
                else options.AudioCodec = AudioCodec.Copy;
                options.TrimStartSeconds = 0.5;
                options.TrimEndSeconds = 1.5;
                service.TranscodeAsync(source, output, options).GetAwaiter().GetResult();
                var streams = ReadTrackTimings(output);
                if (Math.Abs(streams.VideoDuration - streams.AudioDuration) > 0.07
                    || Math.Abs(streams.VideoStart - streams.AudioStart) > 0.07)
                    throw new InvalidOperationException($"video copy={videoCopy}, video/audio timings: {streams}");
            }
        });

        RunExtra("remux B frames preserves start offset and monotonic progress", () =>
        {
            string source = Out("bframes-source.mp4");
            var options = Options();
            options.Preset = PresetLevel.Medium;
            service.TranscodeAsync(sample, source, options).GetAwaiter().GetResult();
            string output = Out("bframes-remux.mp4");
            var values = new List<double>();
            service.TranscodeAsync(source, output, CopyOptions(VideoContainer.Mp4, VideoCodec.Copy, AudioCodec.Copy),
                new CaptureProgress<double>(values)).GetAwaiter().GetResult();
            var original = ReadTrackTimings(source);
            var actual = ReadTrackTimings(output);
            if (Math.Abs(actual.VideoStart - original.VideoStart) > 0.01 || Math.Abs(actual.AudioStart - original.AudioStart) > 0.01)
                throw new InvalidOperationException($"timings changed from {original} to {actual}");
            if (!values.SequenceEqual(values.Order()) || values.Count(p => p >= 1) != 1 || values[^1] != 1)
                throw new InvalidOperationException("Progress regressed or completed early");
        });

        static void AssertPreserved(string path)
        {
            if (!File.Exists(path) || File.ReadAllText(path) != "keep")
                throw new InvalidOperationException($"Lost existing file {Path.GetFileName(path)}");
        }
    }

    private sealed class CancelOnCompletion(CancellationTokenSource source) : IProgress<VideoEncodingProgress>
    {
        public void Report(VideoEncodingProgress value)
        {
            if (value.ProcessedFrames > 0 && value.TotalFrames == value.ProcessedFrames) source.Cancel();
        }
    }

    private static unsafe (double VideoStart, double VideoDuration, double AudioStart, double AudioDuration) ReadTrackTimings(string path)
    {
        AVFormatContext* input = null;
        try
        {
            if (ffmpeg.avformat_open_input(&input, path, null, null) < 0 || ffmpeg.avformat_find_stream_info(input, null) < 0)
                throw new InvalidOperationException($"Cannot probe {path}");
            int v = ffmpeg.av_find_best_stream(input, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, null, 0);
            int a = ffmpeg.av_find_best_stream(input, AVMediaType.AVMEDIA_TYPE_AUDIO, -1, -1, null, 0);
            if (v < 0 || a < 0) throw new InvalidOperationException($"Missing stream in {path}");
            AVStream* video = input->streams[v];
            AVStream* audio = input->streams[a];
            double vTb = ffmpeg.av_q2d(video->time_base);
            double aTb = ffmpeg.av_q2d(audio->time_base);
            return (video->start_time * vTb, video->duration * vTb, audio->start_time * aTb, audio->duration * aTb);
        }
        finally
        {
            if (input != null) ffmpeg.avformat_close_input(&input);
        }
    }
}
