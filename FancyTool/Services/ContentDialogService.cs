using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using FluentAvalonia.UI.Controls;
using Serilog;

namespace FancyToolAva.Services;

/// <summary>所有模态内容共享主窗口的一个弹层。退出时先关闭当前弹层，再拒绝排队的请求。</summary>
public sealed class ContentDialogService : IDialogService
{
    private readonly SemaphoreSlim _slot = new(1, 1);
    private Window? _owner;
    private FAContentDialog? _active;

    internal void Attach(Window owner)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (ReferenceEquals(owner, _owner)) return;
        Detach();
        _owner = owner;
        owner.Closed += OnClosed;
    }

    internal void Detach()
    {
        if (_owner is null) return;
        _owner.Closed -= OnClosed;
        _owner = null;
        try { _active?.Hide(); }
        catch (Exception ex) { Log.Warning(ex, "关闭弹窗失败"); }
    }

    private void OnClosed(object? sender, EventArgs e) => Detach();

    internal bool CanShow => _owner is { IsVisible: true, IsEnabled: true };
    internal FAContentDialog? Active => _active;

    internal async Task<FAContentDialogResult> ShowAsync(FAContentDialog dialog, Func<bool>? stillNeeded = null)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (!CanShow) return FAContentDialogResult.None;
        Window? owner = _owner;
        await _slot.WaitAsync();
        try
        {
            if (owner == null || !ReferenceEquals(owner, _owner) || !CanShow || stillNeeded?.Invoke() == false)
                return FAContentDialogResult.None;
            _active = dialog;
            return await dialog.ShowAsync(owner);
        }
        finally
        {
            _active = null;
            _slot.Release();
        }
    }

    internal Control MessageBody(string text)
    {
        double available = _owner?.ClientSize.Height ?? 600;
        return new ScrollViewer
        {
            MaxHeight = Math.Clamp(available - 280, 140, 440),
            Content = new SelectableTextBlock
            {
                Text = text,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 520
            }
        };
    }

    public async Task<FileKeyBackupChoice> ConfirmFileKeyBackupAsync()
    {
        var dialog = new FAContentDialog
        {
            Title = LocalizationRegistry.Get("FileEnc.Backup_Title"),
            Content = MessageBody(LocalizationRegistry.Get("FileEnc.Backup_Message")),
            PrimaryButtonText = LocalizationRegistry.Get("FileEnc.Backup_Export"),
            SecondaryButtonText = LocalizationRegistry.Get("FileEnc.Backup_AlreadySaved"),
            CloseButtonText = LocalizationRegistry.Get("Common.Button_Cancel"),
            DefaultButton = FAContentDialogButton.Close
        };
        return await ShowAsync(dialog) switch
        {
            FAContentDialogResult.Primary => FileKeyBackupChoice.Export,
            FAContentDialogResult.Secondary => FileKeyBackupChoice.AlreadySaved,
            _ => FileKeyBackupChoice.Cancel
        };
    }

    public async Task<TResult?> ShowDialogAsync<TResult>(object viewModel) where TResult : class
    {
        var dialog = new FAContentDialog
        {
            Title = LocalizationRegistry.Get("Dialog.Title_Default"),
            Content = viewModel,
            PrimaryButtonText = LocalizationRegistry.Get("Common.Button_OK"),
            CloseButtonText = LocalizationRegistry.Get("Common.Button_Close"),
            DefaultButton = FAContentDialogButton.Primary
        };
        return await ShowAsync(dialog) == FAContentDialogResult.Primary ? viewModel as TResult : null;
    }
}
