using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FancyToolAva.Models;
using FancyToolAva.Models.ViewStates;
using FancyToolAva.Services;
using FancyToolAva.Utils;
using Serilog;

namespace FancyToolAva.ViewModels;

/// <summary>
/// 文件加密与图片转换共用的平铺队列。UI 线程持有队列、命令与行状态，
/// 后台只接触已冻结的输入路径、处理参数和分配好的唯一目标。
/// </summary>
public abstract partial class BatchFileViewModel<T> : ViewModelBase, IBatchFileQueue, IShutdownParticipant, IDisposable where T : BatchFileItem
{
    protected readonly IFileDialogService Dialogs;
    protected readonly INotificationService Notifications;
    private readonly IViewStateService _states;
    private readonly Action<BatchFileItem> _remove;
    private protected readonly UiOperationTracker Operations = new();
    private CancellationTokenSource? _operation;
    private bool _disposed;
    private string _statusText = string.Empty;

    protected BatchFileViewModel(IFileDialogService dialogs, INotificationService notifications, IViewStateService states)
    {
        Dialogs = dialogs;
        Notifications = notifications;
        _states = states;
        _remove = Remove;
        FileItems.CollectionChanged += (_, _) =>
        {
            StatusText = QueueText();
            if (FileItems.Count == 0) _allowResume = false;
            OnPropertyChanged(nameof(HasRows));
            RefreshResume();
            RefreshCommands();
        };
    }

    protected bool IsDisposed => _disposed;
    protected virtual bool AcceptFile(string path) => true;
    protected abstract T CreateItem(string path);
    protected abstract void RefreshCommands();
    protected abstract string FilePickerTitle { get; }
    protected abstract string FolderPickerTitle { get; }
    protected abstract IReadOnlyList<FilePickerFileType> FileTypes { get; }
    protected bool CanModify() => !_disposed && !Operations.Stopping && !IsBusy;
    protected bool HasWork() => CanModify() && FileItems.Count != 0;

    public RangeObservableCollection<T> FileItems { get; } = [];

    private bool _allowResume;
    public abstract string DropHint { get; }
    public IReadOnlyList<BatchFileItem> Rows => FileItems;
    public bool HasRows => FileItems.Count != 0;
    public bool HasUnfinished => _allowResume && !IsBusy && FileItems.Any(item => item.OutputPath == null);
    public bool AcceptPath(string path, bool directory) => CanModify() && (directory || AcceptFile(path));
    protected abstract Task ResumePendingAsync();
    protected virtual bool CanResume() => CanModify() && HasUnfinished;

    [RelayCommand(CanExecute = nameof(CanResume))]
    private Task Resume() => CanResume() ? ResumePendingAsync() : Task.CompletedTask;

    private void RefreshResume()
    {
        OnPropertyChanged(nameof(HasUnfinished));
        ResumeCommand.NotifyCanExecuteChanged();
    }

    [ObservableProperty]
    public partial int TotalCount { get; private set; }

    [ObservableProperty]
    public partial int CompletedCount { get; private set; }

    [ObservableProperty]
    public partial int FailedCount { get; private set; }

    [ObservableProperty]
    public partial double ProgressValue { get; private set; }

    [ObservableProperty]
    public partial bool IsScanning { get; private set; }

    public string StatusText
    {
        get => _statusText.Length == 0 ? QueueText() : _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public bool IsBusy
    {
        get;
        private protected set
        {
            if (!SetProperty(ref field, value)) return;
            AddFilesCommand.NotifyCanExecuteChanged();
            AddFolderCommand.NotifyCanExecuteChanged();
            ClearListCommand.NotifyCanExecuteChanged();
            CancelCommand.NotifyCanExecuteChanged();
            RefreshResume();
            RefreshCommands();
        }
    }

    private string QueueText() => FileItems.Count == 0
        ? LocalizationRegistry.Get("FileEnc.Status_Files")
        : LocalizationRegistry.Get("FileEnc.Status_FileCount", FileItems.Count);

    [RelayCommand(CanExecute = nameof(CanModify))]
    private async Task AddFiles()
    {
        if (!CanModify()) return;
        var paths = await Dialogs.PickOpenFilesAsync(FilePickerTitle, FileTypes);
        if (paths != null) await AddPathsAsync(paths);
    }

    [RelayCommand(CanExecute = nameof(CanModify))]
    private async Task AddFolder()
    {
        if (!CanModify()) return;
        string? path = await Dialogs.PickFolderAsync(FolderPickerTitle);
        if (path != null) await AddPathsAsync([path]);
    }

    [RelayCommand(CanExecute = nameof(CanModify))]
    private void ClearList()
    {
        if (CanModify()) FileItems.Clear();
    }

    private void Remove(BatchFileItem item)
    {
        if (CanModify() && item is T row) FileItems.Remove(row);
    }

    public void AddDroppedPaths(IEnumerable<string> paths) => _ = AddPathsAsync(paths);

    private async Task AddPathsAsync(IEnumerable<string> paths)
    {
        if (!CanModify()) return;
        using var operation = Operations.Begin();
        using var cts = _operation = new CancellationTokenSource();
        IsBusy = true;
        ProgressValue = 0;
        IsScanning = true;
        StatusText = LocalizationRegistry.Get("Common.Msg_Scanning");
        try
        {
            var roots = paths.Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
            var existing = new HashSet<string>(FileItems.Select(x => x.FilePath),
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            int skipped = 0;
            string? firstError = null;
            var rows = await Task.Run(() =>
            {
                var found = BatchFileScanner.Scan(roots, AcceptFile, existing, cts.Token,
                    reportError: (path, ex) =>
                    {
                        skipped++;
                        firstError ??= $"{path} · {ex.Message}";
                    });
                var result = new List<T>(found.Count);
                foreach ((string path, _) in found)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    // 尚未绑定的行可在后台构造。只在 UI 线程一次性发布。
                    var row = CreateItem(path);
                    row.RemoveFromList = _remove;
                    result.Add(row);
                }
                return result;
            }, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            FileItems.AddRange(rows);
            StatusText = QueueText();
            if (skipped > 0)
                Notifications.ShowWarn(LocalizationRegistry.Get("Common.Msg_ScanSkipped", rows.Count, skipped, firstError!));
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            StatusText = QueueText();
        }
        catch (Exception ex)
        {
            StatusText = LocalizationRegistry.Get("Common.Msg_ScanFailed", ex.Message);
            if (!_disposed) Notifications.ShowError(StatusText);
        }
        finally
        {
            _operation = null;
            IsScanning = false;
            IsBusy = false;
        }
    }

    private bool CanCancel() => IsBusy && _operation is { IsCancellationRequested: false };

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        if (!CanCancel()) return;
        _operation!.Cancel();
        CancelCommand.NotifyCanExecuteChanged();
    }

    protected async Task RunBatchAsync(string? folder, string pickerTitle, Action<string> selectFolder,
        int parallelism, Func<T, string> outputName, Action<T> markRunning,
        Func<string, string, IProgress<double>, CancellationToken, Task> process, Func<Task>? release = null,
        Func<CancellationToken, Task>? prepare = null, bool unfinishedOnly = false, Action? onStarting = null,
        Func<CancellationToken, Task<bool>>? confirmStart = null)
    {
        if (!HasWork()) return;
        using var operation = Operations.Begin();
        using var cts = _operation = new CancellationTokenSource();
        CancellationToken ct = cts.Token;
        IsBusy = true;
        T[] items = [];
        bool started = false;
        try
        {
            if (string.IsNullOrWhiteSpace(folder))
            {
                folder = await Dialogs.PickFolderAsync(pickerTitle);
                if (folder == null || ct.IsCancellationRequested) return;
                selectFolder(folder);
            }
            // 确认或选目录取消时保留上一次的方向、失败明细和统计。
            if (confirmStart != null && !await confirmStart(ct)) return;
            if (ct.IsCancellationRequested) return;
            items = unfinishedOnly ? FileItems.Where(row => row.OutputPath == null).ToArray() : [.. FileItems];
            onStarting?.Invoke();
            TotalCount = items.Length;
            CompletedCount = 0;
            FailedCount = 0;
            ProgressValue = 0;
            StatusText = QueueText();
            foreach (T row in items)
            {
                row.IsLocked = true;
                row.ResetStatus();
                row.ErrorMessage = null;
                row.OutputPath = null;
                row.Progress = 0;
            }

            started = true;
            var outputs = await Task.Run(() => PlanOutputs(items, folder, outputName, ct), ct);
            if (prepare != null) await Task.Run(() => prepare(ct), ct);
            ct.ThrowIfCancellationRequested();
            // 工作循环捕获 Avalonia 同步上下文。计数和索引只在 UI 线程变化，
            // 等待所有工作循环的最后一次更新后才能显示完成摘要。
            int next = 0;
            async Task WorkerAsync()
            {
                while (!ct.IsCancellationRequested && next < items.Length)
                {
                    int index = next++;
                    T row = items[index];
                    string target = outputs[index];
                    markRunning(row);
                    using var progress = new ThrottledProgress<double>(
                        value => row.Progress = value, TimeSpan.FromMilliseconds(50));
                    try
                    {
                        await Task.Run(() => process(row.FilePath, target, progress, ct), ct);
                        row.OutputPath = target;
                        row.Progress = 1;
                        row.Complete(true);
                        CompletedCount++;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        row.ResetStatus();
                        row.Progress = 0;
                        return;
                    }
                    catch (Exception ex)
                    {
                        row.ErrorMessage = ex is SuperResolutionOutputTooLargeException size
                            ? LocalizationRegistry.Get("ImageConvert.Msg_SrTooLarge", size.OutputWidth, size.OutputHeight, size.MaxDimension)
                            : ex.Message;
                        row.Complete(false);
                        FailedCount++;
                        Log.Warning(ex, "批量处理失败 {Input}", row.FilePath);
                    }
                    ProgressValue = (double)(CompletedCount + FailedCount) / TotalCount;
                    StatusText = Summary();
                }
            }

            var workers = new Task[Math.Min(items.Length, parallelism)];
            for (int i = 0; i < workers.Length; i++) workers[i] = WorkerAsync();
            await Task.WhenAll(workers);
            if (_disposed || Operations.Stopping) return;
            if (ct.IsCancellationRequested)
                StatusText = LocalizationRegistry.Get("Common.Msg_BatchCancelled", CompletedCount, FailedCount, TotalCount);
            else if (FailedCount == 0)
                Notifications.ShowSuccess(StatusText);
            else
                Notifications.ShowWarn(StatusText);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            StatusText = LocalizationRegistry.Get("Common.Msg_BatchCancelled", CompletedCount, FailedCount, TotalCount);
        }
        catch (Exception ex)
        {
            if (started)
            {
                // 整批准备失败（例如模型不可用）也要留下每个受影响文件的失败明细。
                foreach (T row in items)
                {
                    if (row.OutputPath != null || row.ErrorMessage != null) continue;
                    row.ErrorMessage = ex.Message;
                    row.Complete(false);
                    FailedCount++;
                }
                ProgressValue = (double)(CompletedCount + FailedCount) / TotalCount;
            }
            StatusText = LocalizationRegistry.Get("Common.Msg_BatchFailed", ex.Message);
            if (!_disposed && !Operations.Stopping) Notifications.ShowError(StatusText);
        }
        finally
        {
            if (started && release != null)
            {
                try { await release(); }
                catch (Exception ex) { Log.Warning(ex, "释放批处理资源失败"); }
            }
            foreach (var row in items) row.IsLocked = false;
            if (started) _allowResume = items.Any(row => row.OutputPath == null);
            _operation = null;
            IsBusy = false;
        }
    }

    private string Summary() => LocalizationRegistry.Get("Common.Msg_BatchSummary", CompletedCount, FailedCount, TotalCount);

    private static string[] PlanOutputs(T[] items, string folder, Func<T, string> outputName, CancellationToken ct)
    {
        if (!Directory.Exists(folder))
            throw new DirectoryNotFoundException(LocalizationRegistry.Get("FileEnc.Msg_OutputDirMissing"));
        var planner = new OutputPathPlanner();
        var result = new string[items.Length];
        for (int i = 0; i < items.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            string name = outputName(items[i]);
            result[i] = planner.PlanUniquePath(folder, Path.GetFileNameWithoutExtension(name),
                Path.GetExtension(name), false, ct);
        }
        return result;
    }

    public virtual Task StopAsync()
    {
        Task finished = Operations.Stop();
        UiOperationTracker.Cancel(_operation);
        return finished;
    }

    public virtual void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UiOperationTracker.Cancel(_operation);
        if (this is IViewState view) _states.Unregister(view);
    }
}
