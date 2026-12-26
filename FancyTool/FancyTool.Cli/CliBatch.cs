using FancyToolAva.Utils;

namespace FancyToolAva.Cli;

/// <summary>文件、图片、视频、音频共用的输入展开、命名和结果汇总。实际写入由各服务原子提交。</summary>
internal sealed class CliBatch
{
    private readonly CliContext _ctx;
    private readonly IReadOnlyList<string> _inputs;
    private readonly IReadOnlySet<string>? _extensions;
    private readonly string? _directory;
    private readonly bool _isBatch;
    private readonly OutputPathPlanner _planner = new();

    private sealed record Source(string Input, string? Root = null, string? Error = null);
    private sealed record ItemResult(string Input, string? Output, string? Format, bool Success, string? Error);

    public string? Output { get; }

    // 自动命名的目标始终避让已有文件。即使探测后有并发写入，提交也不能覆盖。
    public bool Overwrite => Output is not null && _ctx.Force;

    public CliBatch(CliContext ctx, IReadOnlySet<string>? extensions = null, bool allowImplicitOutput = false)
    {
        _ctx = ctx;
        _extensions = extensions;
        _inputs = ctx.Args.GetAll("--input");
        Output = ctx.Args.Get("--out");
        _directory = ctx.Args.Get("--out-dir");
        if (_inputs.Count == 0)
            throw new CliUsageException(ctx.Zh ? "需要 -i/--input。" : "-i/--input is required.");
        _isBatch = _inputs.Count > 1 || Directory.Exists(_inputs[0]);
        if (_isBatch && _directory is null)
            throw new CliUsageException(ctx.Zh ? "批量或目录输入需要 --out-dir。" : "Batch or directory input requires --out-dir.");
        if (Output is null && _directory is null && !allowImplicitOutput)
            throw new CliUsageException(ctx.Zh ? "需要 -o/--out 或 --out-dir。" : "-o/--out or --out-dir is required.");
    }

    public async Task<int> RunAsync(
        Func<string, string> outputName,
        Func<string, string, IProgress<double>?, Task> process,
        string? format = null,
        string? key = null, string? iv = null, string? keyType = null)
    {
        int failed = 0;
        List<ItemResult>? results = _ctx.Json ? [] : null;
        try
        {
            // 先固定本次输入集合，避免递归扫描遇到本轮新写出的文件。
            List<Source> sources = ExpandSources();
            foreach (Source source in sources)
            {
                _ctx.CancellationToken.ThrowIfCancellationRequested();
                ItemResult item = await RunOneAsync(source, outputName, process, format).ConfigureAwait(false);
                results?.Add(item);
                if (!item.Success)
                {
                    failed++;
                    if (!_ctx.Json) _ctx.Error($"{item.Input} - {item.Error}");
                }
                else if (!_ctx.Json)
                {
                    _ctx.WriteResult(item.Output!);
                }
            }
        }
        catch (OperationCanceledException) when (_ctx.CancellationToken.IsCancellationRequested)
        {
            // 已成功提交的加密文件必须能取回其自动生成的解密材料。
            if (results is not null)
                await _ctx.WriteJsonAsync(new { cancelled = true, key, iv, keyType, failed, results }).ConfigureAwait(false);
            throw;
        }

        if (results is { Count: 1 } && !_isBatch)
        {
            var item = results[0];
            _ctx.WriteJson(new { item.Input, item.Output, item.Format, item.Success, item.Error, key, iv, keyType });
        }
        else if (results is not null)
        {
            await _ctx.WriteJsonAsync(new { key, iv, keyType, failed, results }).ConfigureAwait(false);
        }
        return failed == 0 ? 0 : 1;
    }

    private List<Source> ExpandSources()
    {
        var sources = new List<Source>(_inputs.Count);
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        string? outputRoot = _directory is null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(_directory));
        string? keyFile = _ctx.Args.Get("--key-file") is { } key ? Path.GetFullPath(key) : null;
        foreach (string input in _inputs)
        {
            _ctx.CancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(input))
            {
                string? error = File.Exists(input) ? null : (_ctx.Zh ? "找不到文件 " : "File not found: ") + input;
                sources.Add(new Source(input, Error: error));
                continue;
            }
            try
            {
                // 重跑时不递归处理已有的输出目录，也不把批次使用的密钥文件当作输入。
                int start = sources.Count;
                var matches = BatchFileScanner.Scan([Path.GetFullPath(input)], Accept, new HashSet<string>(comparer),
                    _ctx.CancellationToken, path => !comparer.Equals(path, outputRoot),
                    (path, error) => sources.Add(new Source(path, Error: error.Message)));
                if (matches.Count == 0 && sources.Count == start)
                    sources.Add(new Source(input, Error: _ctx.Zh ? "目录中没有可处理的文件。" : "No matching files in directory."));
                else
                    foreach (var match in matches) sources.Add(new Source(match.File, match.Root));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                sources.Add(new Source(input, Error: ex.Message));
            }
        }
        return sources;

        bool Accept(string path) => !comparer.Equals(path, keyFile) &&
            (_extensions is null || _extensions.Contains(Path.GetExtension(path)));
    }

    private async Task<ItemResult> RunOneAsync(Source source, Func<string, string> outputName,
        Func<string, string, IProgress<double>?, Task> process, string? format)
    {
        if (source.Error is not null) return new(source.Input, Output, format, false, source.Error);
        string? output = Output;
        try
        {
            if (output is null)
            {
                string folder = _directory is not null
                    ? OutputPathPlanner.ResolveOutputDir(_directory, source.Input, source.Root)
                    : Path.GetDirectoryName(source.Input) ?? ".";
                string name = outputName(Path.GetFileName(source.Input));
                output = _planner.PlanUniquePath(folder.Length == 0 ? "." : folder,
                    Path.GetFileNameWithoutExtension(name), Path.GetExtension(name), false, _ctx.CancellationToken);
            }
            _ctx.PrepareOutput(output, source.Input);
            await process(Path.GetFullPath(source.Input), Path.GetFullPath(output), _ctx.ProgressReporter).ConfigureAwait(false);
            return new(source.Input, output, format, true, null);
        }
        catch (OperationCanceledException) when (_ctx.CancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return new(source.Input, output, format, false, ex.Message);
        }
        finally
        {
            _ctx.ProgressDone();
        }
    }
}
