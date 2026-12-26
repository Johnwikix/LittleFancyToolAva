using System.Collections.ObjectModel;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lang.Avalonia;
using FancyToolAva.Models;
using FancyToolAva.Models.ViewStates;
using FancyToolAva.Services;
using FancyToolAva.Utils;
using Microsoft.Extensions.Logging;

namespace FancyToolAva.ViewModels;

public partial class AudioConvertViewModel : ViewModelBase, IViewState, IViewLifecycle, IShutdownParticipant, IAudioFileItemOwner, IDisposable
{
    private static IReadOnlySet<string> AudioExtensions => BatchInputFormats.Audio;

    private static bool IsAudioFile(string path)
    {
        return !string.IsNullOrEmpty(path) && AudioExtensions.Contains(Path.GetExtension(path));
    }

    private readonly IAudioConvertService _convertService;
    private readonly IFfmpegService _ffmpegService;
    private readonly IFileDialogService _fileDialogService;
    private readonly INotificationService _notificationService;
    private readonly IViewStateService _viewStateService;
    private readonly ILogger<AudioConvertViewModel> _logger;
    private MediaBatch? _batch;
    private readonly MediaProbeQueue<AudioFileItem, AudioProbeInfo> _probes;
    private readonly UiOperationTracker _activity = new();
    private bool IsStopping => _activity.Stopping;
    private bool _released;
    private bool _probeFailureNotified;

    string IViewState.ViewName => "audioConvertView";

    public RangeObservableCollection<AudioFileItem> FileItems { get; } = [];

    public AudioFileItem? SelectedFileItem
    {
        get => field;
        set => SetProperty(ref field, value);
    }

    public string? OutputFolder
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                InvalidateCommands();
                OnPropertyChanged(nameof(IsOutputFolderEmpty));
            }
        }
    }

    public bool IsOutputFolderEmpty => string.IsNullOrWhiteSpace(OutputFolder);

    // ── 格式 ──
    public List<string> FormatLabels { get; } =
        ["MP3", "AAC (M4A)", "FLAC", "ALAC (M4A)", "WAV", "AIFF", "OGG Vorbis", "Opus", "WMA", "AC3", "MP2"];

    private static readonly AudioConvertFormat[] FormatValues =
    [
        AudioConvertFormat.Mp3, AudioConvertFormat.AacM4a, AudioConvertFormat.Flac, AudioConvertFormat.AlacM4a,
        AudioConvertFormat.Wav, AudioConvertFormat.Aiff, AudioConvertFormat.OggVorbis, AudioConvertFormat.Opus,
        AudioConvertFormat.Wma, AudioConvertFormat.Ac3, AudioConvertFormat.Mp2,
    ];

    public string? SelectedFormat
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(IsLosslessFormat));
                OnPropertyChanged(nameof(IsUpsamplingActive));
                OnPropertyChanged(nameof(IsBitDepthRelevant));
            }
        }
    } = "MP3";

    public int FormatIndex
    {
        get => Math.Max(FormatLabels.IndexOf(SelectedFormat ?? "MP3"), 0);
        set => SelectedFormat = FormatLabels[Math.Clamp(value, 0, FormatLabels.Count - 1)];
    }

    public AudioConvertFormat FormatEnum => FormatValues[Math.Clamp(FormatLabels.IndexOf(SelectedFormat ?? "MP3"), 0, FormatValues.Length - 1)];

    public bool IsLosslessFormat => AudioConvertService.IsLosslessOutput(FormatEnum);
    /// <summary>Gets whether the saved upsampling preference applies to the currently selected output.</summary>
    public bool IsUpsamplingActive => EnableSpectralEnhancement && IsLosslessFormat;
    public bool IsBitDepthRelevant => IsLosslessFormat;

    // ── 码率（有损） ──
    public int BitrateKbps { get => field; set => SetProperty(ref field, Math.Clamp(value, 16, 1000)); } = 320;

    // ── 位深（无损 PCM） ──
    public List<string> BitDepthLabels { get; } = ["Auto", "16-bit", "24-bit", "32-bit int", "32-bit float"];

    public int BitDepthIndex
    {
        get => Math.Max(0, BitDepthLabels.IndexOf(SelectedBitDepth ?? BitDepthLabels[0]));
        set
        {
            if (value >= 0 && value < BitDepthLabels.Count)
                SelectedBitDepth = BitDepthLabels[value];
        }
    }

    public string? SelectedBitDepth
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value)) OnPropertyChanged(nameof(BitDepthIndex));
        }
    } = "Auto";

    public AudioBitDepthMode BitDepthEnum => SelectedBitDepth switch
    {
        "16-bit" => AudioBitDepthMode.S16,
        "24-bit" => AudioBitDepthMode.S24,
        "32-bit int" => AudioBitDepthMode.S32,
        "32-bit float" => AudioBitDepthMode.F32,
        _ => AudioBitDepthMode.Auto,
    };

    // ── 采样率 ──
    public List<string> SampleRateLabels { get; } =
        ["Same as Source", "44100", "48000", "88200", "96000", "176400", "192000"];

    public int SampleRateIndex
    {
        get => Math.Max(0, SampleRateLabels.IndexOf(SelectedSampleRate ?? SampleRateLabels[0]));
        set
        {
            if (value >= 0 && value < SampleRateLabels.Count)
                SelectedSampleRate = SampleRateLabels[value];
        }
    }

    public string? SelectedSampleRate
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value)) OnPropertyChanged(nameof(SampleRateIndex));
        }
    } = "Same as Source";

    public int SampleRateHz
    {
        get
        {
            if (int.TryParse(SelectedSampleRate, out int hz) && hz > 0) return hz;
            return 0;
        }
    }

    // ── 增益 / 元数据 ──
    public double GainDb { get => field; set => SetProperty(ref field, Math.Clamp(value, -30, 30)); } = 0;
    /// <summary>Gets or sets a value indicating whether spectral enhancement is enabled.</summary>
    public bool EnableSpectralEnhancement
    {
        get => field;
        set
        {
            if (!SetProperty(ref field, value)) return;
            OnPropertyChanged(nameof(IsUpsamplingActive));
        }
    }
    /// <summary>Gets the available target-rate multipliers.</summary>
    public IReadOnlyList<string> UpsamplingMultiplierLabels { get; } = ["1×", "2×", "4×"];
    /// <summary>Gets or sets the desired output multiplier.</summary>
    public int UpsamplingMultiplier
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value is 1 or 2 or 4 ? value : 2))
                OnPropertyChanged(nameof(UpsamplingMultiplierIndex));
        }
    } = 2;
    /// <summary>Gets or sets the multiplier selector without accepting transient cleared selections.</summary>
    public int UpsamplingMultiplierIndex
    {
        get => UpsamplingMultiplier switch { 1 => 0, 4 => 2, _ => 1 };
        set { if (value is >= 0 and <= 2) UpsamplingMultiplier = value == 0 ? 1 : value == 1 ? 2 : 4; }
    }
    public bool CopyMetadata { get => field; set => SetProperty(ref field, value); } = true;

    public bool IsFfmpegAvailable => _ffmpegService.IsAvailable;
    public string FfmpegStatusText => _ffmpegService.LastError ?? LocalizationRegistry.Get("VideoTranscode.Msg_FfmpegNotAvailable");

    public bool IsBusy
    {
        get => field;
        set
        {
            if (!SetProperty(ref field, value)) return;
            InvalidateCommands();
            OnPropertyChanged(nameof(ShowPauseButton));
        }
    }

    public bool ShowPauseButton => IsBusy && _batch is { Scanning: false };

    public int TotalCount { get => field; set => SetProperty(ref field, value); }
    public int CompletedCount { get => field; set => SetProperty(ref field, value); }
    public int FailedCount { get => field; set => SetProperty(ref field, value); }
    public double ConversionProgress { get => field; set => SetProperty(ref field, value); }
    public string StatusText { get => field; set => SetProperty(ref field, value); } = string.Empty;

    /// <summary>批量暂停中：不再启动新任务，进行中的任务跑完为止。</summary>
    public bool IsPaused
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(PauseResumeLabel));
                RefreshBatchProgressText();
            }
        }
    }

    public string PauseResumeLabel => LocalizationRegistry.Get(IsPaused ? "Common.Button_Resume" : "Common.Button_Pause");

    /// <summary>批量总进度文本（百分比 + 完成数 + 失败数），转换期间显示。</summary>
    public string BatchProgressText { get => field; set => SetProperty(ref field, value); } = string.Empty;

    public bool IncludeAllInFolderScan { get => field; set => SetProperty(ref field, value); }

    public IReadOnlyList<MediaOption> BitDepthOptions { get; }
    public IReadOnlyList<MediaOption> SampleRateOptions { get; }

    public AudioConvertViewModel(
        IAudioConvertService convertService,
        IFfmpegService ffmpegService,
        IFileDialogService fileDialogService,
        INotificationService notificationService,
        IViewStateService viewStateService,
        ILogger<AudioConvertViewModel>? logger = null)
    {
        _convertService = convertService;
        _ffmpegService = ffmpegService;
        _fileDialogService = fileDialogService;
        _notificationService = notificationService;
        _viewStateService = viewStateService;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<AudioConvertViewModel>.Instance;
        _probes = new((item, ct) => _convertService.ProbeAsync(item.FilePath, ct),
            item => !IsStopping && ReferenceEquals(item.Owner, this), PublishProbe, _logger, _activity);
        BitDepthOptions = MediaOption.Audio(BitDepthLabels);
        SampleRateOptions = MediaOption.Audio(SampleRateLabels);
        _viewStateService.Register(this);
        FileItems.CollectionChanged += (_, _) => InvalidateCommands();
        _ffmpegService.AvailabilityChanged += OnFfmpegAvailabilityChanged;
        if (!_ffmpegService.IsAvailable) _ = ValidateFfmpegAsync();
        I18nManager.Instance.CultureChanged += OnCultureChanged;
        UpdateStatusText();
    }

    private async Task ValidateFfmpegAsync()
    {
        using var work = _activity.Begin();
        try { await _ffmpegService.ValidateAsync(); }
        catch (Exception ex) { _logger.LogWarning(ex, "FFmpeg 初始化失败"); }
    }

    private void OnFfmpegAvailabilityChanged(object? sender, bool available)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (IsStopping) return;
            if (available) _probes.Start();
            OnPropertyChanged(nameof(IsFfmpegAvailable));
            OnPropertyChanged(nameof(FfmpegStatusText));
            InvalidateCommands();
        });
    }

    private void OnCultureChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (IsStopping) return;
            UpdateStatusText();
            OnPropertyChanged(nameof(PauseResumeLabel));
            OnPropertyChanged(nameof(FfmpegStatusText));
            RefreshBatchProgressText();
            foreach (var option in BitDepthOptions) option.Refresh();
            foreach (var option in SampleRateOptions) option.Refresh();
            foreach (var item in FileItems) item.RefreshLocalization();
        });
    }

    private void InvalidateCommands()
    {
        if (Dispatcher.UIThread.CheckAccess()) DoInvalidate();
        else Dispatcher.UIThread.Post(DoInvalidate);
        void DoInvalidate()
        {
            AddFilesCommand.NotifyCanExecuteChanged();
            AddFolderCommand.NotifyCanExecuteChanged();
            ClearListCommand.NotifyCanExecuteChanged();
            PickOutputFolderCommand.NotifyCanExecuteChanged();
            OpenOutputFolderCommand.NotifyCanExecuteChanged();
            StartConvertCommand.NotifyCanExecuteChanged();
            TogglePauseCommand.NotifyCanExecuteChanged();
            StopConvertCommand.NotifyCanExecuteChanged();
        }
    }

    private bool CanModify() => !IsStopping && !IsBusy;

    private bool CanStop() => !IsStopping && IsBusy && _batch is { Cancelled: false };

    private bool CanPause() => CanStop() && ShowPauseButton;

    [RelayCommand(CanExecute = nameof(CanPause))]
    private void TogglePause()
    {
        if (!CanPause()) return;
        _batch!.SetPaused(!IsPaused);
        IsPaused = !IsPaused;
    }

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void StopConvert()
    {
        if (!CanStop()) return;
        _batch!.Cancel();
        IsPaused = false;
        RefreshBatchProgressText();
        TogglePauseCommand.NotifyCanExecuteChanged();
        StopConvertCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanModify))]
    private async Task AddFiles()
    {
        if (!CanModify()) return;
        IReadOnlyList<FilePickerFileType> filters =
        [
            new(LocalizationRegistry.Get("AudioTranscode.Picker_AudioFile"))
            {
                Patterns = AudioExtensions.Select(e => "*" + e).ToArray()
            },
            new(LocalizationRegistry.Get("VideoTranscode.Picker_AllFiles")) { Patterns = ["*.*"] }
        ];
        var paths = await _fileDialogService.PickOpenFilesAsync(LocalizationRegistry.Get("AudioTranscode.Picker_SelectAudio"), filters);
        if (paths != null) await AddPathsAsync(paths);
    }

    [RelayCommand(CanExecute = nameof(CanModify))]
    private async Task AddFolder()
    {
        if (!CanModify()) return;
        string? folder = await _fileDialogService.PickFolderAsync(LocalizationRegistry.Get("AudioTranscode.Picker_SelectFolder"));
        if (folder != null) await AddPathsAsync([folder]);
    }

    [RelayCommand(CanExecute = nameof(CanModify))]
    private void ClearList()
    {
        if (!CanModify()) return;
        _probes.Clear();
        foreach (var item in FileItems) item.Owner = null;
        _probeFailureNotified = false;
        FileItems.Clear();
        SelectedFileItem = null;
        UpdateStatusText();
    }

    void IAudioFileItemOwner.Remove(AudioFileItem item)
    {
        if (!CanModify()) return;
        item.Owner = null;
        _probes.Remove(item);
        FileItems.Remove(item);
        if (ReferenceEquals(SelectedFileItem, item)) SelectedFileItem = FileItems.FirstOrDefault();
        UpdateStatusText();
    }

    public void AddDroppedPaths(IEnumerable<string> paths) => _ = AddPathsAsync(paths);

    private async Task AddPathsAsync(IEnumerable<string> paths)
    {
        if (!CanModify()) return;
        using var work = _activity.Begin();
        using var batch = _batch = new MediaBatch(scanning: true);
        IsBusy = true;
        ConversionProgress = 0;
        BatchProgressText = LocalizationRegistry.Get("Common.Msg_Scanning");
        try
        {
            bool includeAll = IncludeAllInFolderScan;
            var added = await batch.ScanAsync(paths, FileItems, path => includeAll || IsAudioFile(path),
                (path, root) => new AudioFileItem(path, root) { Owner = this });
            if (batch.Cancelled || added.Count == 0) return;
            FileItems.AddRange(added);
            _probes.Add(added);
            if (_ffmpegService.IsAvailable) _probes.Start();
        }
        catch (OperationCanceledException) when (batch.Cancelled) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "媒体文件扫描失败");
            if (!IsStopping) _notificationService.ShowError(LocalizationRegistry.Get("Common.Msg_ScanFailed", ex.Message));
        }
        finally
        {
            _batch = null;
            IsBusy = false;
            UpdateStatusText();
        }
    }

    private void PublishProbe(AudioFileItem item, AudioProbeInfo? info)
    {
        item.ProbeInfo = info;
        if (info != null || _probeFailureNotified) return;
        _probeFailureNotified = true;
        _notificationService.ShowWarn(LocalizationRegistry.Get("AudioTranscode.Msg_FileProbeFailed", item.FileName));
    }

    [RelayCommand(CanExecute = nameof(CanModify))]
    private async Task PickOutputFolder()
    {
        if (!CanModify()) return;
        string? folder = await _fileDialogService.PickFolderAsync(LocalizationRegistry.Get("VideoTranscode.Picker_SelectOutputDir"));
        if (folder != null && CanModify()) OutputFolder = folder;
    }

    [RelayCommand(CanExecute = nameof(CanOpenOutputFolder))]
    private void OpenOutputFolder()
    {
        if (CanOpenOutputFolder()) _fileDialogService.OpenInExplorer(OutputFolder!);
    }

    private bool CanOpenOutputFolder() => CanModify() && !string.IsNullOrWhiteSpace(OutputFolder);

    private bool CanStartConvert() => CanModify() && FileItems.Count > 0 && _ffmpegService.IsAvailable;

    [RelayCommand(CanExecute = nameof(CanStartConvert))]
    private async Task StartConvert()
    {
        if (!CanStartConvert()) return;
        var options = new AudioConvertOptions
        {
            OverwriteOutput = false,
            Format = FormatEnum,
            BitrateKbps = BitrateKbps,
            BitDepth = BitDepthEnum,
            SampleRateHz = SampleRateHz,
            GainDb = GainDb,
            CopyMetadata = CopyMetadata,
            EnableSpectralEnhancement = EnableSpectralEnhancement,
            UpsamplingMultiplier = UpsamplingMultiplier,
        };
        var items = FileItems.ToArray();
        string? folder = OutputFolder;
        using var work = _activity.Begin();
        using var batch = _batch = new MediaBatch();
        IsPaused = false;
        IsBusy = true;
        TotalCount = items.Length;
        CompletedCount = 0;
        FailedCount = 0;
        ConversionProgress = 0;
        RefreshBatchProgressText();
        try
        {
            foreach (var item in items)
            {
                item.Status = FileStatus.Pending;
                item.ErrorMessage = null;
                item.Progress = 0;
            }
            await batch.RunAsync(items, folder, AudioConvertService.GetExtension(options.Format),
                Math.Clamp(Environment.ProcessorCount, 1, 8),
                (item, target, progress, ct) => _convertService.ConvertAsync(item.FilePath, target, options, progress, ct),
                OnFileFinished, _logger);
            if (IsStopping) return;
            if (batch.Cancelled) NotifyStopped();
            else if (FailedCount == 0)
                _notificationService.ShowSuccess(LocalizationRegistry.Get("AudioTranscode.Msg_AllDone", TotalCount));
            else
                _notificationService.ShowWarn(LocalizationRegistry.Get("VideoTranscode.Msg_PartialFail", FailedCount, TotalCount));
        }
        catch (OperationCanceledException) when (batch.Cancelled)
        {
            NotifyStopped();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "批量音视频处理失败，输出目录 {Directory}", folder);
            if (!IsStopping) _notificationService.ShowError(LocalizationRegistry.Get("Common.Msg_BatchFailed", ex.Message));
        }
        finally
        {
            _batch = null;
            IsPaused = false;
            IsBusy = false;
            RefreshBatchProgressText();
        }
    }

    private void NotifyStopped()
    {
        if (!IsStopping)
            _notificationService.ShowInfo(LocalizationRegistry.Get("VideoTranscode.Msg_Stopped", CompletedCount, TotalCount, FailedCount));
    }

    private void OnFileFinished(AudioFileItem item)
    {
        if (item.Status == FileStatus.Completed) CompletedCount++;
        else if (item.Status == FileStatus.Failed) FailedCount++;
        ConversionProgress = (double)(CompletedCount + FailedCount) / TotalCount;
        RefreshBatchProgressText();
    }

    private void RefreshBatchProgressText()
    {
        if (_batch is { Cancelled: true })
        {
            BatchProgressText = LocalizationRegistry.Get("VideoTranscode.Status_Stopping");
            return;
        }
        if (_batch is { Scanning: true })
        {
            BatchProgressText = LocalizationRegistry.Get("Common.Msg_Scanning");
            return;
        }
        BatchProgressText = TotalCount > 0
            ? LocalizationRegistry.Get("VideoTranscode.Status_BatchProgress", CompletedCount, TotalCount, ConversionProgress, FailedCount)
            : string.Empty;
        if (IsPaused) BatchProgressText = LocalizationRegistry.Get("VideoTranscode.Status_Paused", BatchProgressText);
    }

    public bool IsQueueEmpty => FileItems.Count == 0;

    private void UpdateStatusText()
    {
        StatusText = FileItems.Count == 0
            ? LocalizationRegistry.Get("AudioTranscode.Status_Files")
            : LocalizationRegistry.Get("VideoTranscode.Status_FileShort", FileItems.Count);
        OnPropertyChanged(nameof(IsQueueEmpty));
    }

    object IViewState.CaptureState() => new AudioConvertViewState
    {
        OutputFolder = OutputFolder,
        SelectedFormat = SelectedFormat,
        FormatIndex = FormatIndex,
        SelectedBitDepth = SelectedBitDepth,
        SelectedSampleRate = SelectedSampleRate,
        BitrateKbps = BitrateKbps,
        GainDb = GainDb,
        CopyMetadata = CopyMetadata,
        EnableSpectralEnhancement = EnableSpectralEnhancement,
        UpsamplingMultiplier = UpsamplingMultiplier,
        IncludeAllInFolderScan = IncludeAllInFolderScan,
    };

    void IViewState.RestoreState(object state)
    {
        if (state is not AudioConvertViewState s) return;
        try
        {
            if (!string.IsNullOrEmpty(s.OutputFolder)) OutputFolder = s.OutputFolder;
            if (!string.IsNullOrEmpty(s.SelectedFormat) && FormatLabels.Contains(s.SelectedFormat))
                SelectedFormat = s.SelectedFormat;
            else
                FormatIndex = Math.Clamp(s.FormatIndex, 0, FormatLabels.Count - 1);
            if (!string.IsNullOrEmpty(s.SelectedBitDepth) && BitDepthLabels.Contains(s.SelectedBitDepth))
                SelectedBitDepth = s.SelectedBitDepth;
            if (!string.IsNullOrEmpty(s.SelectedSampleRate) && SampleRateLabels.Contains(s.SelectedSampleRate))
                SelectedSampleRate = s.SelectedSampleRate;
            BitrateKbps = Math.Clamp(s.BitrateKbps, 16, 1000);
            GainDb = Math.Clamp(s.GainDb, -30, 30);
            CopyMetadata = s.CopyMetadata;
            EnableSpectralEnhancement = s.EnableSpectralEnhancement;
            UpsamplingMultiplier = s.UpsamplingMultiplier;
            IncludeAllInFolderScan = s.IncludeAllInFolderScan;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Restore audio-convert view state failed");
        }
    }

    void IViewLifecycle.OnNavigatedTo()
    {
        if (!IsStopping) _probes.Resume(_ffmpegService.IsAvailable);
    }

    void IViewLifecycle.OnNavigatedFrom()
    {
        // 页面由导航项保留，离开时停止非必要的探测，用户启动的转码继续运行。
        _probes.Suspend();
    }

    public Task StopAsync()
    {
        if (IsStopping) return _activity.Stop();
        Task drained = _activity.Stop();
        _batch?.Cancel();
        _probes.Clear();
        InvalidateCommands();
        return drained;
    }

    public void Dispose()
    {
        if (_released) return;
        _released = true;
        _ = StopAsync();
        _ffmpegService.AvailabilityChanged -= OnFfmpegAvailabilityChanged;
        I18nManager.Instance.CultureChanged -= OnCultureChanged;
        foreach (var item in FileItems) item.Owner = null;
        _viewStateService.Unregister(this);
    }
}
