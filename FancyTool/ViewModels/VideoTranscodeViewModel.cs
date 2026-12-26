using System.Collections.ObjectModel;
using System.Globalization;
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

public partial class VideoTranscodeViewModel : ViewModelBase, IViewState, IViewLifecycle, IShutdownParticipant, IVideoFileItemOwner, IDisposable
{
    private static IReadOnlySet<string> VideoExtensions => BatchInputFormats.Video;

    private static bool IsVideoFile(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        return VideoExtensions.Contains(Path.GetExtension(path));
    }

    private readonly IVideoTranscodeService _videoService;
    private readonly IFfmpegService _ffmpegService;
    private readonly IFileDialogService _fileDialogService;
    private readonly INotificationService _notificationService;
    private readonly IViewStateService _viewStateService;
    private readonly AppPreferences _preferences;
    private MediaBatch? _batch;
    private readonly MediaProbeQueue<VideoFileItem, VideoProbeInfo> _probes;
    private readonly UiOperationTracker _activity = new();
    private bool IsStopping => _activity.Stopping;
    private bool _released;
    private bool _isApplyingPreset;
    private bool _suppressPresetReset;
    private bool _probeFailureNotified;

    string IViewState.ViewName => "videoTranscodeView";

    public RangeObservableCollection<VideoFileItem> FileItems { get; } = [];

    public IReadOnlyList<LocalizedOption> HdrOutputOptions { get; } = [new LocalizedOption("VideoTranscode.Hdr_SameAsSource"),
        new LocalizedOption("VideoTranscode.Hdr_ForceHdr"), new LocalizedOption("VideoTranscode.Hdr_ForceSdr")];
    public int HdrOutputIndex
    {
        get;
        set
        {
            if (!IsBusy && value >= 0 && SetProperty(ref field, Math.Clamp(value, 0, 2))) ResetPresetToCustom();
        }
    }

    public VideoFileItem? SelectedFileItem
    {
        get => field;
        set
        {
            if (IsStopping) return;
            bool restoreSelection = value == null && FileItems.Count > 0;
            if (restoreSelection) value = FileItems[0];
            if (ReferenceEquals(field, value))
            {
                // ListBox clears its selection after processing a collection removal; restore it after that event.
                if (restoreSelection) Dispatcher.UIThread.Post(() => OnPropertyChanged(nameof(SelectedFileItem)));
                return;
            }
            if (field != null) field.PropertyChanged -= OnSelectedItemChanged;
            SetProperty(ref field, value);
            if (field != null) field.PropertyChanged += OnSelectedItemChanged;
            RefreshEditor();
        }
    }

    public string? OutputFolder
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                InvalidateCanOpenOutputFolder();
                OnPropertyChanged(nameof(IsOutputFolderEmpty));
            }
        }
    }

    public bool IsOutputFolderEmpty => string.IsNullOrWhiteSpace(OutputFolder);

    // FFmpeg（进程内内置库）
    public bool IsFfmpegAvailable => _ffmpegService.IsAvailable;
    public string FfmpegStatusText => _ffmpegService.IsAvailable
        ? LocalizationRegistry.Get("VideoTranscode.Msg_FfmpegReady", _ffmpegService.VersionInfo ?? "FFmpeg")
        : _ffmpegService.LastError ?? LocalizationRegistry.Get("VideoTranscode.Msg_FfmpegNotAvailable");
    public bool ShowFfmpegMissing => !_ffmpegService.IsAvailable;

    // Container / Codecs
    public List<string> AvailableContainers { get; } = ["MP4", "MKV", "MOV", "AVI", "GIF"];
    public List<VideoContainer> ContainerValues { get; } = Enum.GetValues<VideoContainer>().ToList();

    public string? SelectedContainer
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(IsGifMode));
                OnPropertyChanged(nameof(ShowInterpolationRate));
                OnPropertyChanged(nameof(ShowTwoPass));
                RefreshCodecChoices();
                OnPropertyChanged(nameof(ContainerIndex));
                ResetPresetToCustom();
            }
        }
    } = "MP4";

    public int ContainerIndex
    {
        get => Math.Max(AvailableContainers.IndexOf(SelectedContainer ?? "MP4"), 0);
        set
        {
            var clamped = Math.Clamp(value, 0, AvailableContainers.Count - 1);
            SelectedContainer = AvailableContainers[clamped];
        }
    }

    public bool IsGifMode => SelectedContainer == "GIF";

    /// <summary>流复制（不重编码直通）：画质/滤镜/AI 增强与硬件后端均不可用，服务侧同样拒绝冲突组合。</summary>
    public bool IsVideoCopyMode => SelectedVideoCodec == "Copy";
    public bool IsAudioCopyMode => SelectedAudioCodec == "Copy";

    // Video codecs filtered
    public List<string> AllVideoCodecLabels { get; } = ["H.264 (x264)", "H.265 (x265)", "AV1 (aom)", "AV1 (SVT)", "VP8", "VP9", "MPEG-4", "GIF", "Copy"];
    public List<VideoCodec> AllVideoCodecValues { get; } = Enum.GetValues<VideoCodec>().ToList();

    public List<string> FilteredVideoCodecs
    {
        get
        {
            var container = MapContainerLabelToEnum(SelectedContainer);
            return FilterVideoCodecsForContainer(container);
        }
    }

    public List<string> FilteredAudioCodecs
    {
        get
        {
            var container = MapContainerLabelToEnum(SelectedContainer);
            return FilterAudioCodecsForContainer(container);
        }
    }

    private static VideoContainer MapContainerLabelToEnum(string? label) => label switch
    {
        "MP4" => VideoContainer.Mp4,
        "MKV" => VideoContainer.Mkv,
        "MOV" => VideoContainer.Mov,
        "AVI" => VideoContainer.Avi,
        "GIF" => VideoContainer.Gif,
        _ => VideoContainer.Mp4
    };

    // 保留公共选项的实例。替换整个 ItemsSource 会让 ComboBox 清空仍可选的编码器。
    private void RefreshCodecChoices()
    {
        var video = FilteredVideoCodecs;
        var audio = FilteredAudioCodecs;
        _refreshingCodecs = true;
        try
        {
            MediaOption.UpdateCodecs(VideoCodecOptions, video);
            MediaOption.UpdateCodecs(AudioCodecOptions, audio);
        }
        finally { _refreshingCodecs = false; }
        OnPropertyChanged(nameof(FilteredVideoCodecs));
        OnPropertyChanged(nameof(FilteredAudioCodecs));
        EnsureCodecSelectionValid();
        OnPropertyChanged(nameof(VideoCodecIndex));
        OnPropertyChanged(nameof(AudioCodecIndex));
        OnPropertyChanged(nameof(SelectedVideoOption));
        OnPropertyChanged(nameof(SelectedAudioOption));
    }

    /// <summary>按值校验：有交集保留（归一到新集合实例），无交集回落首项，避免 ComboBox 空选。</summary>
    private void EnsureCodecSelectionValid()
    {
        var vList = FilteredVideoCodecs;
        var aList = FilteredAudioCodecs;
        if (SelectedVideoCodec is null || !vList.Contains(SelectedVideoCodec))
            SelectedVideoCodec = vList.Count > 0 ? vList[0] : null;
        else
        {
            var idx = vList.IndexOf(SelectedVideoCodec);
            if (idx >= 0 && !ReferenceEquals(vList[idx], SelectedVideoCodec))
                SelectedVideoCodec = vList[idx];
        }
        if (SelectedAudioCodec is null || !aList.Contains(SelectedAudioCodec))
            SelectedAudioCodec = aList.Count > 0 ? aList[0] : null;
        else
        {
            var idx = aList.IndexOf(SelectedAudioCodec);
            if (idx >= 0 && !ReferenceEquals(aList[idx], SelectedAudioCodec))
                SelectedAudioCodec = aList[idx];
        }
    }

    [Obsolete("仅为兼容旧索引调用保留，请使用 SelectedVideoCodec/SelectedAudioCodec")]
    private void UpdateCodecIndicesForContainer() => EnsureCodecSelectionValid();

    private void ResetPresetToCustom()
    {
        if (_isApplyingPreset || _suppressPresetReset) return;
        if (HandbrakePresetIndex != (int)VideoPreset.Custom)
        {
            HandbrakePresetIndex = (int)VideoPreset.Custom;
        }
    }

    private List<string> FilterVideoCodecsForContainer(VideoContainer c)
    {
        List<string> list = c switch
        {
            VideoContainer.Gif => ["GIF"],
            VideoContainer.Mp4 => ["H.264 (x264)", "H.265 (x265)", "AV1 (aom)", "AV1 (SVT)", "MPEG-4"],
            VideoContainer.Mkv => ["H.264 (x264)", "H.265 (x265)", "AV1 (aom)", "AV1 (SVT)", "VP8", "VP9", "MPEG-4"],
            VideoContainer.Mov => ["H.264 (x264)", "H.265 (x265)", "MPEG-4"],
            VideoContainer.Avi => ["H.264 (x264)", "MPEG-4"],
            _ => ["H.264 (x264)", "H.265 (x265)", "AV1 (aom)"]
        };
        // 流复制：非 GIF 容器且未开启拼接（拼接是多段归一化重编码管线，copy 语义不成立）
        if (c != VideoContainer.Gif && !IsConcatMode) list.Add("Copy");
        return list;
    }

    private List<string> FilterAudioCodecsForContainer(VideoContainer c)
    {
        List<string> list = c switch
        {
            VideoContainer.Gif => ["None"],
            VideoContainer.Mp4 => ["AAC", "MP3", "AC3", "Opus", "None"],
            VideoContainer.Mkv => ["AAC", "MP3", "Opus", "Vorbis", "FLAC", "AC3", "None"],
            VideoContainer.Mov => ["AAC", "MP3", "AC3", "None"],
            VideoContainer.Avi => ["MP3", "AAC", "AC3", "None"],
            _ => ["AAC", "MP3", "Opus", "None"]
        };
        if (c != VideoContainer.Gif && !IsConcatMode) list.Add("Copy");
        return list;
    }

    public string? SelectedVideoCodec
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(VideoCodecIndex));
                OnPropertyChanged(nameof(SelectedVideoOption));
                OnPropertyChanged(nameof(IsVideoCopyMode));
                OnPropertyChanged(nameof(ShowTwoPass));
                ResetPresetToCustom();
            }
        }
    } = "H.264 (x264)";

    public string? SelectedAudioCodec
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(AudioCodecIndex));
                OnPropertyChanged(nameof(SelectedAudioOption));
                OnPropertyChanged(nameof(IsAudioCopyMode));
                ResetPresetToCustom();
            }
        }
    } = "AAC";

    public int VideoCodecIndex => SelectedVideoCodec is null ? 0 : Math.Max(FilteredVideoCodecs.IndexOf(SelectedVideoCodec), 0);

    public int AudioCodecIndex => SelectedAudioCodec is null ? 0 : Math.Max(FilteredAudioCodecs.IndexOf(SelectedAudioCodec), 0);

    // 过滤编码器时忽略下拉框产生的临时选择，待两个列表稳定后统一校验。
    public MediaOption? SelectedVideoOption
    {
        get => VideoCodecOptions.FirstOrDefault(option => option.Value == SelectedVideoCodec);
        set
        {
            if (!_refreshingCodecs && value != null && VideoCodecOptions.Contains(value)) SelectedVideoCodec = value.Value;
        }
    }

    public MediaOption? SelectedAudioOption
    {
        get => AudioCodecOptions.FirstOrDefault(option => option.Value == SelectedAudioCodec);
        set
        {
            if (!_refreshingCodecs && value != null && AudioCodecOptions.Contains(value)) SelectedAudioCodec = value.Value;
        }
    }

    public List<string> HardwareBackendLabels { get; } = ["Software (CPU)", "NVIDIA NVENC", "Intel QSV/VAAPI", "AMD AMF/VAAPI"];
    public string? SelectedHardwareBackend
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(IsVaapiBackend));
                OnPropertyChanged(nameof(ShowTwoPass));
                OnPropertyChanged(nameof(HardwareBackendIndex));
            }
        }
    } = "Software (CPU)";

    public int HardwareBackendIndex
    {
        get => Math.Max(HardwareBackendLabels.IndexOf(SelectedHardwareBackend ?? "Software (CPU)"), 0);
        set
        {
            if (value >= 0 && value < HardwareBackendLabels.Count)
                SelectedHardwareBackend = HardwareBackendLabels[value];
        }
    }

    public bool IsVaapiBackend => ((HardwareBackend)HardwareBackendIndex == HardwareBackend.Intel || (HardwareBackend)HardwareBackendIndex == HardwareBackend.Amd) && !OperatingSystem.IsWindows();

    public List<string> RateControlLabels { get; } = ["CRF / Quality", "Bitrate"];
    public string? SelectedRateControl
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(IsCrfMode));
                OnPropertyChanged(nameof(IsBitrateMode));
                OnPropertyChanged(nameof(ShowTwoPass));
                OnPropertyChanged(nameof(RateControlIndex));
                ResetPresetToCustom();
            }
        }
    } = "CRF / Quality";

    public int RateControlIndex
    {
        get => Math.Max(RateControlLabels.IndexOf(SelectedRateControl ?? "CRF / Quality"), 0);
        set
        {
            if (value >= 0 && value < RateControlLabels.Count)
                SelectedRateControl = RateControlLabels[value];
        }
    }

    public bool IsCrfMode => SelectedRateControl == "CRF / Quality";
    public bool IsBitrateMode => SelectedRateControl == "Bitrate";
    public bool ShowTwoPass => IsBitrateMode && !IsGifMode && !IsVideoCopyMode && HardwareBackendIndex == 0;
    public bool IsTwoPassEnabled
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value)) ResetPresetToCustom();
        }
    } = false;

    public bool IncludeAllInFolderScan
    {
        get => field;
        set => SetProperty(ref field, value);
    }

    /// <summary>拼接模式：列表按当前顺序拼接为单个输出，每段可独立设置循环次数；不支持 AI 超分/插帧，也不支持流复制。</summary>
    public bool IsConcatMode
    {
        get => field;
        set
        {
            if (IsBusy || IsStopping) return;
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(ShowPauseButton));
                // 拼接开关改变 Copy 是否可选，回落后 SelectedVideoCodec/AudioCodec setter 自行通知派生属性
                RefreshCodecChoices();
                InvalidateAllCommands();
            }
        }
    }

    /// <summary>拼接是单次编码会话，段间无暂停粒度，隐藏暂停按钮（停止仍可用）。</summary>
    public bool ShowPauseButton => IsBusy && !IsConcatMode && _batch is { Scanning: false };

    public int CrfValue
    {
        get => field;
        set
        {
            if (SetProperty(ref field, Math.Clamp(value, 0, 51))) ResetPresetToCustom();
        }
    } = 23;

    public int VideoBitrateKbps
    {
        get => field;
        set
        {
            if (SetProperty(ref field, Math.Clamp(value, 100, 100000))) ResetPresetToCustom();
        }
    } = 2500;

    public int AudioBitrateKbps
    {
        get => field;
        set
        {
            if (SetProperty(ref field, Math.Clamp(value, 32, 512))) ResetPresetToCustom();
        }
    } = 128;

    public double AudioGainDb
    {
        get => field;
        set
        {
            double clamped = Math.Clamp(value, -30.0, 30.0);
            // align to 0.5 dB steps to keep slider/numeric in sync
            clamped = Math.Round(clamped * 2.0) / 2.0;
            if (SetProperty(ref field, clamped)) ResetPresetToCustom();
        }
    } = 0;

    public List<string> PresetLabels { get; } = ["Ultrafast", "Superfast", "Veryfast", "Faster", "Fast", "Medium", "Slow", "Slower", "Veryslow", "Placebo"];
    public string? SelectedPreset
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(PresetIndex));
                ResetPresetToCustom();
            }
        }
    } = "Medium";

    public int PresetIndex
    {
        get => Math.Max(PresetLabels.IndexOf(SelectedPreset ?? "Medium"), 0);
        set
        {
            if (value >= 0 && value < PresetLabels.Count)
                SelectedPreset = PresetLabels[value];
        }
    }

    // Output presets — order must match VideoPreset enum (for persistence)
    public List<string> HandbrakePresetLabels { get; } = [
        "Custom",
        "Fast 1080p30",
        "HQ 1080p30",
        "Fast 720p30",
        "HQ 720p30",
        "Fast 480p30",
        "GIF 480p 15fps",
        "Fast 1440p30",
        "HQ 1440p30",
        "Fast 2160p30",
        "HQ 2160p30",
        "Fast 1080p30 (x265)",
        "HQ 1080p30 (x265)",
        "Fast 720p30 (x265)",
        "HQ 720p30 (x265)",
        "Fast 480p30 (x265)",
        "Fast 1440p30 (x265)",
        "HQ 1440p30 (x265)",
        "Fast 2160p30 (x265)",
        "HQ 2160p30 (x265)"
    ];

    public string? SelectedHandbrakePreset
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(HandbrakePresetIndex));
                if (!_suppressPresetReset && value is not null && value != "Custom")
                {
                    var preset = MapHandbrakeLabelToPreset(value);
                    if (preset != VideoPreset.Custom)
                        ApplyHandbrakePreset(preset);
                }
            }
        }
    } = "Custom";

    public int HandbrakePresetIndex
    {
        get => Math.Max(HandbrakePresetLabels.IndexOf(SelectedHandbrakePreset ?? "Custom"), 0);
        set
        {
            if (value >= 0 && value < HandbrakePresetLabels.Count)
                SelectedHandbrakePreset = HandbrakePresetLabels[value];
        }
    }

    private static VideoPreset MapHandbrakeLabelToPreset(string label) => label switch
    {
        "Fast 1080p30" => VideoPreset.Fast1080p30,
        "HQ 1080p30" => VideoPreset.HQ1080p30,
        "Fast 720p30" => VideoPreset.Fast720p30,
        "HQ 720p30" => VideoPreset.HQ720p30,
        "Fast 480p30" => VideoPreset.Fast480p30,
        "GIF 480p 15fps" => VideoPreset.Gif480p,
        "Fast 1440p30" => VideoPreset.Fast1440p30,
        "HQ 1440p30" => VideoPreset.HQ1440p30,
        "Fast 2160p30" => VideoPreset.Fast2160p30,
        "HQ 2160p30" => VideoPreset.HQ2160p30,
        "Fast 1080p30 (x265)" => VideoPreset.Fast1080p30X265,
        "HQ 1080p30 (x265)" => VideoPreset.HQ1080p30X265,
        "Fast 720p30 (x265)" => VideoPreset.Fast720p30X265,
        "HQ 720p30 (x265)" => VideoPreset.HQ720p30X265,
        "Fast 480p30 (x265)" => VideoPreset.Fast480p30X265,
        "Fast 1440p30 (x265)" => VideoPreset.Fast1440p30X265,
        "HQ 1440p30 (x265)" => VideoPreset.HQ1440p30X265,
        "Fast 2160p30 (x265)" => VideoPreset.Fast2160p30X265,
        "HQ 2160p30 (x265)" => VideoPreset.HQ2160p30X265,
        _ => VideoPreset.Custom
    };

    // Filters
    public List<string> ScaleModeLabels { get; } = ["None", "Fit Within", "Exact", "Fix Width", "Fix Height"];
    public string? SelectedScaleMode
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(IsScaleActive));
                OnPropertyChanged(nameof(ScaleModeIndex));
                ResetPresetToCustom();
            }
        }
    } = "None";

    public int ScaleModeIndex
    {
        get => Math.Max(ScaleModeLabels.IndexOf(SelectedScaleMode ?? "None"), 0);
        set
        {
            if (value >= 0 && value < ScaleModeLabels.Count)
                SelectedScaleMode = ScaleModeLabels[value];
        }
    }

    public bool IsScaleActive => SelectedScaleMode != "None";

    public int ScaleWidth
    {
        get => field;
        set
        {
            if (SetProperty(ref field, Math.Clamp(value, 16, 8192))) ResetPresetToCustom();
        }
    } = 1920;

    public int ScaleHeight
    {
        get => field;
        set
        {
            if (SetProperty(ref field, Math.Clamp(value, 16, 8192))) ResetPresetToCustom();
        }
    } = 1080;

    public bool KeepAspect
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value)) ResetPresetToCustom();
        }
    } = true;

    public bool CropEnabled
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value)) ResetPresetToCustom();
        }
    }

    public int CropTop { get => field; set { if (SetProperty(ref field, Math.Clamp(value, 0, 1000))) ResetPresetToCustom(); } } = 0;
    public int CropBottom { get => field; set { if (SetProperty(ref field, Math.Clamp(value, 0, 1000))) ResetPresetToCustom(); } } = 0;
    public int CropLeft { get => field; set { if (SetProperty(ref field, Math.Clamp(value, 0, 1000))) ResetPresetToCustom(); } } = 0;
    public int CropRight { get => field; set { if (SetProperty(ref field, Math.Clamp(value, 0, 1000))) ResetPresetToCustom(); } } = 0;

    public List<string> FpsModeLabels { get; } = ["Same as Source", "Fixed", "Peak (max)"];
    public string? SelectedFpsMode
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(IsFpsActive));
                OnPropertyChanged(nameof(FpsModeIndex));
                ResetPresetToCustom();
            }
        }
    } = "Same as Source";

    public int FpsModeIndex
    {
        get => Math.Max(FpsModeLabels.IndexOf(SelectedFpsMode ?? "Same as Source"), 0);
        set
        {
            if (value >= 0 && value < FpsModeLabels.Count)
                SelectedFpsMode = FpsModeLabels[value];
        }
    }
    public bool IsFpsActive => SelectedFpsMode != "Same as Source";
    public double FpsValue
    {
        get => field;
        set
        {
            if (SetProperty(ref field, Math.Clamp(value, 1, 120))) ResetPresetToCustom();
        }
    } = 30;

    public List<string> DeinterlaceLabels { get; } = ["None", "Yadif", "Bwdif"];
    public string? SelectedDeinterlace
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(DeinterlaceIndex));
                ResetPresetToCustom();
            }
        }
    } = "None";

    public int DeinterlaceIndex
    {
        get => Math.Max(DeinterlaceLabels.IndexOf(SelectedDeinterlace ?? "None"), 0);
        set
        {
            if (value >= 0 && value < DeinterlaceLabels.Count)
                SelectedDeinterlace = DeinterlaceLabels[value];
        }
    }

    public List<string> DenoiseLabels { get; } = ["None", "Light (hqdn3d)", "Medium", "Strong"];
    public string? SelectedDenoise
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(DenoiseIndex));
                ResetPresetToCustom();
            }
        }
    } = "None";

    public int DenoiseIndex
    {
        get => Math.Max(DenoiseLabels.IndexOf(SelectedDenoise ?? "None"), 0);
        set
        {
            if (value >= 0 && value < DenoiseLabels.Count)
                SelectedDenoise = DenoiseLabels[value];
        }
    }

    // GIF specific
    public int GifWidth
    {
        get => field;
        set
        {
            if (SetProperty(ref field, Math.Clamp(value, 16, 1920))) ResetPresetToCustom();
        }
    } = 480;
    public int GifFps
    {
        get => field;
        set
        {
            if (SetProperty(ref field, Math.Clamp(value, 1, 30))) ResetPresetToCustom();
        }
    } = 15;
    public int GifMaxColors
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value is 128 or 256 ? value : 256)) ResetPresetToCustom();
        }
    } = 256;
    public List<int> AvailableGifMaxColors { get; } = [128, 256];
    public int GifMaxColorsIndex
    {
        get => GifMaxColors == 128 ? 0 : 1;
        set => GifMaxColors = value == 0 ? 128 : 256;
    }
    public List<string> GifDitherLabels { get; } = ["None", "Bayer", "Floyd-Steinberg", "Sierra2_4a"];
    public string? SelectedGifDither
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(GifDitherIndex));
                ResetPresetToCustom();
            }
        }
    } = "Bayer";

    public int GifDitherIndex
    {
        get => Math.Max(GifDitherLabels.IndexOf(SelectedGifDither ?? "Bayer"), 0);
        set
        {
            if (value >= 0 && value < GifDitherLabels.Count)
                SelectedGifDither = GifDitherLabels[value];
        }
    }
    public int GifLoop
    {
        get => field;
        set
        {
            if (SetProperty(ref field, Math.Clamp(value, 0, 100))) ResetPresetToCustom();
        }
    } = 0;
    public List<string> GifStatsLabels { get; } = ["diff", "single"];
    public string? SelectedGifStats
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(GifStatsIndex));
                ResetPresetToCustom();
            }
        }
    } = "diff";

    public int GifStatsIndex
    {
        get => Math.Max(GifStatsLabels.IndexOf(SelectedGifStats ?? "diff"), 0);
        set
        {
            if (value >= 0 && value < GifStatsLabels.Count)
                SelectedGifStats = GifStatsLabels[value];
        }
    }

    public bool IsBusy
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                InvalidateAllCommands();
                OnPropertyChanged(nameof(ShowPauseButton));
                if (Dispatcher.UIThread.CheckAccess()) RefreshEditingAvailability();
                else Dispatcher.UIThread.Post(RefreshEditingAvailability);
            }
        }
    }

    private void InvalidateAllCommands()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            DoInvalidateAll();
        }
        else
        {
            Dispatcher.UIThread.Post(DoInvalidateAll);
        }
        void DoInvalidateAll()
        {
            AddFilesCommand.NotifyCanExecuteChanged();
            AddFolderCommand.NotifyCanExecuteChanged();
            ClearListCommand.NotifyCanExecuteChanged();
            PickOutputFolderCommand.NotifyCanExecuteChanged();
            OpenOutputFolderCommand.NotifyCanExecuteChanged();
            StartTranscodeCommand.NotifyCanExecuteChanged();
            TogglePauseCommand.NotifyCanExecuteChanged();
            StopTranscodeCommand.NotifyCanExecuteChanged();
        }
    }

    private void InvalidateCanOpenOutputFolder()
    {
        if (Dispatcher.UIThread.CheckAccess()) OpenOutputFolderCommand.NotifyCanExecuteChanged();
        else Dispatcher.UIThread.Post(() => OpenOutputFolderCommand.NotifyCanExecuteChanged());
    }

    private void InvalidateStartTranscode()
    {
        if (Dispatcher.UIThread.CheckAccess()) StartTranscodeCommand.NotifyCanExecuteChanged();
        else Dispatcher.UIThread.Post(() => StartTranscodeCommand.NotifyCanExecuteChanged());
    }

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

    public IReadOnlyList<MediaOption> HandbrakePresetOptions { get; }
    public IReadOnlyList<MediaOption> PresetOptions { get; }
    public IReadOnlyList<MediaOption> HardwareBackendOptions { get; }
    public IReadOnlyList<MediaOption> RateControlOptions { get; }
    public IReadOnlyList<MediaOption> ScaleModeOptions { get; }
    public IReadOnlyList<MediaOption> FpsModeOptions { get; }
    public IReadOnlyList<MediaOption> DeinterlaceOptions { get; }
    public IReadOnlyList<MediaOption> DenoiseOptions { get; }
    public IReadOnlyList<MediaOption> GifDitherOptions { get; }
    public IReadOnlyList<MediaOption> GifStatsOptions { get; }
    public ObservableCollection<MediaOption> AudioCodecOptions { get; } = [];
    public ObservableCollection<MediaOption> VideoCodecOptions { get; } = [];
    private bool _refreshingCodecs;

    public VideoTranscodeViewModel(
        IVideoTranscodeService videoService,
        IFfmpegService ffmpegService,
        IFileDialogService fileDialogService,
        INotificationService notificationService,
        IViewStateService viewStateService,
        AppPreferences preferences,
        ILogger<VideoTranscodeViewModel>? logger = null,
        IVideoSuperResolutionService? videoSrService = null,
        IVideoInterpolationService? interpolationService = null)
    {
        _videoService = videoService;
        _ffmpegService = ffmpegService;
        _fileDialogService = fileDialogService;
        _notificationService = notificationService;
        _viewStateService = viewStateService;
        _preferences = preferences;
        _videoSrService = videoSrService;
        _interpolationService = interpolationService;
        if (interpolationService != null)
        {
            interpolationService.DownloadProgressChanged += OnInterpolationDownload;
            interpolationService.DeviceChanged += OnInterpolationDevice;
        }
        if (videoSrService != null)
        {
            videoSrService.DownloadProgressChanged += OnSrDownloadChanged;
            videoSrService.DeviceChanged += OnSrDeviceChanged;
        }
        _loggerField = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<VideoTranscodeViewModel>.Instance;
        _probes = new((item, ct) => _videoService.ProbeAsync(item.FilePath, ct),
            item => !IsStopping && ReferenceEquals(item.Owner, this), PublishProbe, _loggerField, _activity);
        HandbrakePresetOptions = MediaOption.Video(HandbrakePresetLabels);
        PresetOptions = MediaOption.Speeds(PresetLabels);
        HardwareBackendOptions = MediaOption.Video(HardwareBackendLabels);
        RateControlOptions = MediaOption.Video(RateControlLabels);
        ScaleModeOptions = MediaOption.Video(ScaleModeLabels);
        FpsModeOptions = MediaOption.Video(FpsModeLabels);
        DeinterlaceOptions = MediaOption.Video(DeinterlaceLabels);
        DenoiseOptions = MediaOption.Video(DenoiseLabels);
        GifDitherOptions = MediaOption.Video(GifDitherLabels);
        GifStatsOptions = MediaOption.Video(GifStatsLabels);
        RefreshCodecChoices();
        _viewStateService.Register(this);
        FileItems.CollectionChanged += OnFileItemsChanged;
        _ffmpegService.AvailabilityChanged += OnFfmpegAvailabilityChanged;
        if (!_ffmpegService.IsAvailable) _ = ValidateFfmpegAsync();
        I18nManager.Instance.CultureChanged += OnCultureChanged;
        UpdateStatusText();
        _ = CheckHardwareInterpolationAsync();
    }

    private async Task ValidateFfmpegAsync()
    {
        using var work = _activity.Begin();
        try { await _ffmpegService.ValidateAsync(); }
        catch (Exception ex) { _loggerField.LogWarning(ex, "FFmpeg 初始化失败"); }
    }

    private void OnFfmpegAvailabilityChanged(object? sender, bool available)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (IsStopping) return;
            if (available) _probes.Start();
            OnPropertyChanged(nameof(IsFfmpegAvailable));
            OnPropertyChanged(nameof(FfmpegStatusText));
            OnPropertyChanged(nameof(ShowFfmpegMissing));
            InvalidateStartTranscode();
        });
    }

    private void OnCultureChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (IsStopping) return;
            UpdateStatusText();
            OnPropertyChanged(nameof(FfmpegStatusText));
            OnPropertyChanged(nameof(PauseResumeLabel));
            RefreshBatchProgressText();
            OnPropertyChanged(nameof(PreviewModeText));
            OnPropertyChanged(nameof(PreviewStatusText));
            OnPropertyChanged(nameof(PreviewFileName));
            foreach (var option in VideoSrModelLabels) option.Refresh();
            foreach (var option in VideoSrBackendLabels) option.Refresh();
            foreach (var option in HdrOutputOptions) option.Refresh();
            foreach (var option in InterpolationModes.Concat(InterpolationRates)) option.Refresh();
            foreach (var option in InterpolationModels.Concat(InterpolationOrders)) option.Refresh();
            RefreshInterpolationState();
            OnPropertyChanged(nameof(HdrOutputIndex));
            RefreshSrState();
            foreach (var option in HandbrakePresetOptions) option.Refresh();
            foreach (var option in PresetOptions) option.Refresh();
            foreach (var option in HardwareBackendOptions) option.Refresh();
            foreach (var option in RateControlOptions) option.Refresh();
            foreach (var option in ScaleModeOptions) option.Refresh();
            foreach (var option in FpsModeOptions) option.Refresh();
            foreach (var option in DeinterlaceOptions) option.Refresh();
            foreach (var option in DenoiseOptions) option.Refresh();
            foreach (var option in GifDitherOptions) option.Refresh();
            foreach (var option in GifStatsOptions) option.Refresh();
            foreach (var option in AudioCodecOptions) option.Refresh();
            foreach (var option in VideoCodecOptions) option.Refresh();
            foreach (var item in FileItems) item.RefreshLocalization();
        });
    }

    private void ApplyHandbrakePreset(VideoPreset preset)
    {
        _isApplyingPreset = true;
        try
        {
            bool isHw = SelectedHardwareBackend != "Software (CPU)";
            InterpolationModeIndex = 0;
            if (preset != VideoPreset.Gif480p)
            {
                SelectedFpsMode = "Peak (max)";
                FpsValue = 30;
            }
            void ApplyFast(int w, int h, string codecLabel)
            {
                // HW presets default to HEVC (265) as requested
                string effectiveCodec = isHw && codecLabel == "H.264 (x264)" ? "H.265 (x265)" : codecLabel;
                SelectedContainer = "MP4";
                SetCodecByLabel(effectiveCodec);
                SelectedRateControl = "CRF / Quality"; CrfValue = 22; SelectedPreset = "Fast";
                SelectedScaleMode = "Fit Within"; ScaleWidth = w; ScaleHeight = h; KeepAspect = true;
                SelectedDeinterlace = "None"; SelectedDenoise = "None";
                SetAudioCodecByLabel("AAC"); AudioBitrateKbps = 128; AudioGainDb = 0;
            }
            void ApplyHQ(int w, int h, string codecLabel)
            {
                string effectiveCodec = isHw && codecLabel == "H.264 (x264)" ? "H.265 (x265)" : codecLabel;
                SelectedContainer = "MP4";
                SetCodecByLabel(effectiveCodec);
                SelectedRateControl = "CRF / Quality"; CrfValue = 20; SelectedPreset = "Slow";
                SelectedScaleMode = "Fit Within"; ScaleWidth = w; ScaleHeight = h; KeepAspect = true;
                SelectedDeinterlace = "Yadif"; SelectedDenoise = "None";
                // GIF 容器强制无音轨，切回 MP4 预设时必须恢复声音。
                SetAudioCodecByLabel("AAC");
                AudioBitrateKbps = 192;
                AudioGainDb = 0;
            }

            switch (preset)
            {
                case VideoPreset.Fast1080p30: ApplyFast(1920, 1080, "H.264 (x264)"); break;
                case VideoPreset.HQ1080p30: ApplyHQ(1920, 1080, "H.264 (x264)"); break;
                case VideoPreset.Fast720p30: ApplyFast(1280, 720, "H.264 (x264)"); break;
                case VideoPreset.HQ720p30: ApplyHQ(1280, 720, "H.264 (x264)"); break;
                case VideoPreset.Fast480p30: ApplyFast(720, 480, "H.264 (x264)"); break;
                case VideoPreset.Fast1440p30: ApplyFast(2560, 1440, "H.264 (x264)"); break;
                case VideoPreset.HQ1440p30: ApplyHQ(2560, 1440, "H.264 (x264)"); break;
                case VideoPreset.Fast2160p30: ApplyFast(3840, 2160, "H.264 (x264)"); break;
                case VideoPreset.HQ2160p30: ApplyHQ(3840, 2160, "H.264 (x264)"); break;
                case VideoPreset.Fast1080p30X265: ApplyFast(1920, 1080, "H.265 (x265)"); break;
                case VideoPreset.HQ1080p30X265: ApplyHQ(1920, 1080, "H.265 (x265)"); break;
                case VideoPreset.Fast720p30X265: ApplyFast(1280, 720, "H.265 (x265)"); break;
                case VideoPreset.HQ720p30X265: ApplyHQ(1280, 720, "H.265 (x265)"); break;
                case VideoPreset.Fast480p30X265: ApplyFast(720, 480, "H.265 (x265)"); break;
                case VideoPreset.Fast1440p30X265: ApplyFast(2560, 1440, "H.265 (x265)"); break;
                case VideoPreset.HQ1440p30X265: ApplyHQ(2560, 1440, "H.265 (x265)"); break;
                case VideoPreset.Fast2160p30X265: ApplyFast(3840, 2160, "H.265 (x265)"); break;
                case VideoPreset.HQ2160p30X265: ApplyHQ(3840, 2160, "H.265 (x265)"); break;
                case VideoPreset.Gif480p:
                    SelectedContainer = "GIF";
                    SelectedScaleMode = "None";
                    GifWidth = 480; GifFps = 15; GifMaxColors = 256; SelectedGifDither = "Bayer"; GifLoop = 0;
                    break;
            }
            OnPropertyChanged(nameof(IsGifMode));
            OnPropertyChanged(nameof(ShowTwoPass));
        }
        finally
        {
            _isApplyingPreset = false;
        }
    }

    private void SetCodecByLabel(string label)
    {
        var list = FilteredVideoCodecs;
        if (list.Contains(label)) SelectedVideoCodec = list[list.IndexOf(label)];
        else if (list.Count > 0) SelectedVideoCodec = list[0];
    }

    private void SetAudioCodecByLabel(string label)
    {
        var list = FilteredAudioCodecs;
        if (list.Contains(label)) SelectedAudioCodec = list[list.IndexOf(label)];
        else if (list.Count > 0) SelectedAudioCodec = list[0];
    }

    object IViewState.CaptureState() => new VideoTranscodeViewState
    {
        HdrOutputIndex = HdrOutputIndex,
        InterpolationModeIndex = InterpolationModeIndex,
        InterpolationModelIndex = InterpolationModelIndex,
        InterpolationOrderIndex = InterpolationOrderIndex,
        InterpolationRateIndex = InterpolationRateIndex,
        InterpolationRateVersion = 1,
        InterpolationBackendIndex = InterpolationBackendIndex,
        InterpolationAllowCpuFallback = InterpolationAllowCpuFallback,
        InterpolationSceneDetection = InterpolationSceneDetection,
        OutputFolder = OutputFolder,
        ContainerIndex = ContainerIndex,
        VideoCodecIndex = VideoCodecIndex,
        AudioCodecIndex = AudioCodecIndex,
        SelectedVideoCodec = SelectedVideoCodec,
        SelectedAudioCodec = SelectedAudioCodec,
        SelectedContainer = SelectedContainer,
        SelectedHardwareBackend = SelectedHardwareBackend,
        SelectedRateControl = SelectedRateControl,
        SelectedPreset = SelectedPreset,
        SelectedHandbrakePreset = SelectedHandbrakePreset,
        SelectedScaleMode = SelectedScaleMode,
        SelectedFpsMode = SelectedFpsMode,
        SelectedDeinterlace = SelectedDeinterlace,
        SelectedDenoise = SelectedDenoise,
        SelectedGifDither = SelectedGifDither,
        SelectedGifStats = SelectedGifStats,
        RateControlIndex = RateControlIndex,
        Crf = CrfValue,
        VideoBitrateKbps = VideoBitrateKbps,
        TwoPassEnabled = IsTwoPassEnabled,
        HardwareBackend = HardwareBackendIndex,
        AudioBitrateKbps = AudioBitrateKbps,
        PresetIndex = PresetIndex,
        ScaleModeIndex = ScaleModeIndex,
        ScaleWidth = ScaleWidth,
        ScaleHeight = ScaleHeight,
        KeepAspect = KeepAspect,
        CropEnabled = CropEnabled,
        CropTop = CropTop,
        CropBottom = CropBottom,
        CropLeft = CropLeft,
        CropRight = CropRight,
        FpsModeIndex = FpsModeIndex,
        FpsValue = FpsValue,
        DeinterlaceIndex = DeinterlaceIndex,
        DenoiseIndex = DenoiseIndex,
        GifDitherIndex = GifDitherIndex,
        GifMaxColors = GifMaxColors,
        GifFps = GifFps,
        GifWidth = GifWidth,
        GifLoop = GifLoop,
        GifStatsMode = SelectedGifStats ?? (GifStatsIndex == 0 ? "diff" : "single"),
        AudioGainDb = AudioGainDb,
        SelectedPresetIndex = HandbrakePresetIndex,
        IncludeAllInFolderScan = IncludeAllInFolderScan,
        IsConcatMode = IsConcatMode,
        IsVideoSrEnabled = IsVideoSrEnabled,
        VideoSrModelIndex = VideoSrModelIndex,
        VideoSrScaleIndex = VideoSrScaleIndex,
        VideoSrBackendIndex = VideoSrBackendIndex,
        VideoSrCatalogVersion = 1,
        VideoSrUseFp16 = VideoSrUseFp16
    };

    void IViewState.RestoreState(object state)
    {
        if (state is VideoTranscodeViewState s)
        {
            _suppressPresetReset = true;
            try
            {
                HdrOutputIndex = s.HdrOutputIndex;
                InterpolationModeIndex = s.InterpolationModeIndex;
                InterpolationModelIndex = s.InterpolationModelIndex;
                InterpolationOrderIndex = s.InterpolationOrderIndex;
                InterpolationRateIndex = s.InterpolationRateVersion == 0 && s.InterpolationRateIndex == 2 ? 0 : s.InterpolationRateIndex;
                InterpolationBackendIndex = s.InterpolationBackendIndex;
                InterpolationAllowCpuFallback = s.InterpolationAllowCpuFallback;
                InterpolationSceneDetection = s.InterpolationSceneDetection;
                OutputFolder = s.OutputFolder;
                IsVideoSrEnabled = s.IsVideoSrEnabled;
                VideoSrModelIndex = s.VideoSrCatalogVersion == 1 ? s.VideoSrModelIndex : 0;
                VideoSrScaleIndex = s.VideoSrScaleIndex;
                VideoSrBackendIndex = s.VideoSrCatalogVersion == 1 ? s.VideoSrBackendIndex : 0;
                VideoSrUseFp16 = s.VideoSrCatalogVersion == 1 ? s.VideoSrUseFp16 : true;
                // 容器：优先 SelectedItem，有交集保留，无则首项，兼容旧索引；WebM 已移除，旧状态回落至 MP4
                if (!string.IsNullOrEmpty(s.SelectedContainer))
                {
                    string normalized = s.SelectedContainer == "WebM" ? "MP4" : s.SelectedContainer;
                    if (AvailableContainers.Contains(normalized))
                        SelectedContainer = normalized;
                    else if (AvailableContainers.Count > 0)
                        SelectedContainer = AvailableContainers[0];
                    else
                        ContainerIndex = Math.Clamp(s.ContainerIndex, 0, AvailableContainers.Count - 1);
                }
                else
                {
                    int idx = s.ContainerIndex == 5 ? 0 : s.ContainerIndex; // 5 曾为 WebM，回落 MP4
                    ContainerIndex = Math.Clamp(idx, 0, AvailableContainers.Count - 1);
                }

                // 视音频编解码：基于已确定的容器过滤后，有交集保留 else 首项，归一化
                var vListForRestore = FilterVideoCodecsForContainer(MapContainerLabelToEnum(SelectedContainer));
                var aListForRestore = FilterAudioCodecsForContainer(MapContainerLabelToEnum(SelectedContainer));
                if (!string.IsNullOrEmpty(s.SelectedVideoCodec) && vListForRestore.Contains(s.SelectedVideoCodec))
                    SelectedVideoCodec = vListForRestore[vListForRestore.IndexOf(s.SelectedVideoCodec)];
                else if (!string.IsNullOrEmpty(s.SelectedVideoCodec) && vListForRestore.Count > 0)
                    SelectedVideoCodec = vListForRestore[0];
                else if (!string.IsNullOrEmpty(s.SelectedVideoCodec))
                    SelectedVideoCodec = s.SelectedVideoCodec;
                else
                {
                    int vIdx = Math.Clamp(s.VideoCodecIndex, 0, Math.Max(vListForRestore.Count - 1, 0));
                    SelectedVideoCodec = vListForRestore.Count > 0 ? vListForRestore[vIdx] : "H.264 (x264)";
                }

                if (!string.IsNullOrEmpty(s.SelectedAudioCodec) && aListForRestore.Contains(s.SelectedAudioCodec))
                    SelectedAudioCodec = aListForRestore[aListForRestore.IndexOf(s.SelectedAudioCodec)];
                else if (!string.IsNullOrEmpty(s.SelectedAudioCodec) && aListForRestore.Count > 0)
                    SelectedAudioCodec = aListForRestore[0];
                else if (!string.IsNullOrEmpty(s.SelectedAudioCodec))
                    SelectedAudioCodec = s.SelectedAudioCodec;
                else
                {
                    int aIdx = Math.Clamp(s.AudioCodecIndex, 0, Math.Max(aListForRestore.Count - 1, 0));
                    SelectedAudioCodec = aListForRestore.Count > 0 ? aListForRestore[aIdx] : "AAC";
                }
                // 再次校验，确保还原后不出现空选
                EnsureCodecSelectionValid();

                // 硬件后端
                if (!string.IsNullOrEmpty(s.SelectedHardwareBackend) && HardwareBackendLabels.Contains(s.SelectedHardwareBackend))
                    SelectedHardwareBackend = s.SelectedHardwareBackend;
                else if (!string.IsNullOrEmpty(s.SelectedHardwareBackend))
                    SelectedHardwareBackend = HardwareBackendLabels[0];
                else
                    HardwareBackendIndex = Math.Clamp(s.HardwareBackend, 0, HardwareBackendLabels.Count - 1);

                // 速率控制
                if (!string.IsNullOrEmpty(s.SelectedRateControl) && RateControlLabels.Contains(s.SelectedRateControl))
                    SelectedRateControl = s.SelectedRateControl;
                else if (!string.IsNullOrEmpty(s.SelectedRateControl))
                    SelectedRateControl = RateControlLabels[0];
                else
                    RateControlIndex = s.RateControlIndex is 0 or 1 ? s.RateControlIndex : 0;

                CrfValue = Math.Clamp(s.Crf, 0, 51);
                VideoBitrateKbps = s.VideoBitrateKbps;
                IsTwoPassEnabled = s.TwoPassEnabled;
                AudioBitrateKbps = s.AudioBitrateKbps;
                AudioGainDb = Math.Clamp(s.AudioGainDb, -30.0, 30.0);

                // 预设
                if (!string.IsNullOrEmpty(s.SelectedPreset) && PresetLabels.Contains(s.SelectedPreset))
                    SelectedPreset = s.SelectedPreset;
                else if (!string.IsNullOrEmpty(s.SelectedPreset))
                    SelectedPreset = PresetLabels[0];
                else
                    PresetIndex = Math.Clamp(s.PresetIndex, 0, PresetLabels.Count - 1);

                // 滤镜
                if (!string.IsNullOrEmpty(s.SelectedScaleMode) && ScaleModeLabels.Contains(s.SelectedScaleMode))
                    SelectedScaleMode = s.SelectedScaleMode;
                else if (!string.IsNullOrEmpty(s.SelectedScaleMode))
                    SelectedScaleMode = ScaleModeLabels[0];
                else
                    ScaleModeIndex = Math.Clamp(s.ScaleModeIndex, 0, ScaleModeLabels.Count - 1);

                ScaleWidth = s.ScaleWidth;
                ScaleHeight = s.ScaleHeight;
                KeepAspect = s.KeepAspect;
                CropEnabled = s.CropEnabled;
                CropTop = s.CropTop; CropBottom = s.CropBottom; CropLeft = s.CropLeft; CropRight = s.CropRight;

                if (!string.IsNullOrEmpty(s.SelectedFpsMode) && FpsModeLabels.Contains(s.SelectedFpsMode))
                    SelectedFpsMode = s.SelectedFpsMode;
                else if (!string.IsNullOrEmpty(s.SelectedFpsMode))
                    SelectedFpsMode = FpsModeLabels[0];
                else
                    FpsModeIndex = Math.Clamp(s.FpsModeIndex, 0, FpsModeLabels.Count - 1);

                FpsValue = s.FpsValue;

                if (!string.IsNullOrEmpty(s.SelectedDeinterlace) && DeinterlaceLabels.Contains(s.SelectedDeinterlace))
                    SelectedDeinterlace = s.SelectedDeinterlace;
                else if (!string.IsNullOrEmpty(s.SelectedDeinterlace))
                    SelectedDeinterlace = DeinterlaceLabels[0];
                else
                    DeinterlaceIndex = Math.Clamp(s.DeinterlaceIndex, 0, DeinterlaceLabels.Count - 1);

                if (!string.IsNullOrEmpty(s.SelectedDenoise) && DenoiseLabels.Contains(s.SelectedDenoise))
                    SelectedDenoise = s.SelectedDenoise;
                else if (!string.IsNullOrEmpty(s.SelectedDenoise))
                    SelectedDenoise = DenoiseLabels[0];
                else
                    DenoiseIndex = Math.Clamp(s.DenoiseIndex, 0, DenoiseLabels.Count - 1);

                if (!string.IsNullOrEmpty(s.SelectedGifDither) && GifDitherLabels.Contains(s.SelectedGifDither))
                    SelectedGifDither = s.SelectedGifDither;
                else if (!string.IsNullOrEmpty(s.SelectedGifDither))
                    SelectedGifDither = GifDitherLabels[0];
                else
                    GifDitherIndex = Math.Clamp(s.GifDitherIndex, 0, GifDitherLabels.Count - 1);

                GifMaxColors = s.GifMaxColors == 128 ? 128 : 256;
                GifFps = s.GifFps;
                GifWidth = s.GifWidth;
                GifLoop = s.GifLoop;

                if (!string.IsNullOrEmpty(s.SelectedGifStats) && GifStatsLabels.Contains(s.SelectedGifStats))
                    SelectedGifStats = s.SelectedGifStats;
                else if (!string.IsNullOrEmpty(s.SelectedGifStats))
                    SelectedGifStats = GifStatsLabels[0];
                else
                    GifStatsIndex = s.GifStatsMode == "single" ? 1 : 0;

                // 输出预设
                if (!string.IsNullOrEmpty(s.SelectedHandbrakePreset) && HandbrakePresetLabels.Contains(s.SelectedHandbrakePreset))
                    SelectedHandbrakePreset = s.SelectedHandbrakePreset;
                else if (!string.IsNullOrEmpty(s.SelectedHandbrakePreset))
                    SelectedHandbrakePreset = HandbrakePresetLabels[0];
                else
                    HandbrakePresetIndex = Math.Clamp(s.SelectedPresetIndex, 0, HandbrakePresetLabels.Count - 1);
                // 旧版 p30 可能保存为同源帧率或无音轨。保留用户的真实设置，避免错误标注为新预设。
                if (HandbrakePresetIndex != (int)VideoPreset.Custom && HandbrakePresetIndex != (int)VideoPreset.Gif480p
                    && (SelectedFpsMode != "Peak (max)" || FpsValue != 30 || SelectedAudioCodec != "AAC" || IsInterpolationEnabled))
                    HandbrakePresetIndex = (int)VideoPreset.Custom;
                IncludeAllInFolderScan = s.IncludeAllInFolderScan;
                IsConcatMode = s.IsConcatMode;
            }
            finally
            {
                _suppressPresetReset = false;
            }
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
    private void StopTranscode()
    {
        if (!CanStop()) return;
        _batch!.Cancel();
        IsPaused = false;
        RefreshBatchProgressText();
        TogglePauseCommand.NotifyCanExecuteChanged();
        StopTranscodeCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanModify))]
    private async Task AddFiles()
    {
        if (!CanModify()) return;
        IReadOnlyList<FilePickerFileType> filters =
        [
            new(LocalizationRegistry.Get("VideoTranscode.Picker_VideoFile"))
            {
                Patterns = VideoExtensions.Select(e => "*" + e).ToArray()
            },
            new(LocalizationRegistry.Get("VideoTranscode.Picker_AllFiles")) { Patterns = ["*.*"] }
        ];
        var paths = await _fileDialogService.PickOpenFilesAsync(LocalizationRegistry.Get("VideoTranscode.Picker_SelectVideo"), filters);
        if (paths != null) await AddPathsAsync(paths);
    }

    [RelayCommand(CanExecute = nameof(CanModify))]
    private async Task AddFolder()
    {
        if (!CanModify()) return;
        string? folder = await _fileDialogService.PickFolderAsync(LocalizationRegistry.Get("VideoTranscode.Picker_SelectVideoFolder"));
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

    void IVideoFileItemOwner.Remove(VideoFileItem item)
    {
        if (!CanModify()) return;
        item.Owner = null;
        _probes.Remove(item);
        FileItems.Remove(item);
        if (ReferenceEquals(SelectedFileItem, item)) SelectedFileItem = FileItems.FirstOrDefault();
        UpdateStatusText();
    }

    void IVideoFileItemOwner.MoveUp(VideoFileItem item)
    {
        if (!CanModify()) return;
        int index = FileItems.IndexOf(item);
        if (index > 0) FileItems.Move(index, index - 1);
    }

    void IVideoFileItemOwner.MoveDown(VideoFileItem item)
    {
        if (!CanModify()) return;
        int index = FileItems.IndexOf(item);
        if (index >= 0 && index < FileItems.Count - 1) FileItems.Move(index, index + 1);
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
            var added = await batch.ScanAsync(paths, FileItems, path => includeAll || IsVideoFile(path),
                (path, root) => new VideoFileItem(path, root) { Owner = this });
            if (batch.Cancelled || added.Count == 0) return;
            FileItems.AddRange(added);
            _probes.Add(added);
            if (_ffmpegService.IsAvailable) _probes.Start();
        }
        catch (OperationCanceledException) when (batch.Cancelled) { }
        catch (Exception ex)
        {
            _loggerField.LogWarning(ex, "媒体文件扫描失败");
            if (!IsStopping) _notificationService.ShowError(LocalizationRegistry.Get("Common.Msg_ScanFailed", ex.Message));
        }
        finally
        {
            _batch = null;
            IsBusy = false;
            UpdateStatusText();
        }
    }

    private void PublishProbe(VideoFileItem item, VideoProbeInfo? info)
    {
        item.ProbeInfo = info;
        if (info != null || _probeFailureNotified) return;
        _probeFailureNotified = true;
        _notificationService.ShowWarn(LocalizationRegistry.Get("VideoTranscode.Msg_FileProbeFailed", item.FileName));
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

    [RelayCommand(CanExecute = nameof(CanStartTranscode))]
    private async Task StartTranscode()
    {
        if (!CanStartTranscode()) return;
        var options = BuildOptions();
        bool concat = IsConcatMode;
        var items = FileItems.ToArray();
        string? folder = OutputFolder;
        using var work = _activity.Begin();
        using var batch = _batch = new MediaBatch();
        IsPaused = false;
        IsBusy = true;
        TotalCount = items.Length;
        _concatSegment = 0;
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
                item.UpdateEncodingStatistics(null);
            }
            if (concat)
            {
                await RunConcatTranscodeAsync(batch, items, options, folder);
                return;
            }

            // AI 会话共享显存预算；常规软件编码器内部已有多线程。
            int parallelism = options.SuperResolutionEnabled || options.InterpolationMode != VideoInterpolationMode.None
                ? 1 : Math.Clamp(Environment.ProcessorCount / 4, 1, 4);
            var active = new HashSet<VideoFileItem>();
            async Task TranscodeItemAsync(VideoFileItem item, string target, IProgress<double> progress, CancellationToken ct)
            {
                active.Add(item);
                if (SelectedFileItem?.Status != FileStatus.Converting) SelectedFileItem = item;
                var itemOptions = options.WithTrim(item.TrimStartSeconds, item.TrimEndSeconds);
                using var statistics = new EncodingStatisticsReporter(item);
                try
                {
                    await _videoService.TranscodeAsync(item.FilePath, target, itemOptions, progress, ct,
                        CreateProgressPreview(item), statistics);
                    statistics.PublishLatest();
                }
                finally
                {
                    active.Remove(item);
                    if (!IsStopping && ReferenceEquals(SelectedFileItem, item) && active.Count > 0)
                        SelectedFileItem = active.First();
                }
            }

            await batch.RunAsync(items, folder, ContainerExtension(options.Container), parallelism,
                TranscodeItemAsync, OnFileFinished, _loggerField);
            if (IsStopping) return;
            if (batch.Cancelled) NotifyStopped();
            else if (FailedCount == 0)
                _notificationService.ShowSuccess(LocalizationRegistry.Get("VideoTranscode.Msg_AllDone", TotalCount));
            else
                _notificationService.ShowWarn(LocalizationRegistry.Get("VideoTranscode.Msg_PartialFail", FailedCount, TotalCount));
        }
        catch (OperationCanceledException) when (batch.Cancelled)
        {
            NotifyStopped();
        }
        catch (Exception ex)
        {
            _loggerField.LogError(ex, "批量音视频处理失败，输出目录 {Directory}", folder);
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

    private void OnFileFinished(VideoFileItem item)
    {
        if (item.Status == FileStatus.Completed) CompletedCount++;
        else if (item.Status == FileStatus.Failed) FailedCount++;
        ConversionProgress = (double)(CompletedCount + FailedCount) / TotalCount;
        RefreshBatchProgressText();
    }

    private int _concatSegment;

    private async Task RunConcatTranscodeAsync(MediaBatch batch, VideoFileItem[] items,
        VideoTranscodeOptions options, string? folder)
    {
        _concatSegment = 0;
        var segments = items.Select(item => new VideoConcatSegment(item.FilePath, item.LoopCount,
            item.TrimStartSeconds, item.TrimEndSeconds)).ToArray();
        using var progress = new ConcatProgress(this, items, batch);
        try
        {
            string outputPath = await batch.PlanConcatAsync(items[0], folder, ContainerExtension(options.Container));
            batch.Token.ThrowIfCancellationRequested();
            await _videoService.ConcatTranscodeAsync(segments, outputPath, options, progress, batch.Token, progress, progress);
        }
        catch (OperationCanceledException) when (batch.Cancelled)
        {
            foreach (var item in items)
            {
                item.Status = FileStatus.Pending;
                item.Progress = 0;
                item.UpdateEncodingStatistics(null);
            }
            ConversionProgress = 0;
            NotifyStopped();
            return;
        }
        catch (Exception ex)
        {
            // 拼接只有一个最终文件。即使前面的段已编码，也不能把它们算成已提交成品。
            string message = MediaBatch.ErrorText(ex);
            foreach (var item in items)
            {
                item.ErrorMessage = message;
                item.Status = FileStatus.Failed;
                item.Progress = 0;
            }
            FailedCount = items.Length;
            ConversionProgress = 0;
            _loggerField.LogError(ex, "视频拼接失败，输出目录 {Directory}", folder);
            if (!IsStopping)
                _notificationService.ShowError(LocalizationRegistry.Get("VideoTranscode.Msg_ConcatFailed", message));
            return;
        }

        foreach (var item in items)
        {
            item.Progress = 1;
            item.Status = FileStatus.Completed;
        }
        CompletedCount = items.Length;
        ConversionProgress = 1;
        if (!IsStopping)
            _notificationService.ShowSuccess(LocalizationRegistry.Get("VideoTranscode.Msg_ConcatDone", items.Length));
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
        if (IsConcatMode && IsBusy)
        {
            BatchProgressText = TotalCount > 0
                ? LocalizationRegistry.Get("VideoTranscode.Status_ConcatProgress", _concatSegment, TotalCount, ConversionProgress)
                : string.Empty;
            return;
        }
        BatchProgressText = TotalCount > 0
            ? LocalizationRegistry.Get("VideoTranscode.Status_BatchProgress", CompletedCount, TotalCount, ConversionProgress, FailedCount)
            : string.Empty;
        if (IsPaused) BatchProgressText = LocalizationRegistry.Get("VideoTranscode.Status_Paused", BatchProgressText);
    }

    private bool CanStartTranscode() => CanModify() && !IsSrInstalling && !IsInterpolationInstalling
        && (IsConcatMode || IsVideoCopyMode || (!(IsCheckingInterpolationHardware && _pendingHardwareModeIndex.HasValue)
            && InterpolationModes[InterpolationModeIndex].IsEnabled && InterpolationRates[InterpolationRateIndex].IsEnabled))
        && FileItems.Count > 0 && _ffmpegService.IsAvailable;

    private VideoTranscodeOptions BuildOptions()
    {
        var container = MapContainerLabelToEnum(SelectedContainer);
        var vCodec = MapVideoCodecByLabel(SelectedVideoCodec);
        var aCodec = MapAudioCodecByLabel(SelectedAudioCodec);

        // If Gif, force gif codec and no audio
        if (container == VideoContainer.Gif)
        {
            vCodec = VideoCodec.Gif;
            aCodec = AudioCodec.None;
        }
        // 流复制兜底：UI 已禁用互斥控件，这里保证 options 干净（保留用户参数值，仅构造时忽略）；
        // 服务端入口还有一层校验，防止绕过 UI 的调用漏带冲突项
        bool videoCopy = vCodec == VideoCodec.Copy;
        bool audioCopy = aCodec == AudioCodec.Copy;

        var options = new VideoTranscodeOptions
        {
            OverwriteOutput = false,
            HdrOutput = container == VideoContainer.Gif ? VideoHdrOutput.ForceSdr : (VideoHdrOutput)HdrOutputIndex,
            SuperResolutionEnabled = IsVideoSrEnabled,
            SuperResolutionModel = VideoModels[VideoSrModelIndex],
            SuperResolutionScale = VideoSrScaleIndex == 0 ? 2 : 4,
            SuperResolutionBackend = VideoBackends[VideoSrBackendIndex],
            SuperResolutionUseFp16 = VideoSrUseFp16,
            InterpolationMode = (VideoInterpolationMode)InterpolationModeIndex,
            InterpolationModel = (VideoInterpolationModel)InterpolationModelIndex,
            FrameProcessingOrder = (VideoFrameProcessingOrder)InterpolationOrderIndex,
            InterpolationMultiplier = InterpolationRateIndex switch { 0 => 2, 1 => 4, _ => 6 },
            InterpolationBackend = (VideoSrBackend)InterpolationBackendIndex,
            InterpolationAllowCpuFallback = InterpolationAllowCpuFallback,
            InterpolationSceneDetection = InterpolationSceneDetection,
            Container = container,
            VideoCodec = vCodec,
            AudioCodec = aCodec,
            RateControl = MapRateControlByLabel(SelectedRateControl),
            Crf = CrfValue,
            VideoBitrateKbps = VideoBitrateKbps,
            TwoPassEnabled = IsTwoPassEnabled && IsBitrateMode && !IsGifMode && MapHardwareBackendByLabel(SelectedHardwareBackend) == HardwareBackend.Software,
            HardwareBackend = MapHardwareBackendByLabel(SelectedHardwareBackend),
            AudioBitrateKbps = AudioBitrateKbps,
            Preset = MapPresetByLabel(SelectedPreset),
            ScaleMode = MapScaleModeByLabel(SelectedScaleMode),
            ScaleWidth = ScaleWidth,
            ScaleHeight = ScaleHeight,
            KeepAspect = KeepAspect,
            CropEnabled = CropEnabled,
            CropTop = CropTop,
            CropBottom = CropBottom,
            CropLeft = CropLeft,
            CropRight = CropRight,
            FpsMode = MapFpsModeByLabel(SelectedFpsMode),
            FpsValue = FpsValue,
            Deinterlace = MapDeinterlaceByLabel(SelectedDeinterlace),
            Denoise = MapDenoiseByLabel(SelectedDenoise),
            GifWidth = GifWidth,
            GifFps = GifFps,
            GifMaxColors = GifMaxColors,
            GifDither = MapGifDitherByLabel(SelectedGifDither),
            GifLoop = GifLoop,
            GifStatsMode = SelectedGifStats == "single" ? "single" : "diff",
            AudioGainDb = audioCopy ? 0 : AudioGainDb
        };
        if (IsConcatMode)
        {
            // 拼接管线是多段单编码会话，逐帧 AI 处理（超分/插帧）不可用；服务侧同样拒绝，此处保证选项干净
            options.SuperResolutionEnabled = false;
            options.InterpolationMode = VideoInterpolationMode.None;
        }
        if (videoCopy)
        {
            options.TwoPassEnabled = false;
            options.HardwareBackend = HardwareBackend.Software;
            options.HdrOutput = VideoHdrOutput.SameAsSource;
            options.SuperResolutionEnabled = false;
            options.InterpolationMode = VideoInterpolationMode.None;
            options.ScaleMode = ScaleMode.None;
            options.CropEnabled = false;
            options.FpsMode = FpsMode.SameAsSource;
            options.Deinterlace = DeinterlaceMode.None;
            options.Denoise = DenoiseMode.None;
        }
        return options;
    }

    private static RateControlMode MapRateControlByLabel(string? label) => label switch
    {
        "Bitrate" => RateControlMode.Bitrate,
        _ => RateControlMode.Crf
    };

    private static HardwareBackend MapHardwareBackendByLabel(string? label) => label switch
    {
        "NVIDIA NVENC" => HardwareBackend.Nvidia,
        "Intel QSV/VAAPI" => HardwareBackend.Intel,
        "AMD AMF/VAAPI" => HardwareBackend.Amd,
        _ => HardwareBackend.Software
    };

    private static PresetLevel MapPresetByLabel(string? label) => label switch
    {
        "Ultrafast" => PresetLevel.Ultrafast,
        "Superfast" => PresetLevel.Superfast,
        "Veryfast" => PresetLevel.Veryfast,
        "Faster" => PresetLevel.Faster,
        "Fast" => PresetLevel.Fast,
        "Medium" => PresetLevel.Medium,
        "Slow" => PresetLevel.Slow,
        "Slower" => PresetLevel.Slower,
        "Veryslow" => PresetLevel.Veryslow,
        "Placebo" => PresetLevel.Placebo,
        _ => PresetLevel.Medium
    };

    private static ScaleMode MapScaleModeByLabel(string? label) => label switch
    {
        "Fit Within" => ScaleMode.FitWithin,
        "Exact" => ScaleMode.Exact,
        "Fix Width" => ScaleMode.Width,
        "Fix Height" => ScaleMode.Height,
        _ => ScaleMode.None
    };

    private static FpsMode MapFpsModeByLabel(string? label) => label switch
    {
        "Fixed" => FpsMode.Fixed,
        "Peak (max)" => FpsMode.Peak,
        _ => FpsMode.SameAsSource
    };

    private static DeinterlaceMode MapDeinterlaceByLabel(string? label) => label switch
    {
        "Yadif" => DeinterlaceMode.Yadif,
        "Bwdif" => DeinterlaceMode.Bwdif,
        _ => DeinterlaceMode.None
    };

    private static DenoiseMode MapDenoiseByLabel(string? label) => label switch
    {
        "Light (hqdn3d)" => DenoiseMode.Hqdn3dLight,
        "Medium" => DenoiseMode.Hqdn3dMedium,
        "Strong" => DenoiseMode.Hqdn3dStrong,
        _ => DenoiseMode.None
    };

    private static GifDither MapGifDitherByLabel(string? label) => label switch
    {
        "Bayer" => GifDither.Bayer,
        "Floyd-Steinberg" => GifDither.FloydSteinberg,
        "Sierra2_4a" => GifDither.Sierpinski,
        _ => GifDither.None
    };

    private VideoCodec MapFilteredVideoCodec(VideoContainer container, int filteredIndex)
    {
        var labels = FilterVideoCodecsForContainer(container);
        if (filteredIndex < 0 || filteredIndex >= labels.Count) return VideoCodec.H264;
        string label = labels[filteredIndex];
        return label switch
        {
            "H.264 (x264)" => VideoCodec.H264,
            "H.265 (x265)" => VideoCodec.H265,
            "AV1 (aom)" => VideoCodec.Av1Aom,
            "AV1 (SVT)" => VideoCodec.Av1Svt,
            "VP8" => VideoCodec.Vp8,
            "VP9" => VideoCodec.Vp9,
            "MPEG-4" => VideoCodec.Mpeg4,
            "GIF" => VideoCodec.Gif,
            "Copy" => VideoCodec.Copy,
            _ => VideoCodec.H264
        };
    }

    private AudioCodec MapFilteredAudioCodec(VideoContainer container, int filteredIndex)
    {
        var labels = FilterAudioCodecsForContainer(container);
        if (filteredIndex < 0 || filteredIndex >= labels.Count) return AudioCodec.Aac;
        string label = labels[filteredIndex];
        return label switch
        {
            "AAC" => AudioCodec.Aac,
            "MP3" => AudioCodec.Mp3,
            "Opus" => AudioCodec.Opus,
            "Vorbis" => AudioCodec.Vorbis,
            "FLAC" => AudioCodec.Flac,
            "AC3" => AudioCodec.Ac3,
            "None" => AudioCodec.None,
            "Copy" => AudioCodec.Copy,
            _ => AudioCodec.Aac
        };
    }

    private static VideoCodec MapVideoCodecByLabel(string? label) => label switch
    {
        "H.264 (x264)" => VideoCodec.H264,
        "H.265 (x265)" => VideoCodec.H265,
        "AV1 (aom)" => VideoCodec.Av1Aom,
        "AV1 (SVT)" => VideoCodec.Av1Svt,
        "VP8" => VideoCodec.Vp8,
        "VP9" => VideoCodec.Vp9,
        "MPEG-4" => VideoCodec.Mpeg4,
        "GIF" => VideoCodec.Gif,
        "Copy" => VideoCodec.Copy,
        _ => VideoCodec.H264
    };

    private static AudioCodec MapAudioCodecByLabel(string? label) => label switch
    {
        "AAC" => AudioCodec.Aac,
        "MP3" => AudioCodec.Mp3,
        "Opus" => AudioCodec.Opus,
        "Vorbis" => AudioCodec.Vorbis,
        "FLAC" => AudioCodec.Flac,
        "AC3" => AudioCodec.Ac3,
        "None" => AudioCodec.None,
        "Copy" => AudioCodec.Copy,
        _ => AudioCodec.Aac
    };

    private static string MapVideoCodecName(VideoCodec c, HardwareBackend hw = HardwareBackend.Software)
        => c == VideoCodec.Copy ? "copy"
        : VideoTranscodeService.MapVideoEncoderName(new VideoTranscodeOptions { VideoCodec = c, HardwareBackend = hw });

    private static string ContainerExtension(VideoContainer container) => container switch
    {
        VideoContainer.Mkv => ".mkv",
        VideoContainer.Mov => ".mov",
        VideoContainer.Avi => ".avi",
        VideoContainer.Gif => ".gif",
        _ => ".mp4"
    };

    public bool IsQueueEmpty => FileItems.Count == 0;

    private void UpdateStatusText()
    {
        StatusText = FileItems.Count == 0
            ? LocalizationRegistry.Get("VideoTranscode.Status_Files")
            : LocalizationRegistry.Get("VideoTranscode.Status_FileShort", FileItems.Count);
        OnPropertyChanged(nameof(IsQueueEmpty));
    }

    private readonly ILogger<VideoTranscodeViewModel> _loggerField;

    void IViewLifecycle.OnNavigatedTo()
    {
        if (!IsStopping) _probes.Resume(_ffmpegService.IsAvailable);
    }

    void IViewLifecycle.OnNavigatedFrom()
    {
        // 页面由导航项保留，离开时停止非必要的探测，用户启动的转码继续运行。
        _probes.Suspend();
        UiOperationTracker.Cancel(_previewCts);
    }

    public Task StopAsync()
    {
        if (IsStopping) return _activity.Stop();
        Task drained = _activity.Stop();
        _batch?.Cancel();
        _probes.Clear();
        UiOperationTracker.Cancel(_previewCts);
        UiOperationTracker.Cancel(_srInstallCts);
        UiOperationTracker.Cancel(_interpolationInstallCts);
        InvalidateAllCommands();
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
        if (_interpolationService != null)
        {
            _interpolationService.DownloadProgressChanged -= OnInterpolationDownload;
            _interpolationService.DeviceChanged -= OnInterpolationDevice;
        }
        Interlocked.Exchange(ref _progressPreviewTarget, null)?.Buffer.Dispose();
        FileItems.CollectionChanged -= OnFileItemsChanged;
        if (SelectedFileItem != null) SelectedFileItem.PropertyChanged -= OnSelectedItemChanged;
        ReplacePreview(null);
        if (_videoSrService != null)
        {
            _videoSrService.DownloadProgressChanged -= OnSrDownloadChanged;
            _videoSrService.DeviceChanged -= OnSrDeviceChanged;
        }
        _viewStateService.Unregister(this);
    }
}
