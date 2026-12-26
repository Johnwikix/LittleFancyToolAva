using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace CliSmokeTest;

/// <summary>独立子进程覆盖应用启动、命令解析、管道、真实 Core 服务和最终磁盘结果。</summary>
internal static partial class Program
{
    private static string _cli = null!;
    private static string _work = null!;
    private static int _total;
    private static int _failed;

    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 2 || !File.Exists(args[0]))
        {
            Console.Error.WriteLine("用法：CliSmokeTest <fancy-tool 可执行文件> <独立临时目录>");
            return 2;
        }

        _cli = Path.GetFullPath(args[0]);
        _work = Path.GetFullPath(args[1]);
        if (Directory.Exists(_work) && Directory.EnumerateFileSystemEntries(_work).Any())
        {
            Console.Error.WriteLine("请指定空的临时目录。");
            return 2;
        }

        Directory.CreateDirectory(_work);
        await ArgumentTestsAsync();
        await CatalogTestsAsync();
        await DataTestsAsync();
        await FileTestsAsync();
        await IntegrityTestsAsync();
        await MediaTestsAsync();
        await PreferenceTestsAsync();
        await SkillTestsAsync();
        await NetworkTestsAsync();
        await SessionTestsAsync();
        await CancellationTestsAsync();
        await TestAsync("temporary file cleanup", () =>
        {
            string[] leftover = Directory.GetFiles(_work, ".ft-*.tmp*", SearchOption.AllDirectories);
            Check(leftover.Length == 0, $"{leftover.Length} uncommitted files");
            return Task.CompletedTask;
        });
        Console.WriteLine($"total={_total} failures={_failed}");
        return _failed == 0 ? 0 : 1;
    }

    private static string Local(string name) => Path.Combine(_work, name);

    private static async Task TestAsync(string name, Func<Task> test)
    {
        _total++;
        try
        {
            await test();
            Console.WriteLine($"PASS {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"FAIL {name} ({ex.Message})");
        }
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }

    private sealed record Result(int ExitCode, byte[] Output, string Error)
    {
        public string Text => Encoding.UTF8.GetString(Output).TrimEnd('\r', '\n');

        public JsonNode Json
        {
            get
            {
                Check(Output.Length != 0, "no JSON output");
                return JsonNode.Parse(Output) ?? throw new InvalidOperationException("null JSON");
            }
        }

        public void Expect(int code = 0) =>
            Check(code == ExitCode, $"expected exit {code}, got {ExitCode}");
    }

    private static Task<Result> RunAsync(params string[] args) => RunWithInputAsync(null, args);

    private static async Task<Result> RunWithInputAsync(byte[]? stdin, params string[] args)
    {
        var startInfo = new ProcessStartInfo(_cli)
        {
            WorkingDirectory = _work,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.Environment["FANCYTOOL_DATA_DIRECTORY"] = Local("data");
        startInfo.Environment["FANCYTOOL_SKILL_HOME"] = Local("home");
        foreach (string arg in args) startInfo.ArgumentList.Add(arg);
        using Process process = Process.Start(startInfo)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        using var stdout = new MemoryStream();
        try
        {
            Task readOutput = process.StandardOutput.BaseStream.CopyToAsync(stdout, timeout.Token);
            Task<string> readError = process.StandardError.ReadToEndAsync(timeout.Token);
            if (stdin is not null)
                await process.StandardInput.BaseStream.WriteAsync(stdin, timeout.Token);
            process.StandardInput.Close();
            await Task.WhenAll(process.WaitForExitAsync(timeout.Token), readOutput, readError);
            return new Result(process.ExitCode, stdout.ToArray(), await readError);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }
}
