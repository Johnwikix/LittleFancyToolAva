using CommunityToolkit.Mvvm.ComponentModel;
using FancyToolAva.Services;

namespace FancyToolAva.Models;

public partial class ImageFileItem(string filePath) : BatchFileItem(filePath)
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusDisplay), nameof(ProgressDisplay))]
    public partial FileStatus Status { get; set; }

    public override string StatusDisplay => Status switch
    {
        FileStatus.Converting => LocalizationRegistry.Get("FileItem.Status_Converting"),
        FileStatus.Completed => LocalizationRegistry.Get("FileItem.Status_Done"),
        FileStatus.Failed => FailureText,
        _ => LocalizationRegistry.Get("FileItem.Status_Pending")
    };

    public override string ProgressDisplay => Status switch
    {
        FileStatus.Converting => $" {Progress * 100:F0}%",
        FileStatus.Completed => " 100%",
        _ => string.Empty
    };

    internal override void ResetStatus() => Status = FileStatus.Pending;

    internal override void Complete(bool success) =>
        Status = success ? FileStatus.Completed : FileStatus.Failed;
}
