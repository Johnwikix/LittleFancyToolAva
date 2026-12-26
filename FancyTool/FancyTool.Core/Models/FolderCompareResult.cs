using FancyToolAva.Services;

namespace FancyToolAva.Models;

public enum CompareState
{
    Match,
    Different,
    SourceOnly,
    TargetOnly,
    Error
}

/// <summary>后台完成后一次性发布，列表虚拟化时按需取当前语言的状态文案。</summary>
public sealed class FolderCompareResult
{
    public string RelativePath { get; init; } = string.Empty;
    public CompareState State { get; set; }
    public string? SourceDetail { get; set; }
    public string? TargetDetail { get; set; }

    public string StateDisplay => LocalizationRegistry.Get(State switch
    {
        CompareState.Match => "FolderCompare.State_Match",
        CompareState.Different => "FolderCompare.State_Different",
        CompareState.SourceOnly => "FolderCompare.State_SourceOnly",
        CompareState.TargetOnly => "FolderCompare.State_TargetOnly",
        _ => "FolderCompare.State_Error"
    });
}
