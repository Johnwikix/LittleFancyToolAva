namespace FancyToolAva.Utils;

/// <summary>
/// 批量转码的输出路径规划：目录镜像 + 批内唯一命名。
/// 路径必须在并行执行前统一规划（串行完成 File.Exists 探测与同名去重），
/// 并行执行期各任务只写自己预分到的路径，杜绝并发同名/临时文件竞态。
/// </summary>
public sealed class OutputPathPlanner
{
    private sealed class DirectoryPlan
    {
        public HashSet<string> Names { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> NextSuffix { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly Dictionary<string, DirectoryPlan> _directories = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>
    /// 指定输出目录时解析单个文件的输出目录：文件夹添加的文件按其相对根目录的路径
    /// 镜像重建子目录；单独添加（无根目录）或已不在根目录下的文件平铺到输出根目录。
    /// </summary>
    public static string ResolveOutputDir(string outputFolder, string filePath, string? rootFolder)
    {
        if (string.IsNullOrEmpty(rootFolder)) return outputFolder;
        string sourceDir = Path.GetDirectoryName(filePath) ?? string.Empty;
        if (sourceDir.Length == 0) return outputFolder;
        string rel = Path.GetRelativePath(rootFolder, sourceDir);
        if (rel.Length == 0 || rel == "." || Path.IsPathRooted(rel) || rel == ".." ||
            rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return outputFolder;
        return Path.Combine(outputFolder, rel);
    }

    /// <summary>
    /// 规划一个批内唯一的输出路径：同名候选按 _1、_2 递增避让批内已占用名字与磁盘上
    /// 已存在的文件（与历史上逐文件执行时的 GetOutputPath 行为一致），并创建目标目录。
    /// </summary>
    public string PlanUniquePath(string folder, string stem, string ext, bool addSuffix,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_directories.TryGetValue(folder, out var plan))
        {
            Directory.CreateDirectory(folder);
            plan = new DirectoryPlan();
            _directories.Add(folder, plan);
        }

        string baseName = addSuffix ? stem + "_output" : stem;
        string original = baseName + ext;
        // 按原始文件名记住上次后缀。仍要检查候选名，批内可能另有名为 x_1 的输入。
        plan.NextSuffix.TryGetValue(original, out int suffix);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string candidate = suffix == 0 ? original : $"{baseName}_{suffix}{ext}";
            if (!plan.Names.Contains(candidate))
            {
                string path = Path.Combine(folder, candidate);
                if (!Path.Exists(path))
                {
                    plan.Names.Add(candidate);
                    if (suffix > 0) plan.NextSuffix[original] = suffix + 1;
                    return path;
                }
            }
            suffix++;
        }
    }
}
