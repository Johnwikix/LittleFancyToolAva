using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FancyToolAva.AudioEnhancement;
using FancyToolAva.Services;
using FancyToolAva.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;

namespace FancyToolAva.Cli;

/// <summary>单个 CLI 调用的执行上下文：参数、输出、取消与按需构建的服务容器。</summary>
public sealed class CliContext : IDisposable, IProgress<double>
{
    private ServiceProvider? _services;
    private readonly DefaultSuperResolutionPreferences _preferences = new();
    private readonly object _progressLock = new();
    private long _lastProgress;

    public required CliArgs Args { get; init; }
    public required bool Json { get; init; }
    public required bool Quiet { get; init; }
    public required bool Zh { get; init; }
    public required CancellationToken CancellationToken { get; init; }

    public bool Force => Args.GetBool("--force");
    public IProgress<double>? ProgressReporter => Quiet || Console.IsErrorRedirected ? null : this;

    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static JsonSerializerOptions JsonLineOptions { get; } = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public T Get<T>() where T : notnull
    {
        _services ??= CliServices.Build(_preferences);
        return _services.GetRequiredService<T>();
    }

    public void Info(string message)
    {
        if (!Quiet) Console.Error.WriteLine(message);
    }

    // 控制台无需向线程池转发每个进度回调。限制刷新频率，完成后不留下排队的旧进度。
    void IProgress<double>.Report(double fraction)
    {
        lock (_progressLock)
        {
            long now = Environment.TickCount64;
            if (fraction < 1 && _lastProgress != 0 && now - _lastProgress < 100) return;
            _lastProgress = now;
            Console.Error.Write($"\r{fraction,7:P1}");
        }
    }

    public void ProgressDone()
    {
        lock (_progressLock)
        {
            if (_lastProgress == 0) return;
            _lastProgress = 0;
            Console.Error.WriteLine();
        }
    }

    public void LoadModelPreferences() => CliPreferences.Load(_preferences, Zh);

    public void WriteResult(string text)
    {
        Console.Out.Write(text);
        if (!text.EndsWith('\n')) Console.Out.WriteLine();
    }

    public void WriteJson(object value) => Console.Out.WriteLine(JsonSerializer.Serialize(value, JsonOptions));

    // 批处理结果可能很大。直接写到 stdout，已提交的加密结果在取消后仍需完整返回。
    public async Task WriteJsonAsync<T>(T value)
    {
        await using Stream output = Console.OpenStandardOutput();
        await JsonSerializer.SerializeAsync(output, value, JsonOptions).ConfigureAwait(false);
        Console.Out.WriteLine();
    }

    public void WriteJsonLine(object value) => Console.Out.WriteLine(JsonSerializer.Serialize(value, JsonLineOptions));

    public void Error(string message) => Console.Error.WriteLine((Zh ? "错误: " : "Error: ") + message);

    public Stream OpenInput()
    {
        if (Args.Get("--text") is { } text)
            return new MemoryStream(Encoding.UTF8.GetBytes(text), writable: false);
        if (Args.Get("--input") is { } path)
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
                FileOptions.SequentialScan | FileOptions.Asynchronous);
        if (Args.GetBool("--stdin")) return Console.OpenStandardInput();
        throw new CliUsageException(Zh ? "需要 -t/--text、-i/--input 或 --stdin。" : "Provide -t/--text, -i/--input, or --stdin.");
    }

    public async Task<string> ReadTextAsync(int? maxChars = null)
    {
        if (Args.Get("--text") is { } text)
        {
            if (text.Length > maxChars) throw TooLarge();
            return text;
        }
        await using Stream input = OpenInput();
        using var reader = new StreamReader(input, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        if (maxChars is null) return await reader.ReadToEndAsync(CancellationToken).ConfigureAwait(false);

        // 受限文本必须边读边检查。来自 stdin 的长流没有 Length，不能等读到内存后再判断。
        var content = new StringBuilder();
        char[] buffer = new char[16384];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), CancellationToken).ConfigureAwait(false)) > 0)
        {
            if (content.Length > maxChars.Value - read) throw TooLarge();
            content.Append(buffer, 0, read);
        }
        return content.ToString();

        InvalidDataException TooLarge() => new(Zh ? $"输入超过 {maxChars} 个字符。" : $"Input exceeds {maxChars} characters.");
    }

    public void PrepareOutput(string path, string? input = null)
    {
        CancellationToken.ThrowIfCancellationRequested();
        string fullPath = Path.GetFullPath(path);
        if ((input ?? Args.Get("--input")) is { } source)
            AtomicOutputFile.EnsureDifferentPaths(source, fullPath);
        if (Args.Get("--key-file") is { } keyPath)
            AtomicOutputFile.EnsureDifferentPaths(keyPath, fullPath);
        if (Directory.Exists(fullPath))
            throw new CliUsageException((Zh ? "输出路径是目录 " : "Output path is a directory: ") + path);
        if (!Force && File.Exists(fullPath))
            throw new CliUsageException((Zh ? "输出已存在，使用 --force 覆盖 " : "Output exists. Use --force to overwrite: ") + path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
    }

    public async Task WriteFileAsync(string path, string content, bool sensitive = false)
    {
        PrepareOutput(path);
        using var output = new AtomicOutputFile(path, privateFile: sensitive);
        await File.WriteAllTextAsync(output.TemporaryPath, content, CancellationToken).ConfigureAwait(false);
        output.Commit(CancellationToken, Force);
    }

    public async Task WriteFileAsync(string path, byte[] content)
    {
        PrepareOutput(path);
        using var output = new AtomicOutputFile(path);
        await File.WriteAllBytesAsync(output.TemporaryPath, content, CancellationToken).ConfigureAwait(false);
        output.Commit(CancellationToken, Force);
    }

    public async Task WriteOutputAsync(string content, string? path, object? jsonResult = null, bool sensitive = false)
    {
        if (path is not null)
        {
            await WriteFileAsync(path, content, sensitive).ConfigureAwait(false);
            if (!Json) Info((Zh ? "已写入 " : "Wrote ") + path);
        }
        if (Json) WriteJson(jsonResult ?? new { result = content, output = path });
        else if (path is null) WriteResult(content);
    }

    public async Task WriteOutputAsync(byte[] content, string? path)
    {
        if (path is null)
        {
            if (!Json) throw new CliUsageException(Zh ? "二进制输出必须使用 -o 指定文件。" : "Binary output requires -o.");
            WriteJson(new { base64 = Convert.ToBase64String(content) });
            return;
        }
        await WriteFileAsync(path, content).ConfigureAwait(false);
        if (Json) WriteJson(new { output = path, bytes = content.Length });
        else Info((Zh ? "已写入 " : "Wrote ") + path);
    }

    public void ReportGeneratedKey(string? key, string? iv, string keyType)
    {
        if (Json || (key is null && iv is null)) return;
        if (Quiet)
            throw new CliUsageException(Zh
                ? "静默加密需同时使用 --json 保存自动生成的密钥或 IV，或显式提供密钥与 IV。"
                : "Use --json to retain generated keys or IVs in quiet mode, or provide both explicitly.");
        string fields = (key is null ? "" : $"key={key} ") + (iv is null ? "" : $"iv={iv} ");
        Info((Zh ? "已自动生成 " : "Generated ") + fields + $"key-type={keyType}");
    }

    public static bool ResolveLanguage(IReadOnlyList<string> args, out bool zh)
    {
        for (int i = 0; i < args.Count; i++)
        {
            string token = args[i];
            string? value = null;
            if (token.Equals("-lang", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("--lang", StringComparison.OrdinalIgnoreCase))
                value = i + 1 < args.Count ? args[i + 1] : null;
            else if (token.StartsWith("--lang=", StringComparison.OrdinalIgnoreCase) ||
                     token.StartsWith("-lang=", StringComparison.OrdinalIgnoreCase))
                value = token[(token.IndexOf('=') + 1)..];
            if (value is null) continue;
            zh = value.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            return true;
        }
        zh = System.Globalization.CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        return false;
    }

    public void Dispose()
    {
        _services?.Dispose();
        _services = null;
    }
}

/// <summary>CLI 的最小 DI 容器：只注册 Core 服务，不构造任何 GUI 类型。</summary>
public static class CliServices
{
    public static ServiceProvider Build(ISuperResolutionPreferences preferences)
    {
        var services = new ServiceCollection();
        services.AddLogging(builder =>
        {
            builder.ClearProviders();
            builder.AddSerilog(Log.Logger, dispose: false);
            builder.SetMinimumLevel(LogLevel.Warning);
        });

        services.AddSingleton<IUiDispatcher>(ImmediateUiDispatcher.Instance);
        services.AddSingleton(preferences);
        services.AddSingleton(_ => new HttpClient { Timeout = TimeSpan.FromMinutes(20) });
        services.AddSingleton<ModelDownloadService>(sp => new ModelDownloadService(
            sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ILogger<ModelDownloadService>>()));

        services.AddSingleton<ISuperResolutionService>(sp => new SuperResolutionService(
            sp.GetRequiredService<ILogger<SuperResolutionService>>(),
            sp.GetRequiredService<ISuperResolutionPreferences>(),
            sp.GetRequiredService<ModelDownloadService>()));
        services.AddSingleton<IVideoSuperResolutionService, VideoSuperResolutionService>();
        services.AddSingleton<IVideoInterpolationService, VideoInterpolationService>();
        services.AddSingleton<IImageConversionService, ImageConversionService>();
        services.AddSingleton<IFfmpegService, FfmpegService>();
        services.AddSingleton<IVideoTranscodeService, VideoTranscodeService>();
        services.AddSingleton<IAudioUpsamplingBackend, ManagedDspUpsamplingBackend>();
        services.AddSingleton<AudioUpsamplingBackendRegistry>();
        services.AddSingleton<IAudioConvertService, AudioConvertService>();
        services.AddSingleton<IFileEncryptionService, FileEncryptionService>();
        services.AddSingleton<IFolderCompareService, FolderCompareService>();
        services.AddTransient<ISerialPortService, SerialPortSession>();
        services.AddSingleton<ISerialPortHub, SerialPortHub>();
        services.AddSingleton<ITcpServerService, TcpServerService>();
        services.AddSingleton<IUdpService, UdpService>();
        services.AddSingleton<TcpLinkTestService>();
        services.AddSingleton<UdpLinkTestService>();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = false, ValidateScopes = false });
    }
}
