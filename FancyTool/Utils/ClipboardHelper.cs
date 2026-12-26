using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Serilog;

namespace FancyToolAva.Utils;

public static class ClipboardHelper
{
    public static async Task<bool> TrySetTextAsync(string text)
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop ||
            desktop.MainWindow?.Clipboard is not { } clipboard) return false;
        try
        {
            // 成功时由剪贴板接管 DataTransfer，不能在此释放。
            var data = new DataTransfer();
            data.Add(DataTransferItem.CreateText(text));
            await clipboard.SetDataAsync(data);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "无法写入剪贴板");
            return false;
        }
    }

    internal static async Task<string?> ReadTextAsync(CancellationToken ct)
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop ||
            desktop.MainWindow?.Clipboard is not { } clipboard)
            throw new InvalidOperationException();
        using var data = await clipboard.TryGetDataAsync();
        ct.ThrowIfCancellationRequested();
        var item = data?.Items.FirstOrDefault(i => i.Formats.Contains(DataFormat.Text));
        return item == null ? null : await item.TryGetRawAsync(DataFormat.Text) as string;
    }
}
