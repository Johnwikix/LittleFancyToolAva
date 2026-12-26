using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using FancyToolAva.Services;

namespace FancyToolAva.ViewModels;

/// <summary>
/// 旧版页面状态和转码参数使用英文标识。选项保留稳定的索引，切换语言只更新可见文案。
/// 预设的分辨率、编码器和数字单位保持原样。
/// </summary>
public sealed class MediaOption : ObservableObject
{
    internal string Value { get; }
    private readonly string? _key;
    private readonly string? _argument;

    private MediaOption(string value, string? key, string? argument = null)
    {
        Value = value;
        _key = key;
        _argument = argument;
        Refresh();
    }

    public string Label { get; private set => SetProperty(ref field, value); } = string.Empty;

    public override string ToString() => Label;

    internal void Refresh()
    {
        Label = _key == null ? Value : _argument == null
            ? LocalizationRegistry.Get(_key)
            : LocalizationRegistry.Get(_key, _argument);
    }

    internal static MediaOption[] Audio(IEnumerable<string> labels) => labels.Select(value => value switch
    {
        "Auto" => new MediaOption(value, "AudioTranscode.Depth_Auto"),
        "16-bit" => new MediaOption(value, "AudioTranscode.Depth_16"),
        "24-bit" => new MediaOption(value, "AudioTranscode.Depth_24"),
        "32-bit int" => new MediaOption(value, "AudioTranscode.Depth_32"),
        "32-bit float" => new MediaOption(value, "AudioTranscode.Depth_Float"),
        "Same as Source" => new MediaOption(value, "AudioTranscode.SampleRate_Source"),
        _ => new MediaOption(value + " Hz", null)
    }).ToArray();

    internal static MediaOption[] Video(IEnumerable<string> labels) => labels.Select(VideoOption).ToArray();

    internal static MediaOption[] Speeds(IEnumerable<string> labels) =>
        labels.Select(value => new MediaOption(value, "VideoTranscode.Speed_" + value)).ToArray();

    internal static void UpdateCodecs(ObservableCollection<MediaOption> options, IReadOnlyList<string> labels)
    {
        // 每种容器只有少量编码器。保留仍适用的选择，移动现有项并在尾部移除失效项。
        for (int i = 0; i < labels.Count; i++)
        {
            string value = labels[i];
            int index = i;
            while (index < options.Count && options[index].Value != value) index++;
            if (index == options.Count)
                options.Insert(i, value == "None" ? new MediaOption(value, "VideoTranscode.Choice_NoAudio") : VideoOption(value));
            else if (index != i)
                options.Move(index, i);
        }
        while (options.Count > labels.Count) options.RemoveAt(options.Count - 1);
    }

    private static MediaOption VideoOption(string value)
    {
        if (value.StartsWith("Fast ", StringComparison.Ordinal))
            return new(value, "VideoTranscode.Choice_Fast", value[5..]);
        if (value.StartsWith("HQ ", StringComparison.Ordinal))
            return new(value, "VideoTranscode.Choice_HighQuality", value[3..]);

        return new(value, value switch
        {
            "Custom" => "VideoTranscode.Choice_Custom",
            "Software (CPU)" => "VideoTranscode.Choice_Software",
            "CRF / Quality" => "VideoTranscode.Choice_Crf",
            "Bitrate" => "VideoTranscode.Choice_Bitrate",
            "Copy" => "VideoTranscode.Choice_Copy",
            "None" => "VideoTranscode.Choice_None",
            "Fit Within" => "VideoTranscode.Choice_Fit",
            "Exact" => "VideoTranscode.Choice_Exact",
            "Fix Width" => "VideoTranscode.Choice_Width",
            "Fix Height" => "VideoTranscode.Choice_Height",
            "Same as Source" => "VideoTranscode.Choice_Source",
            "Fixed" => "VideoTranscode.Choice_Fixed",
            "Peak (max)" => "VideoTranscode.Choice_Peak",
            "Light (hqdn3d)" => "VideoTranscode.Choice_Light",
            "Medium" => "VideoTranscode.Choice_Medium",
            "Strong" => "VideoTranscode.Choice_Strong",
            "diff" => "VideoTranscode.Choice_GifDiff",
            "single" => "VideoTranscode.Choice_GifSingle",
            _ => null
        });
    }
}
