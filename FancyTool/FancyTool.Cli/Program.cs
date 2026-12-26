using System.Reflection;
using System.Text;
using System.Text.Json;
using FancyToolAva.Cli.Commands;
using FancyToolAva.Services;
using Serilog;

namespace FancyToolAva.Cli;

public static class Program
{
    public static Task<int> Main(string[] args) => RunAsync(args, CancellationToken.None);

    public static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch (IOException) { }
        CliContext.ResolveLanguage(args, out bool zh);
        // 解析失败时也遵循用户请求的错误输出格式。
        bool json = args.Any(a => a.Equals("--json", StringComparison.OrdinalIgnoreCase) ||
            a.StartsWith("--json=", StringComparison.OrdinalIgnoreCase) && CliArgs.IsTrue(a[7..]));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        string? command = null;
        try
        {
            var (group, spec, help, tokens) = LocateCommand(args, zh);
            command = spec?.Path;
            CliArgs parsed = CliArgs.Parse(tokens, spec is null
                ? CommandCatalog.GlobalOptions
                : spec.Options.Concat(CommandCatalog.GlobalOptions), zh);
            json = parsed.GetBool("--json");
            if (parsed.GetBool("--version"))
            {
                string version = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                                 ?? typeof(Program).Assembly.GetName().Version?.ToString() ?? "1.1.0";
                Console.Out.WriteLine($"{CommandCatalog.ToolName} {version}");
                return 0;
            }
            if (spec is null || help || parsed.GetBool("--help"))
            {
                Console.Out.Write(spec is null
                    ? CommandCatalog.RenderRootHelp(zh, group)
                    : CommandCatalog.RenderCommandHelp(spec.Path, zh));
                return 0;
            }

            Console.CancelKeyPress += OnCancel;
            if (spec.Group != "skill" && !await CliLicenseGate.EnsureAsync(zh).ConfigureAwait(false))
                return 3;
            cts.Token.ThrowIfCancellationRequested();
            LocalizationRegistry.Provider = new CliLocalizationProvider(zh);
            InitializeLogging();

            using var context = new CliContext
            {
                Args = parsed,
                Json = json,
                Quiet = parsed.GetBool("--quiet"),
                Zh = zh,
                CancellationToken = cts.Token,
            };
            return await CliHandlers.Map[spec.Path](context).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Console.Error.WriteLine(zh ? "已取消。" : "Cancelled.");
            return 130;
        }
        catch (CliUsageException ex)
        {
            WriteError(ex.Message);
            return 2;
        }
        catch (FileNotFoundException ex)
        {
            WriteError((zh ? "找不到文件: " : "File not found: ") + (ex.FileName ?? ex.Message));
            return 1;
        }
        catch (Exception ex)
        {
            WriteError(ex.Message);
            Log.Error(ex, "CLI command failed: {Command}", command);
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= OnCancel;
            await Log.CloseAndFlushAsync().ConfigureAwait(false);
        }

        void WriteError(string message)
        {
            if (json) Console.Out.WriteLine(JsonSerializer.Serialize(new { error = message }, CliContext.JsonLineOptions));
            else Console.Error.WriteLine((zh ? "错误: " : "Error: ") + message);
        }

        void OnCancel(object? sender, ConsoleCancelEventArgs e)
        {
            if (cts.IsCancellationRequested) return;
            e.Cancel = true;
            Console.Error.WriteLine(zh ? "正在取消…" : "Cancelling…");
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
            catch (AggregateException ex) { Log.Warning(ex, "CLI cancellation handler failed"); }
        }
    }

    /// <summary>只移除实际命令位置，保留全部选项。全局选项可位于命令之前或命令组之后。</summary>
    private static (string? Group, CliCommandSpec? Spec, bool Help, List<string> Tokens) LocateCommand(string[] args, bool zh)
    {
        string? group = null;
        CliCommandSpec? spec = null;
        bool help = false;
        var tokens = new List<string>(args.Length);
        for (int i = 0; i < args.Length; i++)
        {
            string token = args[i];
            if (spec is not null)
            {
                tokens.Add(token);
                continue;
            }

            if (token.StartsWith('-'))
            {
                tokens.Add(token);
                if ((token.Equals("--lang", StringComparison.OrdinalIgnoreCase) ||
                     token.Equals("-lang", StringComparison.OrdinalIgnoreCase)) && i + 1 < args.Length)
                    tokens.Add(args[++i]);
                continue;
            }

            if (group is null)
            {
                if (!help && token.Equals("help", StringComparison.OrdinalIgnoreCase))
                {
                    help = true;
                    continue;
                }
                if (!CommandCatalog.IsGroup(token))
                    throw new CliUsageException(zh ? $"未知命令组 {token}。" : $"Unknown command group {token}.");
                group = token;
            }
            else
            {
                string path = group + " " + token;
                spec = CommandCatalog.Find(path) ??
                    throw new CliUsageException(zh ? $"未知命令 {path}。" : $"Unknown command {path}.");
            }
        }
        return (group, spec, help, tokens);
    }

    // 散列、Base64 等常用无界面命令不需要读取和展开整份 GUI 语言包。
    private sealed class CliLocalizationProvider(bool zh) : ILocalizationProvider
    {
        private readonly Lazy<JsonLocalizationProvider> _provider =
            new(() => new JsonLocalizationProvider(System.Globalization.CultureInfo.GetCultureInfo(zh ? "zh-CN" : "en-US")));

        public string? GetString(string key) => _provider.Value.GetString(key);
    }

    private static void InitializeLogging()
    {
        try
        {
            string directory = Path.Combine(AppPaths.DataDirectory, "logs");
            Directory.CreateDirectory(directory);
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Warning()
                .WriteTo.File(
                    Path.Combine(directory, "cli-.log"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 7,
                    shared: true,
                    outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
                .CreateLogger();
        }
        catch
        {
            Log.Logger = new LoggerConfiguration().CreateLogger();
        }
    }
}
