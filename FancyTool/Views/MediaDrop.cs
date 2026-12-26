using Avalonia.Input;
using Avalonia.Platform.Storage;
using Serilog;

namespace FancyToolAva.Views;

internal static class MediaDrop
{
    // DragOver 高频触发，不应在 UI 线程探测磁盘或网络共享的可达性。
    public static bool HasFiles(DragEventArgs args) => args.DataTransfer.Contains(DataFormat.File);

    public static List<string> LocalPaths(DragEventArgs args)
    {
        var paths = new List<string>();
        foreach (var item in args.DataTransfer.Items)
        {
            if (!item.Contains(DataFormat.File)) continue;
            try
            {
                var file = item.TryGetFile();
                string? path = file?.TryGetLocalPath();
                if (string.IsNullOrEmpty(path) && file?.Path is { IsAbsoluteUri: true, IsFile: true } uri)
                    path = uri.LocalPath;
                if (!string.IsNullOrWhiteSpace(path)) paths.Add(path);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "拖入项无法解析为本地文件");
            }
        }
        return paths;
    }
}
