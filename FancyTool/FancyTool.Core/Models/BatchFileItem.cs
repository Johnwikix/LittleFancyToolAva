using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FancyToolAva.Services;

namespace FancyToolAva.Models;

/// <summary>批量文件行仅由 UI 线程更新。移除动作交给列表所有者，运行中不可删除。</summary>
public abstract partial class BatchFileItem(string filePath) : ObservableObject
{
    public string FilePath { get; } = filePath;
    public string FileName => Path.GetFileName(FilePath);
    internal Action<BatchFileItem>? RemoveFromList { get; set; }

    [ObservableProperty]
    public partial string? OutputPath { get; internal set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusDisplay))]
    public partial string? ErrorMessage { get; internal set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressDisplay))]
    public partial double Progress { get; internal set; }

    [ObservableProperty]
    public partial bool IsLocked { get; internal set; }

    public abstract string StatusDisplay { get; }
    public abstract string ProgressDisplay { get; }
    internal abstract void ResetStatus();
    internal abstract void Complete(bool success);

    protected string FailureText => string.IsNullOrWhiteSpace(ErrorMessage)
        ? LocalizationRegistry.Get("FileItem.Status_Failed")
        : LocalizationRegistry.Get("FileItem.Status_FailedWithError", ErrorMessage);

    // 列表虚拟化后，大批次中绝大多数行从未产生按钮。不能为了发布锁定状态而创建它们的命令。
    private RelayCommand? _removeCommand;
    public IRelayCommand RemoveCommand => _removeCommand ??= new RelayCommand(Remove, CanRemove);

    partial void OnIsLockedChanged(bool value) => _removeCommand?.NotifyCanExecuteChanged();

    private void Remove()
    {
        if (CanRemove()) RemoveFromList?.Invoke(this);
    }

    private bool CanRemove() => !IsLocked;
}
