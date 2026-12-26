using FancyToolAva.Services;

namespace FancyToolAva.Utils
{
    public static class LogFileHelper
    {
        public static async Task SaveAsync(LogBuffer log, IFileDialogService dialog, INotificationService notification, string keyPrefix,
            CancellationToken shutdown = default)
        {
            // 点击保存时拍快照。文件选择和异步写入期间，UI 仍可继续刷新、滚动或清空日志。
            log.Flush();
            if (log.Count == 0)
            {
                notification.ShowWarn(LocalizationRegistry.Get($"{keyPrefix}.Msg_NoDataToSave"));
                return;
            }

            var snapshot = log.Entries.ToArray();
            try
            {
                string? path = await dialog.PickSaveFileAsync(
                    LocalizationRegistry.Get($"{keyPrefix}.Msg_SaveDialogTitle"), "received.txt");
                if (shutdown.IsCancellationRequested || string.IsNullOrWhiteSpace(path)) return;
                // 已确认并开始写入的文件应完整提交，退出期间只抑制迟到的 UI 通知。
                await Task.Run(() =>
                {
                    using var file = new AtomicOutputFile(path);
                    File.WriteAllLines(file.TemporaryPath, snapshot.Select(e => $"{e.TimestampText} {e.Tag}: {e.Text}"));
                    file.Commit();
                });
                if (!shutdown.IsCancellationRequested) notification.ShowSuccess(LocalizationRegistry.Get($"{keyPrefix}.Msg_SaveSuccess", path));
            }
            catch (Exception ex)
            {
                if (shutdown.IsCancellationRequested)
                {
                    Serilog.Log.Warning(ex, "退出时保存通信日志失败");
                    return;
                }
                notification.ShowError(LocalizationRegistry.Get("Session.Msg_LogSaveFailed", ex.Message));
            }
        }
    }
}
