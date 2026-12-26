using FancyToolAva.AudioEnhancement;
using FancyToolAva.Models;
using FancyToolAva.Services;
using FancyToolAva.Utils;

namespace FancyToolAva.Cli.Commands;

internal static class AudioCommands
{
    public static void Register(Dictionary<string, Func<CliContext, Task<int>>> map)
    {
        map["audio probe"] = ProbeAsync;
        map["audio convert"] = ConvertAsync;
    }

    private static async Task<int> ProbeAsync(CliContext ctx)
    {
        string input = ctx.Args.Require("--input", ctx.Zh ? "需要 -i/--input。" : "-i/--input is required.");
        if (!File.Exists(input)) throw new FileNotFoundException(null, input);
        var service = ctx.Get<IAudioConvertService>();
        AudioProbeInfo? probe = await service.ProbeAsync(input, ctx.CancellationToken).ConfigureAwait(false);
        if (probe is null) throw new InvalidOperationException(ctx.Zh ? "找不到音频流。" : "No audio stream was found.");
        if (ctx.Json)
        {
            ctx.WriteJson(new
            {
                filePath = probe.FilePath,
                codec = probe.Codec,
                sampleRate = probe.SampleRate,
                channels = probe.Channels,
                bitDepth = probe.BitDepth,
                bitRateKbps = probe.BitRateKbps,
                durationMs = probe.DurationMs,
                isDsd = probe.IsDsd,
            });
        }
        else
        {
            ctx.WriteResult(probe.Display);
        }
        return 0;
    }

    private static Task<int> ConvertAsync(CliContext ctx)
    {
        var batch = new CliBatch(ctx, BatchInputFormats.Audio);
        AudioConvertFormat format = ParseFormat(ctx, batch.Output);
        string extension = AudioConvertService.GetExtension(format);
        var options = new AudioConvertOptions
        {
            Format = format,
            OverwriteOutput = batch.Overwrite,
            BitrateKbps = ctx.Args.GetInt("--bitrate", 320),
            BitDepth = ctx.Args.GetChoice("--bit-depth", "auto", "auto", "s16", "s24", "s32", "f32") switch
            {
                "s16" => AudioBitDepthMode.S16,
                "s24" => AudioBitDepthMode.S24,
                "s32" => AudioBitDepthMode.S32,
                "f32" => AudioBitDepthMode.F32,
                _ => AudioBitDepthMode.Auto,
            },
            SampleRateHz = ctx.Args.GetInt("--sample-rate", 0),
            EnableSpectralEnhancement = ctx.Args.GetBool("--enhance"),
            UpsamplingMultiplier = ctx.Args.GetInt("--upsample", 2),
            UpsamplingBackendId = ctx.Args.Get("--upsampling-backend") ?? AudioUpsamplingBackendRegistry.DefaultBackendId,
            GainDb = ctx.Args.GetDouble("--gain-db", 0),
            CopyMetadata = !ctx.Args.GetBool("--no-metadata"),
        };

        if (options.GainDb is < -30 or > 30 || options.UpsamplingMultiplier is not (1 or 2 or 4) ||
            options.SampleRateHz < 0 || options.BitrateKbps is < 16 or > 1000)
            throw new CliUsageException(ctx.Zh
                ? "音频增益须为 -30 到 30 dB，倍率为 1、2 或 4，采样率非负，码率为 16 到 1000 kbps。"
                : "Use -30 to 30 dB gain, 1/2/4 upsampling, non-negative sample rate and 16 to 1000 kbps bitrate.");
        if (options.EnableSpectralEnhancement && !AudioConvertService.IsLosslessOutput(format))
            throw new CliUsageException(ctx.Zh ? "升频仅支持无损输出格式。" : "Upsampling requires lossless output.");
        if (!options.EnableSpectralEnhancement && (ctx.Args.Has("--upsample") || ctx.Args.Has("--upsampling-backend")))
            throw new CliUsageException(ctx.Zh ? "升频选项需要 --enhance。" : "Upsampling options require --enhance.");
        if (options.EnableSpectralEnhancement)
        {
            try { ctx.Get<AudioUpsamplingBackendRegistry>().Get(options.UpsamplingBackendId); }
            catch (NotSupportedException ex) { throw new CliUsageException(ex.Message); }
        }
        var service = ctx.Get<IAudioConvertService>();
        return batch.RunAsync(input => Path.ChangeExtension(input, extension),
            (input, output, progress) => service.ConvertAsync(input, output, options, progress, ctx.CancellationToken),
            format.ToString());
    }

    private static AudioConvertFormat ParseFormat(CliContext ctx, string? output)
    {
        string? value = ctx.Args.Get("--format");
        string format = (value ?? (output is null ? "mp3" : Path.GetExtension(output).TrimStart('.'))).ToLowerInvariant();
        return format switch
        {
            "mp3" => AudioConvertFormat.Mp3,
            "m4a" or "aac" => AudioConvertFormat.AacM4a,
            "flac" => AudioConvertFormat.Flac,
            "alac" => AudioConvertFormat.AlacM4a,
            "wav" => AudioConvertFormat.Wav,
            "aiff" or "aif" => AudioConvertFormat.Aiff,
            "ogg" or "vorbis" => AudioConvertFormat.OggVorbis,
            "opus" => AudioConvertFormat.Opus,
            "wma" => AudioConvertFormat.Wma,
            "ac3" => AudioConvertFormat.Ac3,
            "mp2" => AudioConvertFormat.Mp2,
            _ => throw new CliUsageException(ctx.Zh ? $"不支持的音频格式 {format}。" : $"Unsupported audio format {format}."),
        };
    }
}
