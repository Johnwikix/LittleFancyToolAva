using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using Serilog;

namespace FancyToolAva.Services;

/// <summary>对话框都属于主窗口。只向调用方交付本地路径，及时释放存储提供程序返回的对象。</summary>
public sealed class FileDialogService(INotificationService notifications) : IFileDialogService
{
    public async Task<string?> PickOpenFileAsync(string title, IReadOnlyList<FilePickerFileType>? filters = null) =>
        (await OpenAsync(title, filters, false))?.FirstOrDefault();

    public Task<IReadOnlyList<string>?> PickOpenFilesAsync(string title, IReadOnlyList<FilePickerFileType>? filters = null) =>
        OpenAsync(title, filters, true);

    private Task<IReadOnlyList<string>?> OpenAsync(string title, IReadOnlyList<FilePickerFileType>? filters, bool multiple) =>
        PickAsync<IReadOnlyList<string>>(async storage =>
        {
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = title,
                FileTypeFilter = filters,
                AllowMultiple = multiple
            });
            try
            {
                var result = new List<string>(files.Count);
                foreach (var file in files) result.Add(LocalPath(file));
                return result;
            }
            finally { Release(files); }
        });

    public Task<string?> PickSaveFileAsync(string title, string? defaultFileName = null,
        IReadOnlyList<FilePickerFileType>? filters = null) =>
        PickAsync<string>(async storage =>
        {
            using var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = title,
                SuggestedFileName = defaultFileName,
                FileTypeChoices = filters
            });
            return file == null ? null : LocalPath(file);
        });

    public Task<string?> PickFolderAsync(string title) =>
        PickAsync<string>(async storage =>
        {
            var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title });
            try { return folders.Count == 0 ? null : LocalPath(folders[0]); }
            finally { Release(folders); }
        });

    private static string LocalPath(IStorageItem item) => item.TryGetLocalPath()
        ?? throw new NotSupportedException(LocalizationRegistry.Get("Common.Msg_NonLocalFile"));

    private static void Release(IEnumerable<IStorageItem> items)
    {
        foreach (var item in items)
        {
            try { item.Dispose(); }
            catch (Exception ex) { Log.Warning(ex, "释放文件选择结果失败"); }
        }
    }

    private async Task<T?> PickAsync<T>(Func<IStorageProvider, Task<T?>> picker) where T : class
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime
            { MainWindow: Window { IsVisible: true } window }) return null;
        try
        {
            var selection = await picker(window.StorageProvider);
            return window.IsVisible ? selection : null;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            if (window.IsVisible)
                notifications.ShowError(LocalizationRegistry.Get("Common.Msg_PickerFailed", ex.Message));
            return null;
        }
    }

    public void OpenInExplorer(string folderPath)
    {
        try
        {
            string path = Path.GetFullPath(folderPath);
            if (!Directory.Exists(path)) throw new DirectoryNotFoundException(path);
            var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "explorer.exe" :
                OperatingSystem.IsMacOS() ? "open" : "xdg-open") { UseShellExecute = false };
            start.ArgumentList.Add(path);
            using var process = Process.Start(start);
        }
        catch (Exception ex)
        {
            notifications.ShowError(LocalizationRegistry.Get("Common.Msg_ExplorerFailed", ex.Message));
        }
    }
}
