using System.Security.Cryptography;
using FancyToolAva.Models;
using FancyToolAva.Utils;
using Microsoft.Extensions.Logging;

namespace FancyToolAva.Services;

public sealed class FolderCompareService(ILogger<FolderCompareService> logger) : IFolderCompareService
{
    [Flags]
    private enum Location { Source = 1, Target = 2, Both = Source | Target }

    public Task<List<FolderCompareResult>> CompareFoldersAsync(string sourceFolder, string targetFolder,
        bool useHashComparison, bool useMusicTitleComparison, IProgress<double>? progress = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            if (!useHashComparison && !useMusicTitleComparison)
                throw new InvalidOperationException(LocalizationRegistry.Get("FolderCompare.Service_NeedCompareMode"));

            // 目录枚举、相对路径索引、排序和哈希均不能在 UI 线程执行。
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var files = new Dictionary<string, Location>(comparer);
            Index(sourceFolder, Location.Source, files, !useHashComparison, cancellationToken);
            Index(targetFolder, Location.Target, files, !useHashComparison, cancellationToken);

            int total = files.Count;
            var results = new List<FolderCompareResult>(total);
            long nextReport = 0;
            await Parallel.ForEachAsync(files, new ParallelOptions
            {
                MaxDegreeOfParallelism = useHashComparison ? Math.Min(4, Environment.ProcessorCount) : 1,
                CancellationToken = cancellationToken
            }, async (pair, ct) =>
            {
                var row = new FolderCompareResult { RelativePath = pair.Key };
                if (pair.Value != Location.Both)
                {
                    row.State = pair.Value == Location.Source ? CompareState.SourceOnly : CompareState.TargetOnly;
                }
                else
                {
                    string left = Path.Combine(sourceFolder, pair.Key);
                    string right = Path.Combine(targetFolder, pair.Key);
                    await ComparePairAsync(row, left, right, useHashComparison, useMusicTitleComparison, ct).ConfigureAwait(false);
                }

                lock (results)
                {
                    results.Add(row);
                    // 路径并集中的每一行只计一次。避免小文件夹树占满 Dispatcher 队列。
                    long now = Environment.TickCount64;
                    if (progress != null && now >= nextReport && results.Count < total)
                    {
                        nextReport = now + 50;
                        progress.Report((double)results.Count / total);
                    }
                }
            }).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            results.Sort((a, b) => comparer.Compare(a.RelativePath, b.RelativePath));
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(1);
            return results;
        }, cancellationToken);

    private static void Index(string folder, Location side, Dictionary<string, Location> files, bool musicOnly, CancellationToken ct)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            // 静默跳过无权访问的目录会把另一侧的文件误报为单侧独有。
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
        };
        foreach (var path in Directory.EnumerateFiles(folder, "*", options))
        {
            ct.ThrowIfCancellationRequested();
            if (AtomicOutputFile.IsTemporaryPath(path) || (musicOnly && !ToolMethod.IsMusicFile(path))) continue;
            string key = Path.GetRelativePath(folder, path);
            files[key] = files.GetValueOrDefault(key) | side;
        }
    }

    private async Task ComparePairAsync(FolderCompareResult row, string source, string target,
        bool hash, bool title, CancellationToken ct)
    {
        bool readingTarget = false;
        try
        {
            if (hash)
            {
                row.SourceDetail = await HashAsync(source, ct).ConfigureAwait(false);
                readingTarget = true;
                row.TargetDetail = await HashAsync(target, ct).ConfigureAwait(false);
                if (row.SourceDetail != row.TargetDetail)
                {
                    row.State = CompareState.Different;
                    return;
                }
            }
            if (title && ToolMethod.IsMusicFile(source))
            {
                ct.ThrowIfCancellationRequested();
                readingTarget = false;
                row.SourceDetail = ExtractMusicTitle(source);
                ct.ThrowIfCancellationRequested();
                readingTarget = true;
                row.TargetDetail = ExtractMusicTitle(target);
                if (!string.Equals(row.SourceDetail, row.TargetDetail, StringComparison.OrdinalIgnoreCase))
                {
                    row.State = CompareState.Different;
                    return;
                }
            }
            row.State = CompareState.Match;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            logger.LogWarning(ex, "无法比较文件 {File}", row.RelativePath);
            if (readingTarget) row.TargetDetail = ex.Message;
            else row.SourceDetail = ex.Message;
            row.State = CompareState.Error;
        }
    }

    private static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
    }

    private static string ExtractMusicTitle(string filePath)
    {
        // ATL 的路径构造函数会把打开失败视作无标签。先取得可读句柄，
        // 只有可读且确实没有标题的文件才允许退回到文件名。
        using var input = File.OpenRead(filePath);
        string title = new ATL.Track(input, Path.GetExtension(filePath)).Title;
        return string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(filePath) : title;
    }
}
