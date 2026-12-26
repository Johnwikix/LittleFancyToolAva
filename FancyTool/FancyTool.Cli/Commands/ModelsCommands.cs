using FancyToolAva.Models;
using FancyToolAva.Services;

namespace FancyToolAva.Cli.Commands;

internal static class ModelsCommands
{
    public static void Register(Dictionary<string, Func<CliContext, Task<int>>> map)
    {
        map["models list"] = ListAsync;
        map["models install"] = InstallAsync;
        map["models dir"] = DirAsync;
    }

    private static Task<int> ListAsync(CliContext ctx)
    {
        ctx.LoadModelPreferences();
        var image = Enum.GetValues<SuperResolutionModel>().Select(model =>
        {
            ModelManifestEntry entry = ModelManifest.GetImageModel(model);
            string path = Path.Combine(AppPaths.ModelsDirectory, entry.FileName);
            return new { name = ToImageName(model), model = model.ToString(), file = entry.FileName, path, installed = new FileInfo(path) is { Exists: true, Length: > 0 } };
        }).ToList();

        var videoSr = VideoSrModelCatalog.Models.Select(definition =>
        {
            string path = Path.Combine(AppPaths.ModelsDirectory, "VideoSr", definition.FullPrecision.FileName);
            return new { name = ToVideoSrName(definition.Model), model = definition.Model.ToString(), file = definition.FullPrecision.FileName, path, installed = new FileInfo(path) is { Exists: true, Length: > 0 } };
        }).ToList();

        var interpolation = Enum.GetValues<VideoInterpolationModel>().Select(model =>
        {
            string fileName = VideoInterpolationService.GetModel(model).FileName;
            string path = Path.Combine(AppPaths.ModelsDirectory, "Interpolation", fileName);
            return new { name = model == VideoInterpolationModel.Rife425Lite ? "rife425-lite" : "rife425", model = model.ToString(), file = fileName, path, installed = new FileInfo(path) is { Exists: true, Length: > 0 } };
        }).ToList();

        if (ctx.Json)
        {
            ctx.WriteJson(new
            {
                modelDirectory = AppPaths.ModelsDirectory,
                image,
                videoSuperResolution = videoSr,
                interpolation,
            });
        }
        else
        {
            ctx.WriteResult(
                (ctx.Zh ? "模型目录: " : "Model directory: ") + AppPaths.ModelsDirectory + "\n\n" +
                Format("image", image.Select(i => (i.name, i.installed))) +
                Format("video-sr", videoSr.Select(i => (i.name, i.installed))) +
                Format("interpolation", interpolation.Select(i => (i.name, i.installed))));
        }
        return Task.FromResult(0);
    }

    private static string Format(string title, IEnumerable<(string Name, bool Installed)> items) =>
        title + ":\n" + string.Join("\n", items.Select(i => $"  {(i.Installed ? "[x]" : "[ ]")} {i.Name}")) + "\n";

    private static async Task<int> InstallAsync(CliContext ctx)
    {
        // 先验证所有选择，避免拼写错误时已启动其他模型下载。
        SuperResolutionModel[] images = SelectModels(ctx.Args.Get("--image"), name => ParseImageModel(name, ctx.Zh));
        VideoSrModel[] videos = SelectModels(ctx.Args.Get("--video-sr"), name => ParseVideoSrModel(name, ctx.Zh));
        VideoInterpolationModel[] interpolation = SelectModels(ctx.Args.Get("--interpolation"), value =>
            value.ToLowerInvariant() switch
            {
                "rife425" => VideoInterpolationModel.Rife425,
                "rife425-lite" => VideoInterpolationModel.Rife425Lite,
                _ => throw new CliUsageException(ctx.Zh ? $"未知的插帧模型 {value}。" : $"Unknown interpolation model {value}."),
            });
        if (images.Length + videos.Length + interpolation.Length == 0)
            throw new CliUsageException(ctx.Zh
                ? "指定 --image、--video-sr 或 --interpolation。"
                : "Specify --image, --video-sr, or --interpolation.");
        if (ctx.Args.Get("--dir") is { } directory) AppPaths.InitializeModelsDirectory(directory);
        else ctx.LoadModelPreferences();

        var installed = new List<string>();
        var errors = new List<object>();
        var progress = new DownloadProgress(ctx);
        if (images.Length > 0)
        {
            var downloader = ctx.Get<ModelDownloadService>();
            foreach (var image in images)
            {
                var entry = ModelManifest.GetImageModel(image);
                await InstallOneAsync(entry.FileName, () =>
                    downloader.EnsureModelsAsync([entry], AppPaths.ModelsDirectory, progress, ctx.CancellationToken)).ConfigureAwait(false);
            }
        }
        if (videos.Length > 0)
        {
            var service = ctx.Get<IVideoSuperResolutionService>();
            service.DownloadProgressChanged += progress.Report;
            try
            {
                foreach (var video in videos)
                    await InstallOneAsync(VideoSrModelCatalog.Get(video).FullPrecision.FileName,
                        () => service.EnsureModelAsync(video, ctx.CancellationToken)).ConfigureAwait(false);
            }
            finally { service.DownloadProgressChanged -= progress.Report; }
        }
        if (interpolation.Length > 0)
        {
            var service = ctx.Get<IVideoInterpolationService>();
            service.DownloadProgressChanged += progress.Report;
            try
            {
                foreach (var model in interpolation)
                    await InstallOneAsync(VideoInterpolationService.GetModel(model).FileName,
                        () => service.EnsureModelAsync(model, ctx.CancellationToken)).ConfigureAwait(false);
            }
            finally { service.DownloadProgressChanged -= progress.Report; }
        }

        if (ctx.Json) ctx.WriteJson(new { modelDirectory = AppPaths.ModelsDirectory, installed, failed = errors.Count, errors });
        else if (installed.Count != 0) ctx.WriteResult((ctx.Zh ? "已安装 " : "Installed ") + string.Join(", ", installed));
        return errors.Count == 0 ? 0 : 1;

        async Task InstallOneAsync(string name, Func<Task> action)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            try
            {
                await action().ConfigureAwait(false);
                installed.Add(name);
            }
            catch (OperationCanceledException) when (ctx.CancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                errors.Add(new { name, error = ex.Message });
                if (!ctx.Json) ctx.Error($"{name} - {ex.Message}");
            }
            finally { ctx.ProgressDone(); }
        }
    }

    private sealed class DownloadProgress(CliContext ctx) : IProgress<ModelDownloadProgress>
    {
        public void Report(ModelDownloadProgress value)
        {
            if (value.TotalBytes is > 0)
                ctx.ProgressReporter?.Report((double)value.BytesDownloaded / value.TotalBytes.Value);
        }
    }

    private static T[] SelectModels<T>(string? value, Func<string, T> parse) where T : struct, Enum =>
        value is null ? [] : value.Equals("all", StringComparison.OrdinalIgnoreCase) ? Enum.GetValues<T>() : [parse(value)];

    private static async Task<int> DirAsync(CliContext ctx)
    {
        string? directory = ctx.Args.Get("--set");
        bool reset = ctx.Args.GetBool("--reset");
        if (directory is not null && reset)
            throw new CliUsageException(ctx.Zh ? "--set 与 --reset 不能同时使用。" : "Use either --set or --reset.");
        if (directory is not null || reset)
            await CliPreferences.SaveModelDirectoryAsync(ctx, directory).ConfigureAwait(false);
        else
            ctx.LoadModelPreferences();
        if (ctx.Json) ctx.WriteJson(new { modelDirectory = AppPaths.ModelsDirectory });
        else ctx.WriteResult(AppPaths.ModelsDirectory);
        return 0;
    }

    internal static SuperResolutionModel ParseImageModel(string value, bool zh) => value.ToLowerInvariant() switch
    {
        "realesrgan-x4plus" or "realesrgan-x4plus-fp16" => SuperResolutionModel.RealEsrganX4Plus,
        "realesrgan-x4plus-anime" => SuperResolutionModel.RealEsrganX4PlusAnime,
        "realesr-general-x4v3" or "realesrgan-general-x4v3" => SuperResolutionModel.RealEsrganGeneralX4V3,
        "clearreality" or "span-clearreality" or "4x-clearrealityv1" => SuperResolutionModel.SpanClearRealityV1,
        _ => throw new CliUsageException(zh ? $"未知的图像超分模型 {value}。" : $"Unknown image model: {value}"),
    };

    internal static VideoSrModel ParseVideoSrModel(string value, bool zh) => value.ToLowerInvariant() switch
    {
        "anime4k-cnn-s" => VideoSrModel.Anime4KCnnS,
        "anime4k-cnn-m" => VideoSrModel.Anime4KCnnM,
        "fsrcnnx-s" => VideoSrModel.FsrcnnxS,
        "fsrcnnx-m" => VideoSrModel.FsrcnnxM,
        "ravu-lite-r2" => VideoSrModel.RavuLiteR2,
        "ravu-lite-r3" => VideoSrModel.RavuLiteR3,
        _ => throw new CliUsageException(zh ? $"未知的视频超分模型 {value}。" : $"Unknown video SR model: {value}"),
    };

    private static string ToImageName(SuperResolutionModel model) => model switch
    {
        SuperResolutionModel.RealEsrganX4Plus => "realesrgan-x4plus",
        SuperResolutionModel.RealEsrganX4PlusAnime => "realesrgan-x4plus-anime",
        SuperResolutionModel.RealEsrganGeneralX4V3 => "realesr-general-x4v3",
        SuperResolutionModel.SpanClearRealityV1 => "clearreality",
        _ => model.ToString(),
    };

    private static string ToVideoSrName(VideoSrModel model) => model switch
    {
        VideoSrModel.Anime4KCnnS => "anime4k-cnn-s",
        VideoSrModel.Anime4KCnnM => "anime4k-cnn-m",
        VideoSrModel.FsrcnnxS => "fsrcnnx-s",
        VideoSrModel.FsrcnnxM => "fsrcnnx-m",
        VideoSrModel.RavuLiteR2 => "ravu-lite-r2",
        VideoSrModel.RavuLiteR3 => "ravu-lite-r3",
        _ => model.ToString(),
    };
}
