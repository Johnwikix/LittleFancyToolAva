using CommunityToolkit.Mvvm.Input;
using FancyToolAva.Models;

namespace FancyToolAva.ViewModels;

/// <summary>批处理列表的只读绑定面。文件过滤、队列变更与命令均由页面持有。</summary>
public interface IBatchFileQueue
{
    IReadOnlyList<BatchFileItem> Rows { get; }
    bool HasRows { get; }
    string DropHint { get; }
    string StatusText { get; }
    bool IsBusy { get; }
    bool IsScanning { get; }
    bool HasUnfinished { get; }
    double ProgressValue { get; }
    IAsyncRelayCommand AddFilesCommand { get; }
    IAsyncRelayCommand AddFolderCommand { get; }
    IRelayCommand ClearListCommand { get; }
    IAsyncRelayCommand ResumeCommand { get; }
    IRelayCommand CancelCommand { get; }
    bool AcceptPath(string path, bool directory);
    void AddDroppedPaths(IEnumerable<string> paths);
}
