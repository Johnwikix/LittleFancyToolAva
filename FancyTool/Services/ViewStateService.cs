using FancyToolAva.Utils;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using FancyToolAva.Models;
using FancyToolAva.Models.ViewStates;

namespace FancyToolAva.Services;

public class ViewStateService : IViewStateService
{
    private const int MaxStateBytes = StateFileRevision.MaxBytes;
    private readonly StateFileRevision _revision;
    private readonly string _filePath;
    internal bool HasUnreadableState { get; private set; }
    private readonly ILogger<ViewStateService> _logger;
    private readonly List<IViewState> _activeViews = [];
    private ViewStatesRoot? _loadedRoot;
    private readonly AppObserveModel? _app;

    public ViewStateService(ILogger<ViewStateService> logger, AppObserveModel? app = null)
    {
        _logger = logger;
        _app = app;
        _filePath = Path.Combine(AppPaths.DataDirectory, "view-states.json");
        _revision = new StateFileRevision(_filePath);
    }

    public void Register(IViewState view)
    {
        if (_activeViews.Contains(view)) return;
        _activeViews.Add(view);
        if (_loadedRoot != null)
        {
            TryRestore(view);
        }
    }

    public void Unregister(IViewState view)
    {
        if (_activeViews.Remove(view)) Capture(view);
    }

    public void LoadAll()
    {
        HasUnreadableState = File.Exists(_filePath);
        if (!HasUnreadableState) return;
        try
        {
            TryLoadFrom(_filePath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load view states");
        }
    }

    private void TryLoadFrom(string path)
    {
        try
        {
            _loadedRoot = JsonSerializer.Deserialize(_revision.Read(), ViewStatesJsonContext.Default.ViewStatesRoot);
            if (_loadedRoot == null) throw new JsonException("页面状态根对象为空");
            HasUnreadableState = false;
            // 不静默丢弃旧版本用户尚未导出的密钥。新安装和没有历史输入的用户默认关闭。
            if (_app != null)
            {
                _app.Preferences.RememberToolInputs ??= _loadedRoot.HasToolInputs();
                if (_app.Preferences.RememberToolInputs != true) _loadedRoot = _loadedRoot.WithoutToolInputs();
            }
            foreach (var view in _activeViews)
            {
                TryRestore(view);
            }
            _logger.LogInformation("View states loaded from {Path}", path);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "View states JSON corrupt in {Path}", path);
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "IO error reading {Path}", path);
        }
    }

    public void SaveAll()
    {
        try
        {
            using var lease = StateFileLock.Acquire(Path.GetDirectoryName(_filePath)!);
            SaveUnderLock();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "无法获得页面状态写锁");
        }
    }

    internal void SaveUnderLock(bool revokeInputs = false)
    {
        try
        {
            if (HasUnreadableState && File.Exists(_filePath))
            {
                _logger.LogWarning("保留本次启动时无法读取的页面状态文件 {Path}", _filePath);
                return;
            }
            foreach (var view in _activeViews) Capture(view);
            var root = _loadedRoot ?? new ViewStatesRoot();
            // 无界面宿主不提供用户偏好，按原接口原样保存。生产桌面端默认不保留输入。
            bool remember = _app == null || _app.Preferences.RememberToolInputs == true;
            if (!remember) root = root.WithoutToolInputs();
            // 大段粘贴文本可能远超配置上限，避免先构造更大的转义 JSON 字符串。
            var context = ViewStatesJsonContext.Default.ViewStatesRoot;
            byte[]? json = root.ToolTextLength() > MaxStateBytes ? null : JsonSerializer.SerializeToUtf8Bytes(root, context);
            if (json is not { Length: <= MaxStateBytes })
            {
                _logger.LogWarning("页面文本过大，略过长文本并保留用户允许保存的密钥及工具选项");
                json = JsonSerializer.SerializeToUtf8Bytes(root.WithoutToolInputs(keepKeys: remember), context);
                if (json.Length > MaxStateBytes)
                    throw new IOException("页面状态超出读取上限，保留原文件");
            }
            try { _revision.Commit(json); }
            catch (StateFileConflictException) when (revokeInputs)
            {
                RemoveSavedInputsUnderLock();
                return;
            }
            _logger.LogInformation("View states saved ({Count} views)", _activeViews.Count);
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "View states save IO error");
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogWarning(ex, "View states save access denied");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error saving view states");
        }
    }

    internal void RemoveSavedInputsUnderLock()
    {
        _revision.TransformLatest(data =>
        {
            var context = ViewStatesJsonContext.Default.ViewStatesRoot;
            var root = JsonSerializer.Deserialize(data, context) ?? throw new JsonException(_filePath);
            return JsonSerializer.SerializeToUtf8Bytes(root.WithoutToolInputs(), context);
        });
    }

    // 只清除尚未恢复的快照，已有页面正在编辑的输入由用户决定何时清空。
    internal void ForgetLoadedInputs() => _loadedRoot = _loadedRoot?.WithoutToolInputs();

    // 退出时先冻结页面快照，防止容器释放会话、列表和订阅后丢失状态。
    internal void CaptureForShutdown()
    {
        foreach (var view in _activeViews) Capture(view);
        _activeViews.Clear();
    }

    private void Capture(IViewState view)
    {
        try
        {
            // 按页面合并，未访问的延迟页面仍保留上一次保存的内容。
            Apply(_loadedRoot ??= new ViewStatesRoot(), view.ViewName, view.CaptureState());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "无法保存页面 {View}，保留原状态", view.ViewName);
        }
    }

    private void TryRestore(IViewState view)
    {
        if (_loadedRoot == null) return;
        var state = Extract(_loadedRoot, view.ViewName);
        if (state != null)
        {
            try { view.RestoreState(state); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "无法恢复页面 {View}，使用默认值", view.ViewName);
            }
        }
    }

    private static object? Extract(ViewStatesRoot root, string viewName) => viewName switch
    {
        "symmetricView" => root.SymmetricView,
        "asymmetricView" => root.AsymmetricView,
        "hashView" => root.HashView,
        "base64View" => root.Base64View,
        "serialPortView" => root.SerialPortView,
        "tcpServerView" => root.TcpServerView,
        "udpView" => root.UdpView,
        "fileEncryptionView" => root.FileEncryptionView,
        "folderCompareView" => root.FolderCompareView,
        "imageConvertView" => root.ImageConvertView,
        "videoTranscodeView" => root.VideoTranscodeView,
        "audioConvertView" => root.AudioConvertView,
        _ => null
    };

    private static void Apply(ViewStatesRoot root, string viewName, object state)
    {
        switch (viewName)
        {
            case "symmetricView": root.SymmetricView = (SymmetricEncryptionViewState?)state; break;
            case "asymmetricView": root.AsymmetricView = (AsymmetricEncryptionViewState?)state; break;
            case "hashView": root.HashView = (HashEncryptionViewState?)state; break;
            case "base64View": root.Base64View = (Base64ViewState?)state; break;
            case "serialPortView": root.SerialPortView = (SerialPortViewState?)state; break;
            case "tcpServerView": root.TcpServerView = (TcpServerViewState?)state; break;
            case "udpView": root.UdpView = (UdpViewState?)state; break;
            case "fileEncryptionView": root.FileEncryptionView = (FileEncryptionViewState?)state; break;
            case "folderCompareView": root.FolderCompareView = (FolderCompareViewState?)state; break;
            case "imageConvertView": root.ImageConvertView = (ImageConvertViewState?)state; break;
            case "videoTranscodeView": root.VideoTranscodeView = (VideoTranscodeViewState?)state; break;
            case "audioConvertView": root.AudioConvertView = (AudioConvertViewState?)state; break;
        }
    }
}
