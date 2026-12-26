using CommunityToolkit.Mvvm.ComponentModel;
using FancyToolAva.Services;

namespace FancyToolAva.Models;

public enum EncryptionFileStatus
{
    Pending,
    Encrypting,
    Decrypting,
    Completed,
    Failed
}

public partial class EncryptionFileItem(string filePath) : BatchFileItem(filePath)
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusDisplay), nameof(ProgressDisplay))]
    public partial EncryptionFileStatus Status { get; set; }

    public override string StatusDisplay => Status switch
    {
        EncryptionFileStatus.Encrypting => LocalizationRegistry.Get("FileItem.Status_Encrypting"),
        EncryptionFileStatus.Decrypting => LocalizationRegistry.Get("FileItem.Status_Decrypting"),
        EncryptionFileStatus.Completed => LocalizationRegistry.Get("FileItem.Status_Done"),
        EncryptionFileStatus.Failed => FailureText,
        _ => LocalizationRegistry.Get("FileItem.Status_Pending")
    };

    public override string ProgressDisplay => Status switch
    {
        EncryptionFileStatus.Encrypting or EncryptionFileStatus.Decrypting => $" {Progress * 100:F0}%",
        EncryptionFileStatus.Completed => " 100%",
        _ => string.Empty
    };

    internal override void ResetStatus() => Status = EncryptionFileStatus.Pending;

    internal override void Complete(bool success) =>
        Status = success ? EncryptionFileStatus.Completed : EncryptionFileStatus.Failed;
}
