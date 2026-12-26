namespace FancyToolAva.Models;

/// <summary>音视频队列共同的输入快照与行状态。仅 UI 工作循环更新可绑定属性。</summary>
internal interface IMediaFileItem
{
    string FilePath { get; }
    string? RootFolder { get; }
    FileStatus Status { get; set; }
    string? ErrorMessage { get; set; }
    double Progress { get; set; }
}
