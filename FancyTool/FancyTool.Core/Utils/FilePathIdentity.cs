using System.Runtime.InteropServices;
#if WINDOWS
using System.Runtime.CompilerServices;
using Microsoft.Win32.SafeHandles;
#endif

namespace FancyToolAva.Utils;

/// <summary>目标已存在时，检查链接、短文件名等不同路径是否指向同一个文件。</summary>
internal static partial class FilePathIdentity
{
    public static bool IsSameFile(string inputPath, string outputPath)
    {
        string input = Path.GetFullPath(inputPath);
        string output = Path.GetFullPath(outputPath);
        if (input == output) return true;

        // 大多数批量输出都是新文件，不需要打开源文件或解析各级目录。
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!File.Exists(output) || !File.Exists(input)) return string.Equals(input, output, comparison);

        return SameIdentity(input, output, directory: false) ??
            string.Equals(ResolveLinks(input), ResolveLinks(output), comparison);
    }

    // 文件夹比较只需检查输出所在目录的祖先，无需逐项打开被比较的全部文件。
    public static bool IsInsideDirectory(string directory, string file)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        string output = Path.GetFullPath(file);
        string relative = Path.GetRelativePath(root, output);
        if (!Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return true;

        string? parent = Path.GetDirectoryName(output);
        if (parent is null || !Directory.Exists(parent)) return false;
        root = ResolveLinks(root, directory: true);
        parent = ResolveLinks(parent, directory: true);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        while (parent is not null)
        {
            if (string.Equals(root, parent, comparison) || SameIdentity(root, parent, directory: true) == true)
                return true;
            parent = Path.GetDirectoryName(parent);
        }
        return false;
    }

    private static bool? SameIdentity(string input, string output, bool directory)
    {
#if WINDOWS
        if (OperatingSystem.IsWindows() &&
            TryGetWindowsId(input, directory, out var a) && TryGetWindowsId(output, directory, out var b))
            return a.VolumeSerial == b.VolumeSerial && a.Id == b.Id;
#else
        if (OperatingSystem.IsLinux() && TryGetLinuxId(input, out var a) && TryGetLinuxId(output, out var b))
            return a.Device == b.Device && a.Inode == b.Inode;
#endif
        return null;
    }

    // 部分网络文件系统不提供文件标识。即使此时也应识别父目录中的符号链接或联接。
    private static string ResolveLinks(string path, bool directory = false)
    {
        string resolved = directory ? path : File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
        string? current = directory ? path : Path.GetDirectoryName(resolved);
        while (current is not null && Path.GetDirectoryName(current) is not null)
        {
            var target = Directory.ResolveLinkTarget(current, returnFinalTarget: true);
            if (target is not null)
            {
                resolved = current == resolved
                    ? target.FullName
                    : Path.Join(target.FullName, Path.GetRelativePath(current, resolved));
                current = target.FullName;
            }
            current = Path.GetDirectoryName(current);
        }
        return resolved;
    }

#if WINDOWS
    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong VolumeSerial;
        public Guid Id;
    }

    private static bool TryGetWindowsId(string path, bool directory, out FileIdInfo id)
    {
        // 只查询元数据，既不读取内容也不要求目标可读。默认跟随链接到实际文件。
        const int fileIdInfo = 18;
        const uint backupSemantics = 0x02000000; // 打开目录句柄时需要此标识。
        id = default;
        using var handle = CreateFile(path, 0, FileShare.ReadWrite | FileShare.Delete, 0, FileMode.Open,
            directory ? backupSemantics : 0, 0);
        return !handle.IsInvalid &&
            GetFileInformationByHandleEx(handle, fileIdInfo, out id, Unsafe.SizeOf<FileIdInfo>()) != 0 &&
            id.Id != Guid.Empty;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string path, uint access, FileShare share, nint security,
        FileMode disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll")]
    private static partial int GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass,
        out FileIdInfo info, int size);
#else
    // Linux UAPI 的 statx 是固定 256 字节，只读取 mask、inode，以及相邻的主次设备号。
    [StructLayout(LayoutKind.Explicit, Size = 0x100)]
    private struct StatxInfo
    {
        [FieldOffset(0x00)] public uint Mask;
        [FieldOffset(0x20)] public ulong Inode;
        [FieldOffset(0x88)] public ulong Device;
    }

    private static bool TryGetLinuxId(string path, out StatxInfo id)
    {
        const int atCurrentWorkingDirectory = -100;
        const uint statxInode = 0x100;
        try
        {
            return Statx(atCurrentWorkingDirectory, path, 0, statxInode, out id) == 0 &&
                (id.Mask & statxInode) != 0 && id.Inode != 0;
        }
        catch (EntryPointNotFoundException)
        {
            id = default;
            return false;
        }
    }

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Statx(int directory, string path, int flags, uint mask, out StatxInfo info);
#endif
}
