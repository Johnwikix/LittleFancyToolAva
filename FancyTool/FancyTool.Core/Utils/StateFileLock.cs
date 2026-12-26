namespace FancyToolAva.Utils;

/// <summary>
/// 桌面端和命令行共用的短期写锁，仅在比较文件版本、提交设置时持有。
/// 文件本身可长期存在，所有权取决于打开的句柄，进程退出后由系统收回。
/// </summary>
internal static class StateFileLock
{
    /// <summary>撤回输入保存时等待其它实例完成一次短写，避免文件占用瞬间使清理失效。</summary>
    public static async Task<IDisposable> AcquireAsync(string directory, CancellationToken token = default)
    {
        for (int retry = 0; ; retry++)
        {
            token.ThrowIfCancellationRequested();
            try { return Acquire(directory); }
            catch (IOException) when (retry < 20)
            {
                await Task.Delay(50, token).ConfigureAwait(false);
            }
        }
    }

    public static IDisposable Acquire(string directory)
    {
        Directory.CreateDirectory(directory);
        return new FileStream(Path.Combine(directory, ".state.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1);
    }
}
