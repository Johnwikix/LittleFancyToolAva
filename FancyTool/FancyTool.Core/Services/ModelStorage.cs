using System.Security.Cryptography;
using FancyToolAva.Utils;

namespace FancyToolAva.Services;

/// <summary>Coordinates model installation, session creation, and safe directory migration.</summary>
internal static class ModelStorage
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    internal static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static async Task<IDisposable> AcquireAsync(CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        return new Lease();
    }

    internal static IDisposable Acquire(CancellationToken ct)
    {
        Gate.Wait(ct);
        return new Lease();
    }

    private sealed class Lease : IDisposable
    {
        private int _released;
        public void Dispose() { if (Interlocked.Exchange(ref _released, 1) == 0) Gate.Release(); }
    }

    // 自定义位置可以是共享目录。相对路径和清单中的哈希共同标识受管模型。
    private static IEnumerable<(string RelativePath, string Sha256)> ManagedModels()
    {
        foreach (var model in ModelManifest.RealEsrgan)
            yield return (model.FileName, model.Sha256);
        foreach (var model in VideoSrModelCatalog.Models)
        {
            var full = model.FullPrecision;
            yield return (Path.Combine("VideoSr", full.FileName), full.Sha256);
            if (model.HalfPrecision is { } half)
                yield return (Path.Combine("VideoSr", half.FileName), half.Sha256);
        }
        foreach (var model in VideoInterpolationService.Models)
            yield return (Path.Combine("Interpolation", model.FileName), model.Sha256);
    }

    private static bool IsNested(string parent, string child)
    {
        string relative = Path.GetRelativePath(parent, child);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static void RejectLinks(string path)
    {
        // 相同目录可经联接或符号链接出现两次。清理旧目录时必须避免删除唯一的物理副本。
        for (string? current = path; current != null; current = Path.GetDirectoryName(current))
        {
            if (Path.Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException(LocalizationRegistry.Get("Settings.Msg_ModelLink", current));
        }
    }

    /// <summary>验证副本后由调用方持久化偏好，再移除原文件。</summary>
    internal static List<(string Source, string Target, byte[] Hash)> PrepareMigration(string source, string target)
    {
        source = AppPaths.ResolveModelsDirectory(source);
        target = AppPaths.ResolveModelsDirectory(target);
        if (!string.Equals(source, target, PathComparison))
        {
            if (IsNested(source, target) || IsNested(target, source))
                throw new IOException(LocalizationRegistry.Get("Settings.Msg_ModelOverlap"));
            RejectLinks(source);
            RejectLinks(target);
        }
        Directory.CreateDirectory(target);
        using (var probe = new FileStream(Path.Combine(target, ".fancytool-write-" + Guid.NewGuid().ToString("N")),
                   FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
        var copied = new List<(string, string, byte[])>();
        if (string.Equals(source, target, PathComparison)) return copied;
        if (!Directory.Exists(source)) return copied;

        foreach (var (relative, sha256) in ManagedModels())
        {
            string file = Path.Combine(source, relative);
            if (!File.Exists(file)) continue;
            RejectLinks(file);
            using var input = File.OpenRead(file);
            byte[] hash = Convert.FromHexString(sha256);
            // 同名的个人文件、未完成下载和其他版本留在原目录。只有确认归属后才触碰目标路径。
            if (!hash.AsSpan().SequenceEqual(SHA256.HashData(input))) continue;

            string destination = Path.Combine(target, relative);
            RejectLinks(destination);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (File.Exists(destination))
            {
                using var existing = File.OpenRead(destination);
                if (!hash.AsSpan().SequenceEqual(SHA256.HashData(existing)))
                    throw new IOException(LocalizationRegistry.Get("Settings.Msg_ModelConflict", destination));
            }
            else
            {
                using var temporary = new AtomicOutputFile(destination);
                input.Position = 0;
                using (var output = new FileStream(temporary.TemporaryPath, FileMode.Truncate, FileAccess.ReadWrite, FileShare.None))
                {
                    input.CopyTo(output);
                    output.Position = 0;
                    if (!hash.AsSpan().SequenceEqual(SHA256.HashData(output)))
                        throw new IOException(LocalizationRegistry.Get("Settings.Msg_ModelVerify", destination));
                }
                temporary.Commit(overwrite: false);
            }
            copied.Add((file, destination, hash));
        }
        return copied;
    }

    /// <summary>Removes verified originals after commit, retaining files still held by active native sessions.</summary>
    internal static void RemoveOriginals(List<(string Source, string Target, byte[] Hash)> copied)
    {
        foreach (var file in copied)
        {
            try
            {
                RejectLinks(file.Source);
                RejectLinks(file.Target);
                // 持久化设置期间文件可能被替换。保留目标只读句柄至清理结束，最后再核对源文件。
                using var target = File.OpenRead(file.Target);
                if (!file.Hash.AsSpan().SequenceEqual(SHA256.HashData(target))) continue;
                using (var source = File.OpenRead(file.Source))
                {
                    if (!file.Hash.AsSpan().SequenceEqual(SHA256.HashData(source))) continue;
                }
                File.Delete(file.Source);
            }
            catch (IOException ex) { Serilog.Log.Warning(ex, "Retaining model in previous folder: {Path}", file.Source); }
            catch (UnauthorizedAccessException ex) { Serilog.Log.Warning(ex, "Retaining model in previous folder: {Path}", file.Source); }
        }
    }
}
