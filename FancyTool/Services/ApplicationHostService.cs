using FancyToolAva.Models;
using Microsoft.Extensions.Logging;
using FancyToolAva.Utils;

namespace FancyToolAva.Services
{
    public class ApplicationHostService
    {
        private readonly FileService _fileService;
        private readonly AppObserveModel _appObserveModel;
        private readonly IViewStateService _viewStateService;
        private readonly ILogger<ApplicationHostService> _logger;
        private bool _rememberedInputs;

        public ApplicationHostService(
            FileService fileService,
            AppObserveModel appObserveModel,
            IViewStateService viewStateService,
            ILogger<ApplicationHostService> logger)
        {
            _fileService = fileService;
            _appObserveModel = appObserveModel;
            _viewStateService = viewStateService;
            _logger = logger;
        }

        internal bool HasUnreadableState => _fileService.HasUnreadableState ||
            _viewStateService is ViewStateService { HasUnreadableState: true };

        public void LoadState()
        {
            try
            {
                var state = _fileService.LoadState();
                if (state?.Preferences != null)
                {
                    _appObserveModel.Preferences = state.Preferences;
                    _logger.LogInformation("Preferences loaded successfully");
                }
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "Preferences load IO error");
            }
            catch (System.Text.Json.JsonException ex)
            {
                _logger.LogWarning(ex, "Preferences JSON corrupt, using defaults");
            }
            catch (UnauthorizedAccessException ex)
            {
                _logger.LogWarning(ex, "Preferences access denied, using defaults");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error loading preferences");
            }

            try
            {
                AppPaths.InitializeModelsDirectory(_appObserveModel.Preferences.ModelStorageDirectory);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                _logger.LogWarning(ex, "Invalid model directory, using the default");
                _appObserveModel.Preferences.ModelStorageDirectory = string.Empty;
                AppPaths.InitializeModelsDirectory(null);
            }
        }

        public void LoadViewStates()
        {
            try
            {
                _viewStateService.LoadAll();
                _rememberedInputs = _appObserveModel.Preferences.RememberToolInputs == true;
                _logger.LogInformation("View states loaded successfully");
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "View states load IO error");
            }
            catch (System.Text.Json.JsonException ex)
            {
                _logger.LogWarning(ex, "View states JSON corrupt, using defaults");
            }
            catch (UnauthorizedAccessException ex)
            {
                _logger.LogWarning(ex, "View states access denied");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error loading view states");
            }
        }

        internal async Task DisableInputRetentionAsync()
        {
            _appObserveModel.Preferences.RememberToolInputs = false;
            var views = _viewStateService as ViewStateService;
            views?.ForgetLoadedInputs();
            // 只处理磁盘快照。撤回无需等待当前工具完成，不在后台线程遍历 UI。
            await Task.Run(async () =>
            {
                using var lease = await StateFileLock.AcquireAsync(AppPaths.DataDirectory);
                try { _fileService.DisableSavedInputsUnderLock(); }
                finally { views?.RemoveSavedInputsUnderLock(); }
            });
            _rememberedInputs = false;
        }

        internal void CaptureForShutdown()
        {
            if (_viewStateService is ViewStateService states) states.CaptureForShutdown();
        }

        public void SaveState()
        {
            IDisposable lease;
            try { lease = StateFileLock.Acquire(AppPaths.DataDirectory); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "无法获得配置写锁，保留现有配置");
                return;
            }
            using (lease) SaveUnderLock();
        }

        private void SaveUnderLock()
        {
            bool revoke = _rememberedInputs && _appObserveModel.Preferences.RememberToolInputs == false;
            try
            {
                _fileService.SaveUnderLock(_appObserveModel);
                _rememberedInputs = _appObserveModel.Preferences.RememberToolInputs == true;
                _logger.LogInformation("Preferences saved successfully");
            }
            catch (StateFileConflictException ex)
            {
                // 另一实例可能已经关闭输入保存。此时不能按旧偏好重新写入页面内容。
                _logger.LogWarning(ex, "偏好已变更，保留较新实例的配置和页面状态");
                if (revoke)
                {
                    try { _fileService.DisableSavedInputsUnderLock(); }
                    catch (Exception error) { _logger.LogWarning(error, "更新输入保存偏好失败"); }
                    if (_viewStateService is ViewStateService states)
                    {
                        try { states.RemoveSavedInputsUnderLock(); }
                        catch (Exception error) { _logger.LogWarning(error, "清除已保存的工具输入失败"); }
                    }
                }
                return;
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "State save IO error");
            }
            catch (UnauthorizedAccessException ex)
            {
                _logger.LogWarning(ex, "State save access denied");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error saving state");
            }

            // 偏好文件被占用不应阻止页面状态单独落盘。
            try
            {
                if (_viewStateService is ViewStateService states) states.SaveUnderLock(revoke);
                else _viewStateService.SaveAll();
            }
            catch (Exception ex) { _logger.LogWarning(ex, "保存页面状态失败"); }
        }
    }
}
