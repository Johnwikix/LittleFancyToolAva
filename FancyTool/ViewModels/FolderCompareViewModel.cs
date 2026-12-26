using CommunityToolkit.Mvvm.Input;
using FancyToolAva.Models;
using FancyToolAva.Models.ViewStates;
using FancyToolAva.Services;
using FancyToolAva.Utils;

namespace FancyToolAva.ViewModels;

public partial class FolderCompareViewModel : ViewModelBase, IViewState, IShutdownParticipant, IDisposable
{
    private readonly IFolderCompareService _folderCompareService;
    private readonly IFileDialogService _fileDialogService;
    private readonly INotificationService _notificationService;
    private readonly IViewStateService _viewStateService;
    private CancellationTokenSource? _compareCts;
    private bool _disposed;
    private bool _stopping;
    private Results? _results;
    private string? _statusKey;
    private string? _error;

    string IViewState.ViewName => "folderCompareView";

    public string SourceFolder
    {
        get;
        set { if (CanEdit() && SetProperty(ref field, value ?? string.Empty)) OptionsChanged(); }
    } = string.Empty;

    public string TargetFolder
    {
        get;
        set { if (CanEdit() && SetProperty(ref field, value ?? string.Empty)) OptionsChanged(); }
    } = string.Empty;

    public bool UseHashComparison
    {
        get;
        set { if (CanEdit() && SetProperty(ref field, value)) OptionsChanged(); }
    } = true;

    public bool UseMusicTitleComparison
    {
        get;
        set { if (CanEdit() && SetProperty(ref field, value)) OptionsChanged(); }
    }

    public bool DifferencesOnly
    {
        get;
        set { if (SetProperty(ref field, value)) RefreshList(); }
    }

    public bool IsComparing
    {
        get;
        private set
        {
            if (!SetProperty(ref field, value)) return;
            CompareCommand.NotifyCanExecuteChanged();
            CancelCommand.NotifyCanExecuteChanged();
            SelectSourceFolderCommand.NotifyCanExecuteChanged();
            SelectTargetFolderCommand.NotifyCanExecuteChanged();
        }
    }

    public double ProgressValue
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public IReadOnlyList<FolderCompareResult> CompareResults => _results?.All ?? [];
    public IReadOnlyList<FolderCompareResult> VisibleResults => DifferencesOnly ? _results?.Differences ?? [] : CompareResults;
    public bool HasResults => CompareResults.Count > 0;
    public bool ShowPlaceholder => VisibleResults.Count == 0;

    public string Placeholder => HasResults
        ? LocalizationRegistry.Get("FolderCompare.Status_NoDifferences")
        : StatusText;

    public string StatusText
    {
        get
        {
            if (_error != null) return LocalizationRegistry.Get("FolderCompare.Msg_Fail", _error);
            if (_statusKey != null) return LocalizationRegistry.Get(_statusKey);
            if (_results == null)
                return LocalizationRegistry.Get(UseHashComparison || UseMusicTitleComparison
                    ? "FolderCompare.Hint_Empty" : "FolderCompare.Service_NeedCompareMode");
            if (_results.All.Count == 0) return LocalizationRegistry.Get("FolderCompare.Status_NoFiles");
            var counts = _results.Counts;
            return LocalizationRegistry.Get("FolderCompare.Status_ResultSummary",
                counts[(int)CompareState.Match], counts[(int)CompareState.Different],
                counts[(int)CompareState.SourceOnly], counts[(int)CompareState.TargetOnly], counts[(int)CompareState.Error]);
        }
    }

    public FolderCompareViewModel(IFolderCompareService folderCompareService, IFileDialogService fileDialogService,
        INotificationService notificationService, IViewStateService viewStateService)
    {
        _folderCompareService = folderCompareService;
        _fileDialogService = fileDialogService;
        _notificationService = notificationService;
        _viewStateService = viewStateService;
        _viewStateService.Register(this);
    }

    private void OptionsChanged()
    {
        // 文件夹和比较方式属于结果的一部分，更换后不能把旧结果留在新路径下。
        _results = null;
        _statusKey = null;
        _error = null;
        ProgressValue = 0;
        RefreshResults();
        CompareCommand.NotifyCanExecuteChanged();
    }

    private void RefreshResults()
    {
        OnPropertyChanged(nameof(CompareResults));
        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(StatusText));
        RefreshList();
    }

    private void RefreshList()
    {
        OnPropertyChanged(nameof(VisibleResults));
        OnPropertyChanged(nameof(ShowPlaceholder));
        OnPropertyChanged(nameof(Placeholder));
    }

    object IViewState.CaptureState() => new FolderCompareViewState
    {
        SourceFolder = SourceFolder,
        TargetFolder = TargetFolder,
        UseHashComparison = UseHashComparison,
        UseMusicTitleComparison = UseMusicTitleComparison
    };

    void IViewState.RestoreState(object state)
    {
        if (state is FolderCompareViewState s)
        {
            SourceFolder = s.SourceFolder;
            TargetFolder = s.TargetFolder;
            UseHashComparison = s.UseHashComparison;
            UseMusicTitleComparison = s.UseMusicTitleComparison;
        }
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task SelectSourceFolder()
    {
        if (!CanEdit()) return;
        string? folder = await _fileDialogService.PickFolderAsync(LocalizationRegistry.Get("FolderCompare.Picker_SelectSource"));
        if (folder != null) SourceFolder = folder;
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task SelectTargetFolder()
    {
        if (!CanEdit()) return;
        string? folder = await _fileDialogService.PickFolderAsync(LocalizationRegistry.Get("FolderCompare.Picker_SelectTarget"));
        if (folder != null) TargetFolder = folder;
    }

    private bool CanEdit() => !_disposed && !_stopping && !IsComparing;

    private bool CanCompare() => CanEdit() && (UseHashComparison || UseMusicTitleComparison)
        && !string.IsNullOrWhiteSpace(SourceFolder) && !string.IsNullOrWhiteSpace(TargetFolder);

    private bool CanCancel() => IsComparing && _compareCts is { IsCancellationRequested: false };

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        UiOperationTracker.Cancel(_compareCts);
        CancelCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanCompare))]
    private async Task Compare()
    {
        if (!CanCompare()) return;
        using var cts = _compareCts = new CancellationTokenSource();
        IsComparing = true;
        ProgressValue = 0;
        _statusKey = "FolderCompare.Status_Reading";
        _results = null;
        _error = null;
        RefreshResults();

        try
        {
            using var progress = new ThrottledProgress<double>(p => ProgressValue = p, TimeSpan.FromMilliseconds(50));
            var rows = await _folderCompareService.CompareFoldersAsync(SourceFolder, TargetFolder,
                UseHashComparison, UseMusicTitleComparison, progress, cts.Token);
            var summary = await Task.Run(() => Summarize(rows, cts.Token), cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            _results = summary;
            _statusKey = null;
            ProgressValue = 1;
            int errors = summary.Counts[(int)CompareState.Error];
            if (errors > 0) _notificationService.ShowWarn(LocalizationRegistry.Get("FolderCompare.Msg_Unreadable", errors));
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            _statusKey = "FolderCompare.Status_Cancelled";
        }
        catch (Exception ex)
        {
            _error = ex.Message;
            if (!_disposed && !_stopping) _notificationService.ShowError(StatusText);
        }
        finally
        {
            _compareCts = null;
            IsComparing = false;
            RefreshResults();
        }
    }

    private sealed record Results(List<FolderCompareResult> All, List<FolderCompareResult> Differences, int[] Counts);

    private static Results Summarize(List<FolderCompareResult> rows, CancellationToken ct)
    {
        // 工作线程一次统计。切换筛选只换列表引用，不再遍历目录或复制各行内容。
        var differences = new List<FolderCompareResult>();
        var counts = new int[(int)CompareState.Error + 1];
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            counts[(int)row.State]++;
            if (row.State != CompareState.Match) differences.Add(row);
        }
        return new Results(rows, differences, counts);
    }

    public Task StopAsync()
    {
        _stopping = true;
        UiOperationTracker.Cancel(_compareCts);
        return CompareCommand.ExecutionTask ?? Task.CompletedTask;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UiOperationTracker.Cancel(_compareCts);
        _viewStateService.Unregister(this);
    }
}
