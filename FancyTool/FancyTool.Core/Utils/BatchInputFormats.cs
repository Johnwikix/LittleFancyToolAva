using System.Collections.Frozen;

namespace FancyToolAva.Utils;

/// <summary>图形界面选择器和命令行目录扫描共享扩展名。单个显式输入仍交由具体解码器判断。</summary>
public static class BatchInputFormats
{
    public static FrozenSet<string> Image { get; } = new[]
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".webp", ".tif", ".tiff", ".gif", ".ico", ".heif", ".dds", ".jxl", ".heic"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static FrozenSet<string> Audio { get; } = new[]
    {
        ".mp3", ".wav", ".flac", ".ogg", ".oga", ".m4a", ".m4b", ".aac", ".opus", ".wma",
        ".aiff", ".aif", ".ape", ".dsf", ".dff", ".wv", ".mpc", ".mp+", ".tta", ".tak",
        ".amr", ".awb", ".mka", ".caf", ".ac3", ".eac3", ".dts", ".dtshd", ".mp2", ".mid", ".aifc"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static FrozenSet<string> Video { get; } = new[]
    {
        ".mp4", ".mkv", ".mov", ".avi", ".flv", ".wmv", ".m4v", ".mpg", ".mpeg", ".3gp", ".gif", ".ts", ".mts", ".m2ts", ".webm"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
}
