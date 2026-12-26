using Microsoft.Extensions.Logging;

namespace FancyToolAva.Services;

/// <summary>
/// 进程内 FFmpeg 校验：确认随应用分发的 shared 库（avcodec-63/avformat-63/avutil-61/
/// avfilter-12/swscale-10/swresample-7）可加载，并枚举可用的视频/音频编码器。
/// 无需用户下载或配置外部 ffmpeg.exe。
/// </summary>
public sealed class FfmpegService : IFfmpegService
{
    private static readonly string[] FallbackVideoEncoders =
        ["libx264", "libx265", "libaom-av1", "libsvtav1", "libvpx", "libvpx-vp9", "mpeg4", "gif",
         "h264_nvenc", "hevc_nvenc", "av1_nvenc", "h264_qsv", "hevc_qsv", "av1_qsv", "h264_amf", "hevc_amf", "av1_amf"];
    private static readonly string[] FallbackAudioEncoders =
        ["aac", "libmp3lame", "libopus", "libvorbis", "flac", "ac3"];

    private readonly ILogger<FfmpegService> _logger;
    private readonly object _gate = new();
    private Task<bool>? _validation;
    private bool _disposed;
    private bool _available;
    private string? _loadError;
    private string? _version;
    private IReadOnlyList<string> _video = [];
    private IReadOnlyList<string> _audio = [];

    public event EventHandler<bool>? AvailabilityChanged;
    public bool IsAvailable { get { lock (_gate) return _available; } }
    public IReadOnlyList<string> AvailableVideoEncoders { get { lock (_gate) return _video; } }
    public IReadOnlyList<string> AvailableAudioEncoders { get { lock (_gate) return _audio; } }
    public string? VersionInfo { get { lock (_gate) return _version; } }

    public string? LastError
    {
        get
        {
            string? error;
            lock (_gate) error = _loadError;
            return error == null ? null : LocalizationRegistry.Get("VideoTranscode.Msg_FfmpegLoadFailed", error);
        }
    }

    public FfmpegService(ILogger<FfmpegService> logger) => _logger = logger;

    public Task<bool> ValidateAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_disposed) return Task.FromResult(false);
            // FFmpegNative 的加载结果在本进程内固定。共享首次枚举，取消某个等待者不影响其他页面。
            _validation ??= Task.Run(ValidateOnce);
            return _validation.WaitAsync(ct);
        }
    }

    private bool ValidateOnce()
    {
        string? version = null;
        IReadOnlyList<string> video = [], audio = [];
        Exception? error = null;
        try
        {
            if (FFmpegNative.TryLoad(out error))
            {
                version = FFmpegNative.GetVersionInfo();
                (video, audio) = FFmpegNative.EnumerateEncoders();
                if (video.Count == 0 && audio.Count == 0) (video, audio) = (FallbackVideoEncoders, FallbackAudioEncoders);
            }
        }
        catch (Exception ex)
        {
            error = ex;
        }

        bool available = error == null && version != null;
        EventHandler<bool>? changed;
        lock (_gate)
        {
            if (_disposed) return false;
            _loadError = error?.Message;
            _version = version;
            _available = available;
            _video = Array.AsReadOnly(video.ToArray());
            _audio = Array.AsReadOnly(audio.ToArray());
            changed = AvailabilityChanged;
        }
        if (available)
            _logger.LogInformation("进程内 FFmpeg 已加载 {Version}，视频编码器 {Video}，音频编码器 {Audio}",
                version, video.Count, audio.Count);
        else
            _logger.LogWarning(error, "进程内 FFmpeg 加载失败");
        if (changed != null)
        {
            foreach (var notify in Delegate.EnumerateInvocationList(changed))
            {
                try { notify(this, available); }
                catch (Exception ex) { _logger.LogWarning(ex, "FFmpeg 可用状态通知失败"); }
            }
        }
        return available;
    }

    public bool ValidateEncoder(string encoderName)
    {
        lock (_gate)
        {
            return _available && (_video.Contains(encoderName, StringComparer.OrdinalIgnoreCase)
                || _audio.Contains(encoderName, StringComparer.OrdinalIgnoreCase));
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _available = false;
            AvailabilityChanged = null;
        }
    }
}
