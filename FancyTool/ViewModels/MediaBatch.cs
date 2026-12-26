using FancyToolAva.Models;
using FancyToolAva.Services;
using FancyToolAva.Utils;
using Microsoft.Extensions.Logging;

namespace FancyToolAva.ViewModels;

/// <summary>
/// 单次扫描或转码拥有取消源，发起方等待所有工作循环收尾后释放。
/// 索引、队列和行状态均在 Avalonia 同步上下文读写，磁盘规划和实际编解码在后台执行。
/// </summary>
internal sealed class MediaBatch(bool scanning = false) : IDisposable
{
    private readonly CancellationTokenSource _source = new();
    private TaskCompletionSource? _resume;

    public bool Scanning { get; } = scanning;
    public CancellationToken Token => _source.Token;
    public bool Cancelled => _source.IsCancellationRequested;

    public void SetPaused(bool paused)
    {
        if (paused) _resume ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        else
        {
            _resume?.TrySetResult();
            _resume = null;
        }
    }

    public void Cancel()
    {
        UiOperationTracker.Cancel(_source);
        SetPaused(false);
    }

    public void Dispose() => _source.Dispose();

    public async Task<List<T>> ScanAsync<T>(IEnumerable<string> paths, IEnumerable<T> items,
        Func<string, bool> accept, Func<string, string?, T> create) where T : IMediaFileItem
    {
        var roots = paths.Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
        var existing = new HashSet<string>(items.Select(x => x.FilePath),
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var found = await Task.Run(() => BatchFileScanner.Scan(roots, accept, existing, Token), Token);
        Token.ThrowIfCancellationRequested();
        var added = new List<T>(found.Count);
        foreach ((string path, string? root) in found) added.Add(create(path, root));
        return added;
    }

    public async Task RunAsync<T>(T[] items, string? folder, string extension, int parallelism,
        Func<T, string, IProgress<double>, CancellationToken, Task> convert,
        Action<T> finished, ILogger logger) where T : IMediaFileItem
    {
        var plan = await Task.Run(() => PlanOutputs(items, folder, extension), Token);
        int next = 0;
        async Task WorkerAsync()
        {
            while (next < items.Length && !Cancelled)
            {
                // 继续后可能立刻再次暂停，唤醒时必须重新观察闸门和剩余队列。
                while (_resume != null) await _resume.Task;
                if (Cancelled || next >= items.Length) return;
                int index = next++;
                T item = items[index];
                var target = plan[index];
                if (target.Error != null)
                {
                    Fail(item, target.Error, folder, logger);
                    finished(item);
                    continue;
                }

                item.Status = FileStatus.Converting;
                using var progress = new ThrottledProgress<double>(
                    value => { if (!Cancelled) item.Progress = value; }, TimeSpan.FromMilliseconds(50));
                try
                {
                    await convert(item, target.Path!, progress, Token);
                    item.Progress = 1;
                    item.Status = FileStatus.Completed;
                }
                catch (OperationCanceledException) when (Cancelled)
                {
                    item.Progress = 0;
                    item.Status = FileStatus.Pending;
                    return;
                }
                catch (Exception ex)
                {
                    Fail(item, ex, target.Path, logger);
                }
                finished(item);
            }
        }

        var workers = new Task[Math.Min(items.Length, parallelism)];
        for (int i = 0; i < workers.Length; i++) workers[i] = WorkerAsync();
        await Task.WhenAll(workers);
    }

    private readonly record struct Output(string? Path, Exception? Error);

    private Output[] PlanOutputs<T>(T[] items, string? folder, string extension) where T : IMediaFileItem
    {
        ValidateOutputFolder(folder);
        var planner = new OutputPathPlanner();
        var result = new Output[items.Length];
        for (int i = 0; i < items.Length; i++)
        {
            Token.ThrowIfCancellationRequested();
            try
            {
                result[i] = new Output(PlanPath(items[i], folder, extension, planner), null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // 一个镜像子目录损坏或无权限时保留该条失败明细，其余文件仍可运行。
                result[i] = new Output(null, ex);
            }
        }
        return result;
    }

    private static void ValidateOutputFolder(string? folder)
    {
        if (!string.IsNullOrWhiteSpace(folder) && !Directory.Exists(folder))
            throw new DirectoryNotFoundException(LocalizationRegistry.Get("VideoTranscode.Msg_OutputDirMissing"));
    }

    public Task<string> PlanConcatAsync(VideoFileItem first, string? folder, string extension) =>
        Task.Run(() =>
        {
            ValidateOutputFolder(folder);
            return PlanPath(first, folder, extension, new OutputPathPlanner(), merged: true);
        }, Token);

    private string PlanPath(IMediaFileItem item, string? folder, string extension,
        OutputPathPlanner planner, bool merged = false)
    {
        string source = Path.GetDirectoryName(Path.GetFullPath(item.FilePath))!;
        string output = string.IsNullOrWhiteSpace(folder) ? source
            : OutputPathPlanner.ResolveOutputDir(folder, item.FilePath, item.RootFolder);
        bool same = string.Equals(source, Path.TrimEndingDirectorySeparator(Path.GetFullPath(output)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        string stem = Path.GetFileNameWithoutExtension(item.FilePath);
        return planner.PlanUniquePath(output, merged ? stem + "_merged" : stem, extension, same, Token);
    }

    private static void Fail(IMediaFileItem item, Exception ex, string? output, ILogger logger)
    {
        logger.LogError(ex, "音视频转换失败: {File} -> {Output}", item.FilePath, output);
        item.Progress = 0;
        item.ErrorMessage = ErrorText(ex);
        item.Status = FileStatus.Failed;
    }

    public static string ErrorText(Exception ex)
    {
        ReadOnlySpan<char> text = ex.Message;
        int end = text.IndexOfAny('\r', '\n');
        return text[..Math.Min(end < 0 ? text.Length : end, 200)].ToString();
    }
}
