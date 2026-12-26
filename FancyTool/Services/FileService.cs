using FancyToolAva.Models;
using FancyToolAva.Utils;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace FancyToolAva.Services;

public class FileService
{
    private readonly string _filePath;
    private readonly StateFileRevision _revision;
    private readonly ILogger<FileService> _logger;
    internal bool HasUnreadableState { get; private set; }

    public class PersistedState
    {
        public AppPreferences? Preferences { get; set; }
    }

    public FileService(ILogger<FileService> logger)
    {
        _logger = logger;
        _filePath = Path.Combine(AppPaths.DataDirectory, "preferences.json");
        _revision = new StateFileRevision(_filePath);
    }

    public void SaveState(AppObserveModel model)
    {
        using var lease = StateFileLock.Acquire(Path.GetDirectoryName(_filePath)!);
        SaveUnderLock(model);
    }

    internal void SaveUnderLock(AppObserveModel model)
    {
        if (HasUnreadableState && File.Exists(_filePath))
            throw new IOException(LocalizationRegistry.Get("Settings.Msg_UnreadablePreferences", _filePath));
        var state = new PersistedState { Preferences = model.Preferences };
        _revision.Commit(JsonSerializer.SerializeToUtf8Bytes(state, PersistedStateJsonContext.Default.PersistedState));
    }

    // 旧实例撤回明文保存许可时，只修改磁盘上的这一项，不还原旧的模型目录或其他偏好。
    internal void DisableSavedInputsUnderLock()
    {
        _revision.TransformLatest(data =>
        {
            var root = data.IsEmpty && !File.Exists(_filePath) ? new JsonObject() :
                JsonNode.Parse(data) as JsonObject ?? throw new JsonException(_filePath);
            root["Preferences"] ??= new JsonObject();
            root["Preferences"]!["RememberToolInputs"] = false;
            return JsonSerializer.SerializeToUtf8Bytes(root, PersistedStateJsonContext.Default.JsonObject);
        }, create: true);
    }

    public PersistedState? LoadState()
    {
        HasUnreadableState = File.Exists(_filePath);
        if (!HasUnreadableState) return null;
        try
        {
            var result = JsonSerializer.Deserialize(_revision.Read(), PersistedStateJsonContext.Default.PersistedState);
            HasUnreadableState = result == null;
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "无法加载偏好文件 {Path}", _filePath);
            return null;
        }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(FileService.PersistedState))]
[JsonSerializable(typeof(AppPreferences))]
[JsonSerializable(typeof(JsonObject))]
internal partial class PersistedStateJsonContext : JsonSerializerContext
{
}
