using Avalonia.Threading;
using FluentAvalonia.UI.Controls;
using Serilog;

namespace FancyToolAva.Services;

/// <summary>跨线程通知只投递一次 UI 唤醒。合并相同消息，防止错误风暴占满消息循环。</summary>
public sealed class ContentDialogNotificationService(ContentDialogService dialogs) : INotificationService
{
    private const int MaxPending = 8;
    private readonly record struct Notice(string TitleKey, string Message);
    private readonly Queue<Notice> _pending = new();
    private readonly Lock _sync = new();
    private Notice? _showing;
    private bool _scheduled;
    private int _omitted;

    public void ShowError(string message) => Enqueue("Dialog.Title_Error", message);
    public void ShowSuccess(string message) => Enqueue("Dialog.Title_Success", message);
    public void ShowInfo(string message) => Enqueue("Dialog.Title_Info", message);
    public void ShowWarn(string message) => Enqueue("Dialog.Title_Warning", message);

    private void Enqueue(string titleKey, string message)
    {
        var next = new Notice(titleKey, message);
        lock (_sync)
        {
            if (_showing == next || _pending.Contains(next)) return;
            if (_pending.Count >= MaxPending)
            {
                _omitted++;
                return;
            }
            _pending.Enqueue(next);
            if (_scheduled) return;
            _scheduled = true;
        }
        Dispatcher.UIThread.Post(() => _ = DrainAsync());
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            Notice notice;
            int omitted;
            lock (_sync)
            {
                _showing = null;
                if (!dialogs.CanShow) _pending.Clear();
                if (!_pending.TryDequeue(out notice))
                {
                    _omitted = 0;
                    _scheduled = false;
                    return;
                }
                _showing = notice;
                omitted = _omitted;
                _omitted = 0;
            }

            try
            {
                // 通知正文可能包含文件路径、输入或设备返回值，不能把整段内容复制到日志。
                string text = omitted == 0 ? notice.Message : notice.Message + "\n\n" +
                    LocalizationRegistry.Get("Dialog.Msg_Omitted", omitted);
                await dialogs.ShowAsync(new FAContentDialog
                {
                    Title = LocalizationRegistry.Get(notice.TitleKey),
                    Content = dialogs.MessageBody(text),
                    CloseButtonText = LocalizationRegistry.Get("Common.Button_OK"),
                    DefaultButton = FAContentDialogButton.Close
                });
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "无法显示通知 {Category}", notice.TitleKey);
            }
        }
    }
}
