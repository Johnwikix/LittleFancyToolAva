using System.Text.Json;
using System.Text.Json.Nodes;
using FancyToolAva.Services;
using FancyToolAva.Utils;

namespace FancyToolAva.Cli;

/// <summary>仅在需要模型时读取 GUI 的同一份偏好。保留未在 CLI 中声明的字段。</summary>
internal static class CliPreferences
{
    private static string FilePath => Path.Combine(AppPaths.DataDirectory, "preferences.json");

    public static void Load(ISuperResolutionPreferences target, bool zh)
    {
        var preferences = Read(zh, out _)["Preferences"]?.AsObject();
        AppPaths.InitializeModelsDirectory(preferences?["ModelStorageDirectory"]?.GetValue<string>());
        if (preferences?["UseSuperResolutionNpu"] is JsonValue npu && npu.TryGetValue(out bool enabled))
            target.UseSuperResolutionNpu = enabled;
        if (preferences?["SuperResolutionTileSizeIndex"] is JsonValue tile && tile.TryGetValue(out int index))
            target.SuperResolutionTileSizeIndex = Math.Clamp(index, 0, 3);
    }

    public static async Task SaveModelDirectoryAsync(CliContext ctx, string? directory)
    {
        JsonObject root = Read(ctx.Zh, out string? before);
        string fullPath = AppPaths.ResolveModelsDirectory(directory);
        Directory.CreateDirectory(fullPath);
        // 在持久化路径前验证可写性，且不移动旧目录中的模型。
        using (new AtomicOutputFile(Path.Combine(fullPath, "probe"))) { }
        if (root["Preferences"] is not JsonObject preferences)
        {
            preferences = new JsonObject();
            root["Preferences"] = preferences;
        }
        preferences["ModelStorageDirectory"] = directory is null ? string.Empty : fullPath;
        string path = FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var temporary = new AtomicOutputFile(path, privateFile: true);
        string text = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(temporary.TemporaryPath, text, ctx.CancellationToken).ConfigureAwait(false);
        // 与桌面端共用短期写锁。在锁内复核读到的版本并提交，不在持锁期间等待异步 I/O。
        using var stateLock = StateFileLock.Acquire(Path.GetDirectoryName(path)!);
        if (before is not null && !string.Equals(before, File.ReadAllText(path), StringComparison.Ordinal))
            throw new IOException(ctx.Zh ? "应用设置已被其他进程修改，请重试。" : "Settings changed in another process. Retry the command.");
        temporary.Commit(ctx.CancellationToken, overwrite: before is not null);
        AppPaths.InitializeModelsDirectory(fullPath);
    }

    private static JsonObject Read(bool zh, out string? text)
    {
        string path = FilePath;
        text = null;
        if (!File.Exists(path)) return new JsonObject();
        if (new FileInfo(path).Length > 5 * 1024 * 1024)
            throw new InvalidDataException(zh ? "应用设置文件过大。" : "The preferences file is too large.");
        text = File.ReadAllText(path);
        if (JsonNode.Parse(text) is not JsonObject root ||
            (root["Preferences"] is not null and not JsonObject))
            throw new InvalidDataException(zh ? "应用设置文件格式错误。" : "Invalid preferences file format.");
        return root;
    }
}
