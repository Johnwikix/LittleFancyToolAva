using FancyToolAva.Services;
using FancyToolAva.Utils;

namespace FancyToolAva.Cli.Commands;

internal static class ImageCommands
{
    public static void Register(Dictionary<string, Func<CliContext, Task<int>>> map)
    {
        map["image base64"] = Base64Commands.EncodeAsync;
        map["image from-base64"] = ImageFromBase64Async;
        map["image convert"] = ConvertAsync;
    }

    private static async Task<int> ImageFromBase64Async(CliContext ctx)
    {
        string? output = ctx.Args.Get("--out");
        if (output is null && !ctx.Json)
            throw new CliUsageException(ctx.Zh ? "需要 -o/--out 指定 PNG 输出路径。" : "-o/--out is required for PNG output.");
        if (output is not null) ctx.PrepareOutput(output);
        string base64 = await ctx.ReadTextAsync(ImageConversionService.MaxBase64Chars).ConfigureAwait(false);
        var service = ctx.Get<IImageConversionService>();
        byte[] png;
        try
        {
            png = await service.Base64ToPngAsync(base64, ctx.CancellationToken).ConfigureAwait(false);
        }
        catch (FormatException)
        {
            throw new CliUsageException(ctx.Zh ? "输入不是有效的 Base64。" : "Input is not valid Base64.");
        }
        await ctx.WriteOutputAsync(png, output).ConfigureAwait(false);
        return 0;
    }

    private static Task<int> ConvertAsync(CliContext ctx)
    {
        var batch = new CliBatch(ctx, BatchInputFormats.Image);
        string format = (ctx.Args.Get("--format") ?? (batch.Output is null ? "png" : Path.GetExtension(batch.Output).TrimStart('.'))).ToLowerInvariant();
        format = format switch
        {
            "jpeg" => "jpg",
            "tif" => "tiff",
            "heif" => "heic",
            "jpg" or "png" or "gif" or "bmp" or "webp" or "tiff" or "dds" or "jxl" or "heic" or "ico" => format,
            _ => throw new CliUsageException(ctx.Zh ? $"不支持的图片格式 {format}。" : $"Unsupported image format {format}."),
        };
        int? maxDimension = ctx.Args.GetNullableInt("--max-dimension");
        int? scalePercent = ctx.Args.GetNullableInt("--scale-percent");
        if (maxDimension <= 0 || scalePercent is <= 0 or > 100 || (maxDimension.HasValue && scalePercent.HasValue))
            throw new CliUsageException(ctx.Zh
                ? "请指定正数 --max-dimension 或 1–100 的 --scale-percent。"
                : "Use a positive --max-dimension or --scale-percent in the range 1–100.");
        string? filter = ctx.Args.GetChoice("--filter", null, "lanczos", "mitchell", "catrom", "cubic", "triangle", "box");
        SuperResolutionModel? model = ctx.Args.Get("--sr-model") is { } name ? ModelsCommands.ParseImageModel(name, ctx.Zh) : null;
        int scale = ctx.Args.GetInt("--sr-scale", 4);
        if (scale is not (2 or 4))
            throw new CliUsageException(ctx.Zh ? "--sr-scale 必须为 2 或 4。" : "--sr-scale must be 2 or 4.");
        if (model is null && (ctx.Args.Has("--sr-scale") || ctx.Args.GetBool("--sr-use-npu")))
            throw new CliUsageException(ctx.Zh ? "超分选项需要 --sr-model。" : "Super-resolution options require --sr-model.");
        int icoSize = ctx.Args.GetInt("--ico-size", 256);
        if (!ImageConversionService.AvailableIcoSizes.Contains(icoSize) || (ctx.Args.Has("--ico-size") && format != "ico"))
            throw new CliUsageException(ctx.Zh ? "请为 ICO 图片指定受支持的尺寸。" : "Use a supported --ico-size for ICO output.");
        if (format == "ico" && (maxDimension.HasValue || scalePercent.HasValue || filter is not null || model.HasValue))
            throw new CliUsageException(ctx.Zh ? "ICO 使用 --ico-size 设置尺寸，不支持其他缩放或超分选项。" : "Use --ico-size for ICO. Other scaling and SR options do not apply.");

        ISuperResolutionService? sr = null;
        Task? preparation = null;
        var service = ctx.Get<IImageConversionService>();
        return batch.RunAsync(input => Path.ChangeExtension(input, format), async (input, output, progress) =>
        {
            if (format == "ico")
            {
                if (!await service.SaveAsIcoAsync(input, output, icoSize, ctx.CancellationToken, batch.Overwrite).ConfigureAwait(false))
                    throw new InvalidOperationException(ctx.Zh ? "ICO 编码失败。" : "ICO encoding failed.");
                return;
            }
            if (model.HasValue)
            {
                // 无有效输入时不下载模型，批内共享一次准备结果。
                if (preparation is null)
                {
                    ctx.LoadModelPreferences();
                    sr = ctx.Get<ISuperResolutionService>();
                    if (ctx.Args.Has("--sr-use-npu")) sr.PreferNpu = ctx.Args.GetBool("--sr-use-npu");
                    preparation = sr.PrepareModelAsync(model.Value, ctx.CancellationToken);
                }
                await preparation.ConfigureAwait(false);
            }
            await service.ConvertImageFormatAsync(input, output, format, ctx.CancellationToken, maxDimension, filter, progress,
                scalePercent, model, scale, sr, batch.Overwrite).ConfigureAwait(false);
        }, format);
    }
}
