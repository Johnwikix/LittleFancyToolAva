using System.IO.Enumeration;

namespace FancyToolAva.Utils;

/// <summary>在调用方的工作线程递归展开输入。不可访问的子目录不影响其他目录，默认跳过链接。</summary>
public static class BatchFileScanner
{
    /// <param name="roots">选择的路径。目录递归展开，单个文件的来源根目录为空。</param>
    /// <param name="accept">文件过滤谓词。</param>
    /// <param name="existing">已有文件路径集合，会被写入本次发现，用于跨次去重。</param>
    /// <param name="cancellationToken">用户取消时立即停止枚举。</param>
    /// <param name="descendIntoDirectory">可选子目录过滤谓词。例如跳过输入目录中的输出目录。</param>
    /// <param name="reportError">在扫描线程上报告单个目录读取失败。不要在回调内直接修改 UI。</param>
    public static List<(string File, string? Root)> Scan(
        IEnumerable<string> roots, Func<string, bool> accept, HashSet<string> existing,
        CancellationToken cancellationToken = default,
        Func<string, bool>? descendIntoDirectory = null, Action<string, Exception>? reportError = null)
    {
        var result = new List<(string, string?)>();
        var pending = new Queue<string>();
        var options = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = reportError is null,
        };
        foreach (string root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(root))
            {
                if (!AtomicOutputFile.IsTemporaryPath(root) && File.Exists(root) && accept(root) && existing.Add(root))
                    result.Add((root, null));
                else if (reportError is not null && !Path.Exists(root))
                    reportError?.Invoke(root, new FileNotFoundException(Services.LocalizationRegistry.Get("Common.Msg_PathMissing"), root));
                continue;
            }

            pending.Enqueue(root);
            while (pending.TryDequeue(out string? directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    // 在枚举时直接获取目录标识，避免对每个文件再查一次属性。
                    var entries = new FileSystemEnumerable<(string Path, bool Directory)>(directory,
                        static (ref FileSystemEntry entry) => (entry.ToSpecifiedFullPath(), entry.IsDirectory), options);
                    foreach ((string path, bool isDirectory) in entries)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (isDirectory)
                        {
                            if (descendIntoDirectory is null || descendIntoDirectory(path)) pending.Enqueue(path);
                        }
                        else if (!AtomicOutputFile.IsTemporaryPath(path) && accept(path) && existing.Add(path))
                        {
                            result.Add((path, root));
                        }
                    }
                }
                catch (Exception ex) when (reportError is not null && ex is IOException or UnauthorizedAccessException)
                {
                    reportError(directory, ex);
                }
            }
        }
        return result;
    }
}
