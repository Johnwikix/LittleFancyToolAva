using Serilog;

namespace FancyToolAva.Utils;

/// <summary>
/// 在目标目录独占预留临时文件，所有写入和关闭成功后才一次性改名。
/// 只清理自己创建的路径，失败、取消和并发任务都不能删除原文件。
/// </summary>
internal sealed class AtomicOutputFile : IDisposable
{
    private readonly string _destinationPath;
    private bool _finished;

    public string TemporaryPath { get; }

    public AtomicOutputFile(string destinationPath, bool privateFile = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        _destinationPath = Path.GetFullPath(destinationPath);
        string directory = Path.GetDirectoryName(_destinationPath)
            ?? throw new ArgumentException(nameof(destinationPath));
        // 部分媒体库根据后缀选择编码器，保留目标扩展名。
        TemporaryPath = Path.Combine(directory, $".ft-{Guid.NewGuid():N}.tmp{Path.GetExtension(_destinationPath)}");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (privateFile && !OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var reservation = new FileStream(TemporaryPath, options);
    }

    // 仅过滤本程序保留的精确形状，普通的 .tmp、.ft- 开头文件仍可参与扫描。
    public static bool IsTemporaryPath(string path)
    {
        ReadOnlySpan<char> name = Path.GetFileName(path.AsSpan());
        if (name.Length < 40 || !name.StartsWith(".ft-", StringComparison.Ordinal)
            || !name[36..40].SequenceEqual(".tmp") || !Guid.TryParseExact(name[4..36], "N", out _))
            return false;
        return name.Length == 40 || (name.Length > 41 && name[40] == '.' && !name[41..].Contains('.'));
    }

    public static void EnsureDifferentPaths(string inputPath, string outputPath)
    {
        if (FilePathIdentity.IsSameFile(inputPath, outputPath))
        {
            throw new IOException(Services.LocalizationRegistry.Get("Common.Msg_SameInputOutput"));
        }
    }

    public void Commit(CancellationToken cancellationToken = default, bool overwrite = true)
    {
        ObjectDisposedException.ThrowIf(_finished, this);
        cancellationToken.ThrowIfCancellationRequested();
        File.Move(TemporaryPath, _destinationPath, overwrite);
        _finished = true;
    }

    /// <summary>模型自修复时，同名文件也可能属于用户。替换失败时保留原件。</summary>
    public string? CommitWithBackup(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_finished, this);
        if (!File.Exists(_destinationPath))
        {
            Commit(ct, overwrite: false);
            return null;
        }
        string backup = $"{_destinationPath}.{Guid.NewGuid():N}.bak";
        ct.ThrowIfCancellationRequested();
        File.Replace(TemporaryPath, _destinationPath, backup);
        _finished = true;
        return backup;
    }

    public void Dispose()
    {
        if (_finished) return;
        _finished = true;
        try
        {
            File.Delete(TemporaryPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "无法清理临时输出 {TemporaryPath}", TemporaryPath);
        }
    }
}
