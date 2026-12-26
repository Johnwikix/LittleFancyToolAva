using System.Security.Cryptography;
using FancyToolAva.Utils;

namespace FancyToolAva.Services;

/// <summary>
/// 单个配置文件的读取版本。写入方持有目录写锁后再次对比，旧窗口不能用
/// 启动时的快照覆盖其他实例刚刚修改的设置或已经清除的明文输入。
/// </summary>
internal sealed class StateFileRevision(string path)
{
    internal const int MaxBytes = 5 * 1024 * 1024;
    private byte[]? _digest;

    public ReadOnlySpan<byte> Read()
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > MaxBytes)
            throw new InvalidDataException($"配置文件超过读取上限 {path}");
        byte[] bytes = GC.AllocateUninitializedArray<byte>((int)stream.Length);
        stream.ReadExactly(bytes);
        _digest = SHA256.HashData(bytes);
        return bytes.AsSpan().StartsWith("\uFEFF"u8) ? bytes.AsSpan(3) : bytes;
    }

    public void Commit(ReadOnlySpan<byte> json)
    {
        if (json.Length > MaxBytes)
            throw new InvalidDataException($"配置文件超过保存上限 {path}");
        if (!IsCurrent())
            throw new StateFileConflictException(path);

        byte[] next = SHA256.HashData(json);
        if (next.AsSpan().SequenceEqual(_digest)) return;

        using var output = new AtomicOutputFile(path, privateFile: true);
        File.WriteAllBytes(output.TemporaryPath, json);
        output.Commit(overwrite: _digest != null);
        _digest = next;
    }

    // 只改动最新文件中的指定字段。如果原窗口已经过期，不能把新版本号借给旧快照。
    public void TransformLatest(Func<ReadOnlySpan<byte>, byte[]> transform, bool create = false)
    {
        bool exists = File.Exists(path);
        if (!exists && !create) return;
        var latest = new StateFileRevision(path);
        ReadOnlySpan<byte> original = exists ? latest.Read() : default;
        bool owned = latest._digest.AsSpan().SequenceEqual(_digest);
        latest.Commit(transform(original));
        if (owned) _digest = latest._digest;
    }

    private bool IsCurrent()
    {
        if (!File.Exists(path)) return _digest == null;
        if (_digest == null) return false;
        using var stream = File.OpenRead(path);
        if (stream.Length > MaxBytes) return false;
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(stream, digest);
        return digest.SequenceEqual(_digest);
    }
}

internal sealed class StateFileConflictException(string path)
    : IOException(LocalizationRegistry.Get("Settings.Msg_StateConflict", path));
