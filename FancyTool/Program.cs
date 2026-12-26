using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using FancyToolAva.Services;
using Serilog;

namespace FancyToolAva;

internal sealed class Program
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(nint hWnd, string text, string caption, uint type);

    [STAThread]
    public static int Main(string[] args)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        ConfigureLogging();
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            var error = e.ExceptionObject as Exception;
            Log.Fatal(error, "Unhandled domain exception (terminating={IsTerminating})", e.IsTerminating);
            ShowFatalError(error);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
            Log.Error(e.Exception, "Unobserved task exception");

        try
        {
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Application startup failed");
            ShowFatalError(ex);
            return 1;
        }
        finally
        {
            // 桌面退出事件先释放服务并保存页面快照，正常和启动异常路径都在这里关闭日志。
            Log.CloseAndFlush();
        }
    }

    private static void ConfigureLogging()
    {
        try
        {
            string directory = Directory.CreateDirectory(Path.Combine(AppPaths.DataDirectory, "logs")).FullName;
            Log.Logger = new LoggerConfiguration()
#if DEBUG
                .MinimumLevel.Debug()
#else
                .MinimumLevel.Information()
#endif
                .WriteTo.File(Path.Combine(directory, "tool-.log"),
                    rollingInterval: RollingInterval.Day, retainedFileCountLimit: 30,
                    fileSizeLimitBytes: 50 * 1024 * 1024, rollOnFileSizeLimit: true, shared: true)
                .CreateLogger();
        }
        catch (Exception ex)
        {
            // 只读日志目录不应使桌面程序在安装全局异常处理之前直接退出。
            Console.Error.WriteLine(ex.Message);
        }
    }

    private static void ShowFatalError(Exception? error)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine(error);
            return;
        }

        try
        {
            // 初始化窗口或本地化框架失败时，仍尝试从同一份语言文件读取错误标题。
            if (LocalizationRegistry.Provider == null)
            {
                try { LocalizationRegistry.Provider = new JsonLocalizationProvider(LocalizationRegistry.ResolveInitialCulture(null)); }
                catch (Exception) { /* 留给下方的应用名兜底。 */ }
            }
            string title = LocalizationRegistry.Get("App.FatalError");
            if (title == "App.FatalError") title = AppDomain.CurrentDomain.FriendlyName;
            string message = error?.Message ?? LocalizationRegistry.Get("App.UnknownError");
            MessageBoxW(0, message == "App.UnknownError" ? title : message, title, 0x00000010u);
        }
        catch (Exception) { Console.Error.WriteLine(error); }
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UsePlatformDetect()
        .WithInterFont()
        .LogToTrace();
}
