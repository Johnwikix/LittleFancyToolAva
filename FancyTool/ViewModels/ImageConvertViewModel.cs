using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using FancyToolAva.Models;
using FancyToolAva.Models.ViewStates;
using FancyToolAva.Services;
using Serilog;

namespace FancyToolAva.ViewModels;

public partial class ImageConvertViewModel : BatchFileViewModel<ImageFileItem>, IViewState, IViewLifecycle
{
    private static IReadOnlySet<string> ImageExtensions => FancyToolAva.Utils.BatchInputFormats.Image;

    private readonly IImageConversionService _imageConversionService;
    private readonly ISuperResolutionService _superResolutionService;

    public bool HasWindowsAcceleration => OperatingSystem.IsWindows();
    public bool CanEditOptions => CanModify() && !IsHardwareInstalling;

    public bool PreferSrNpu
    {
        get => _superResolutionService.PreferNpu;
        set
        {
            if (!CanEditOptions || !HasWindowsAcceleration || value == _superResolutionService.PreferNpu) return;
            _superResolutionService.PreferNpu = value;
            SrDeviceText = string.Empty;
            OnPropertyChanged();
        }
    }

    public string SrDeviceText { get => field; private set => SetProperty(ref field, value); } = string.Empty;
    string IViewState.ViewName => "imageConvertView";

    public override string DropHint => LocalizationRegistry.Get("ImageConvert.Hint_Drop");
    protected override Task ResumePendingAsync() => ConvertAsync(unfinishedOnly: true);
    protected override bool CanResume() => base.CanResume() && CanStartConvert();
    protected override string FilePickerTitle => LocalizationRegistry.Get("ImageConvert.Picker_SelectImage");
    protected override string FolderPickerTitle => LocalizationRegistry.Get("ImageConvert.Picker_SelectImageFolder");
    protected override IReadOnlyList<FilePickerFileType> FileTypes =>
        [new(LocalizationRegistry.Get("ImageConvert.Picker_ImageFile")) { Patterns = ImageExtensions.Select(x => "*" + x).ToArray() }];
    protected override bool AcceptFile(string path) => ImageExtensions.Contains(Path.GetExtension(path));
    protected override ImageFileItem CreateItem(string path) => new(path);

    public string? OutputFolder
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
                OpenOutputFolderCommand.NotifyCanExecuteChanged();
        }
    }

    public int FormatIndex
    {
        get => field;
        set
        {
            if ((uint)value >= AvailableFormats.Count || !SetProperty(ref field, value)) return;
            OnPropertyChanged(nameof(IsIcoMode));
            OnPropertyChanged(nameof(IsHeicMode));
            OnPropertyChanged(nameof(IsGifMode));
            RefreshConversionOptions();
        }
    }

    public bool IsDownscaleEnabled
    {
        get => field;
        set
        {
            if (!SetProperty(ref field, value)) return;
            if (value) IsSuperResolutionEnabled = false;
        }
    }

    public int DownscalePercent
    {
        get;
        set => SetProperty(ref field, Math.Clamp(value, 10, 100));
    } = 100;

    public int SelectedFilterIndex
    {
        get;
        set { if ((uint)value < AvailableFilters.Count) SetProperty(ref field, value); }
    }

    public int SelectedSizeIndex
    {
        get;
        set { if ((uint)value < AvailableSizes.Count) SetProperty(ref field, value); }
    } = 2;

    public bool IsSuperResolutionEnabled
    {
        get;
        set
        {
            if (!SetProperty(ref field, value)) return;
            if (value) IsDownscaleEnabled = false;
            RefreshConversionOptions();
        }
    }

    public int SelectedSrModelIndex
    {
        get;
        set
        {
            if ((uint)value >= AvailableSuperResolutionModels.Count || !SetProperty(ref field, value)) return;
            SrDeviceText = string.Empty;
            RefreshConversionOptions();
        }
    } = 3;

    public int SelectedSrScaleIndex
    {
        get => field;
        set { if (value >= 0) SetProperty(ref field, Math.Clamp(value, 0, 1)); }
    } = 0;

    public List<int> AvailableSrScales { get; } = [2, 4];
    public List<string> AvailableSrScaleLabels { get; } = ["2x", "4x"];

    public IReadOnlyList<LocalizedOption> AvailableSrModelLabels { get; } =
    [
        new("ImageConvert.SrModel_RealEsrganX4"),
        new("ImageConvert.SrModel_RealEsrganX4Anime"),
        new("ImageConvert.SrModel_RealEsrganGeneralX4v3"),
        new("ImageConvert.SrModel_SpanClearRealityV1")
    ];

    private int _modelCheck;
    private bool? _modelInstalled;
    public bool IsSuperResolutionReady => IsSuperResolutionEnabled && !IsIcoMode && _modelInstalled == true;
    public bool ShowModelMissingHint => IsSuperResolutionEnabled && !IsIcoMode && _modelInstalled == false && !IsSuperResolutionDownloading;

    private void RefreshConversionOptions()
    {
        StartConvertCommand.NotifyCanExecuteChanged();
        ResumeCommand.NotifyCanExecuteChanged();
        int version = ++_modelCheck;
        PublishModelAvailability(null);
        if (!IsSuperResolutionEnabled || IsIcoMode || IsSuperResolutionDownloading || IsDisposed || Operations.Stopping)
            return;
        _ = CheckModelAsync(AvailableSuperResolutionModels[SelectedSrModelIndex], version);
    }

    private async Task CheckModelAsync(SuperResolutionModel model, int version)
    {
        // 自定义模型目录可能在慢速共享盘。绑定取值和下载进度通知都不应触发同步文件查询。
        using var work = Operations.Begin();
        try
        {
            bool exists = await Task.Run(() => _superResolutionService.IsModelAvailable(model));
            if (version == _modelCheck && !IsDisposed && !Operations.Stopping) PublishModelAvailability(exists);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "无法查询图片模型 {Model} 的本地状态", model);
        }
    }

    private void PublishModelAvailability(bool? available)
    {
        _modelInstalled = available;
        OnPropertyChanged(nameof(IsSuperResolutionReady));
        OnPropertyChanged(nameof(ShowModelMissingHint));
    }

    public bool IsSuperResolutionDownloading => _superResolutionService.IsDownloading;

    public double ModelDownloadProgress
    {
        get => field;
        private set => SetProperty(ref field, value);
    } = 0.0;

    public string ModelDownloadStatusText
    {
        get => field ?? string.Empty;
        private set => SetProperty(ref field, value);
    } = string.Empty;

    public bool IsIcoMode => AvailableFormats[FormatIndex] == "ico";
    public bool IsHeicMode => AvailableFormats[FormatIndex] == "heic";
    public bool IsGifMode => AvailableFormats[FormatIndex] == "gif";

    protected override void RefreshCommands()
    {
        OnPropertyChanged(nameof(CanEditOptions));
        PickOutputFolderCommand.NotifyCanExecuteChanged();
        OpenOutputFolderCommand.NotifyCanExecuteChanged();
        StartConvertCommand.NotifyCanExecuteChanged();
        InstallSrAccelerationCommand.NotifyCanExecuteChanged();
    }

    public List<string> AvailableFormats { get; } = ["jpg", "png", "bmp", "webp", "tiff", "dds", "jxl", "heic", "ico", "gif"];
    public List<string> AvailableFilters { get; } = ["Lanczos", "Mitchell", "Catrom", "Cubic", "Triangle", "Box"];
    public List<int> AvailableSizes { get; } = [16, 32, 48, 64, 128, 256];
    public List<SuperResolutionModel> AvailableSuperResolutionModels { get; } = Enum.GetValues<SuperResolutionModel>()
        .ToList();

    public ImageConvertViewModel(
        IImageConversionService imageConversionService,
        ISuperResolutionService superResolutionService,
        IFileDialogService fileDialogService,
        INotificationService notificationService,
        IViewStateService viewStateService)
        : base(fileDialogService, notificationService, viewStateService)
    {
        _imageConversionService = imageConversionService;
        _superResolutionService = superResolutionService;
        viewStateService.Register(this);
        _superResolutionService.DownloadProgressChanged += OnDownloadProgressChanged;
        _superResolutionService.IsDownloadingChanged += OnIsDownloadingChanged;
        _superResolutionService.DeviceChanged += OnDeviceChanged;
    }

    void IViewLifecycle.OnNavigatedTo()
    {
        foreach (var label in AvailableSrModelLabels) label.Refresh();
        RefreshConversionOptions();
    }

    void IViewLifecycle.OnNavigatedFrom()
    {
        // 切换到设置页只使旧目录查询失效，用户启动的转换继续执行。
        ++_modelCheck;
    }

    private void OnDeviceChanged(VideoSrDevice device) => Dispatcher.UIThread.Post(() =>
    {
        if (!IsDisposed)
            SrDeviceText = device.Name + (device.FallbackReason != null ? " · " + LocalizationRegistry.Get("VideoTranscode.Sr_Fallback") : string.Empty);
    });

    public override void Dispose()
    {
        if (IsDisposed) return;
        _superResolutionService.DownloadProgressChanged -= OnDownloadProgressChanged;
        _superResolutionService.IsDownloadingChanged -= OnIsDownloadingChanged;
        _superResolutionService.DeviceChanged -= OnDeviceChanged;
        _hardwareInstallCts?.Cancel();
        base.Dispose();
    }

    private void OnIsDownloadingChanged(object? sender, bool downloading)
    {
        if (IsDisposed) return;
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnIsDownloadingChanged(sender, downloading));
            return;
        }
        OnPropertyChanged(nameof(IsSuperResolutionDownloading));
        if (downloading)
        {
            ModelDownloadProgress = 0;
            ModelDownloadStatusText = LocalizationRegistry.Get("ImageConvert.Stage_Connecting");
        }
        RefreshConversionOptions();
    }

    private void OnDownloadProgressChanged(ModelDownloadProgress p)
    {
        if (IsDisposed) return;
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnDownloadProgressChanged(p));
            return;
        }
        if (p.Stage == ModelDownloadStage.Failed)
        {
            ModelDownloadStatusText = p.Message ?? p.FileName;
        }
        else if (p.TotalBytes is long total && total > 0)
        {
            ModelDownloadProgress = Math.Clamp((double)p.BytesDownloaded / total, 0, 1);
            ModelDownloadStatusText =
                $"{p.FileName}  {(p.BytesDownloaded / 1024.0 / 1024.0):0.0} / {(total / 1024.0 / 1024.0):0.0} MB";
        }
        else
        {
            ModelDownloadStatusText = p.Message ?? p.Stage switch
            {
                ModelDownloadStage.Connecting => LocalizationRegistry.Get("ImageConvert.Stage_Connecting"),
                ModelDownloadStage.Verifying => LocalizationRegistry.Get("ImageConvert.Stage_Verifying"),
                ModelDownloadStage.Done => LocalizationRegistry.Get("ImageConvert.Stage_Done"),
                _ => p.FileName
            };
        }

    }

    object IViewState.CaptureState() => new ImageConvertViewState
    {
        FormatIndex = FormatIndex,
        OutputFolder = OutputFolder,
        IsDownscaleEnabled = IsDownscaleEnabled,
        DownscalePercent = DownscalePercent,
        SelectedFilterIndex = SelectedFilterIndex,
        SelectedSizeIndex = SelectedSizeIndex,
        IsSuperResolutionEnabled = IsSuperResolutionEnabled,
        // JSON 字段沿用旧名，但保存稳定模型编号，兼容旧版本的六项索引。
        SelectedSrModelIndex = SelectedSrModelIndex >= 0 && SelectedSrModelIndex < AvailableSuperResolutionModels.Count
            ? (int)AvailableSuperResolutionModels[SelectedSrModelIndex]
            : (int)SuperResolutionModel.SpanClearRealityV1,
        SelectedSrScaleIndex = SelectedSrScaleIndex
    };

    void IViewState.RestoreState(object state)
    {
        if (state is ImageConvertViewState s)
        {
            FormatIndex = (uint)s.FormatIndex < AvailableFormats.Count ? s.FormatIndex : 0;
            OutputFolder = s.OutputFolder;
            IsDownscaleEnabled = s.IsDownscaleEnabled;
            DownscalePercent = s.DownscalePercent is >= 10 and <= 100 ? s.DownscalePercent : 100;
            SelectedFilterIndex = Math.Clamp(s.SelectedFilterIndex, 0, AvailableFilters.Count - 1);
            SelectedSizeIndex = Math.Clamp(s.SelectedSizeIndex, 0, AvailableSizes.Count - 1);
            int modelIndex = AvailableSuperResolutionModels.IndexOf((SuperResolutionModel)s.SelectedSrModelIndex);
            SelectedSrModelIndex = modelIndex >= 0
                ? modelIndex
                : AvailableSuperResolutionModels.IndexOf(SuperResolutionModel.SpanClearRealityV1);
            SelectedSrScaleIndex = s.SelectedSrScaleIndex is 0 or 1 ? s.SelectedSrScaleIndex : 0;
            // 未安装的模型在用户启动转换时再准备，恢复界面本身不触发联网。
            IsSuperResolutionEnabled = s.IsSuperResolutionEnabled;
        }
    }

    [RelayCommand(CanExecute = nameof(CanModify))]
    private async Task PickOutputFolder()
    {
        if (!CanModify()) return;
        string? folder = await Dialogs.PickFolderAsync(LocalizationRegistry.Get("ImageConvert.Picker_SelectOutputDir"));
        if (folder != null && CanModify()) OutputFolder = folder;
    }

    [RelayCommand(CanExecute = nameof(CanOpenOutputFolder))]
    private void OpenOutputFolder()
    {
        if (CanOpenOutputFolder() && OutputFolder != null)
            Dialogs.OpenInExplorer(OutputFolder);
    }

    private bool CanOpenOutputFolder()
        => CanModify() && !string.IsNullOrWhiteSpace(OutputFolder);

    [RelayCommand(CanExecute = nameof(CanStartConvert))]
    private Task StartConvert() => ConvertAsync(unfinishedOnly: false);

    private async Task ConvertAsync(bool unfinishedOnly)
    {
        if (!CanStartConvert()) return;
        string format = AvailableFormats[FormatIndex];
        bool sr = IsSuperResolutionEnabled && !IsIcoMode;
        SuperResolutionModel? model = sr ? AvailableSuperResolutionModels[SelectedSrModelIndex] : null;
        int scale = AvailableSrScales[SelectedSrScaleIndex];
        int size = AvailableSizes[Math.Clamp(SelectedSizeIndex, 0, AvailableSizes.Count - 1)];
        string? filter = IsDownscaleEnabled ? AvailableFilters[Math.Clamp(SelectedFilterIndex, 0, AvailableFilters.Count - 1)] : null;
        int? percent = IsDownscaleEnabled ? Math.Clamp(DownscalePercent, 10, 100) : null;

        // 模型准备失败时整批停止，不能将用户要求的超分悄悄降级为普通转码。
        await RunBatchAsync(OutputFolder, LocalizationRegistry.Get("ImageConvert.Picker_SelectOutputDir"),
            path => OutputFolder = path, sr ? 1 : Math.Min(3, Environment.ProcessorCount),
            item => Path.ChangeExtension(item.FileName, format), item => item.Status = FileStatus.Converting,
            async (input, output, progress, ct) =>
            {
                if (format == "ico")
                {
                    if (!await _imageConversionService.SaveAsIcoAsync(input, output, size, ct, overwrite: false))
                        throw new InvalidOperationException(LocalizationRegistry.Get("ImageConvert.Msg_EncodeFailed", format));
                }
                else if (await _imageConversionService.ConvertImageFormatAsync(input, output, format, ct,
                    filterType: filter, progress: progress, scalePercent: percent, superResolutionModel: model,
                    superResolutionScale: scale, superResolutionService: sr ? _superResolutionService : null, overwrite: false) == null)
                {
                    throw new InvalidOperationException(LocalizationRegistry.Get("ImageConvert.Msg_EncodeFailed", format));
                }
            },
            release: sr ? () => Task.Run(_superResolutionService.ReleaseSessions) : null,
            prepare: model.HasValue ? ct => _superResolutionService.PrepareModelAsync(model.Value, ct) : null,
            unfinishedOnly: unfinishedOnly);
    }

    private bool CanStartConvert() => HasWork() && !IsHardwareInstalling &&
        (!IsHeicMode || OperatingSystem.IsWindows()) && (IsIcoMode || !IsSuperResolutionEnabled ||
        (!IsSuperResolutionDownloading && (uint)SelectedSrModelIndex < AvailableSuperResolutionModels.Count));
}
