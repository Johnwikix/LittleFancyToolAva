using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Lang.Avalonia;
using Lang.Avalonia.Json;
using FancyToolAva.Algorithms;
using FancyToolAva.Algorithms.Encryption;
using FancyToolAva.Models;
using FancyToolAva.Services;
using FancyToolAva.ViewModels;
using FancyToolAva.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;

namespace FancyToolAva
{
    public partial class App : Application
    {
        private AppObserveModel? _appObserveModel;
        private ServiceProvider? _serviceProvider;

        public override void Initialize()
        {
            AvaloniaXamlLoader.Load(this);

            var initial = LocalizationRegistry.ResolveInitialCulture(
                TryReadStoredLanguage());

            I18nManager.Instance.Register(
                new JsonLangPlugin(),
                initial,
                out var error);

            if (!string.IsNullOrWhiteSpace(error))
            {
                Log.Warning("I18n init: {Error}", error);
            }

            LocalizationRegistry.Provider = new LangLocalizationProvider();
            LocalizationStrings.Initialize(initial);
        }

        public static void ForceCultureRefresh()
        {
            var current = I18nManager.Instance.Culture;
            if (current is null) return;
            var temp = current.Name == "zh-CN" ? new CultureInfo("en-US") : new CultureInfo("zh-CN");
            I18nManager.Instance.Culture = temp;
            I18nManager.Instance.Culture = current;
        }

        public T? TryGetService<T>() where T : class
        {
            return _serviceProvider?.GetService<T>();
        }

        public override void OnFrameworkInitializationCompleted()
        {
            var services = new ServiceCollection();
            ConfigureServices(services);
            _serviceProvider = services.BuildServiceProvider();

            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                _appObserveModel = _serviceProvider.GetRequiredService<AppObserveModel>();
                var host = _serviceProvider.GetRequiredService<ApplicationHostService>();
                host.LoadState();
                host.LoadViewStates();

                RequestedThemeVariant = _appObserveModel.Preferences.ToAvalonia();

                var license = _serviceProvider.GetRequiredService<ILicenseService>();
                var window = new MainWindow
                {
                    DataContext = _serviceProvider.GetRequiredService<MainWindowViewModel>(),
                };
                desktop.MainWindow = window;
                var mainViewModel = (MainWindowViewModel)window.DataContext;
                mainViewModel.WorkspaceRevoked += () => _ = LicenseSessionRestarter.RestartAsync(() =>
                {
                    window.IsEnabled = false;
                    window.Hide();
                }, mainViewModel.StopAsync, host.SaveState);

                window.Opened += async (_, _) =>
                {
                    try
                    {
                        await license.InitializeAsync(window.TryGetPlatformHandle()?.Handle ?? 0);
                        if (!window.IsVisible || mainViewModel.IsStopping || _serviceProvider == null) return;
                        if (!license.CanUseApplication) await window.ShowLicensePromptAsync(license);
                        else if (host.HasUnreadableState)
                            _serviceProvider.GetRequiredService<INotificationService>().ShowWarn(
                                LocalizationRegistry.Get("Settings.Msg_UnreadableConfiguration", AppPaths.DataDirectory));
                        else await _serviceProvider.GetRequiredService<CliSkillPromptService>().OfferAsync();
                    }
                    catch (Exception ex) { Log.Warning(ex, "初始化工作区失败"); }
                };
                window.Activated += async (_, _) =>
                {
                    try { await license.RefreshAsync(); }
                    catch (Exception ex) { Log.Warning(ex, "刷新许可状态失败"); }
                };

                desktop.Exit += (_, _) =>
                {
                    bool save = mainViewModel.HasStartedTools;
                    if (save)
                    {
                        try { host.CaptureForShutdown(); }
                        catch (Exception ex) { Log.Warning(ex, "捕获退出前页面状态失败"); }
                    }

                    var provider = _serviceProvider;
                    _serviceProvider = null;
                    try { provider?.Dispose(); }
                    catch (Exception ex) { Log.Warning(ex, "释放应用服务失败"); }

                    // 许可检查未通过时没有打开工作区，保留此前已保存的页面。
                    if (save)
                    {
                        try { host.SaveState(); }
                        catch (Exception ex) { Log.Warning(ex, "保存退出状态失败"); }
                    }
                };
            }

            ForceCultureRefresh();
            LocalizationStrings.Reload();

            base.OnFrameworkInitializationCompleted();
        }

        private static string? TryReadStoredLanguage()
        {
            try
            {
                var path = Path.Combine(AppPaths.DataDirectory, "preferences.json");
                if (!File.Exists(path)) return null;
                if (new FileInfo(path).Length > 5 * 1024 * 1024) return null;
                var json = File.ReadAllText(path);
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("Preferences", out var prefs)
                    && prefs.TryGetProperty("Language", out var lang))
                {
                    return lang.GetString();
                }
            }
            catch
            {
            }
            return null;
        }

        private void ConfigureServices(IServiceCollection services)
        {
            services.AddLogging(builder =>
            {
                builder.ClearProviders();
                builder.AddSerilog(dispose: false);
#if DEBUG
                builder.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.Debug);
#else
                builder.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.Information);
#endif
            });

            services.AddSingleton<AppObserveModel>();
            services.AddSingleton<AppPreferences>(sp => sp.GetRequiredService<AppObserveModel>().Preferences);
            services.AddSingleton<IBackdropService, BackdropService>();
            services.AddSingleton<FileService>();
            services.AddSingleton<IViewStateService, ViewStateService>();
            services.AddSingleton<ApplicationHostService>();
            services.AddSingleton<NavigationFactory>();
            services.AddSingleton<ILicenseService, LicenseService>();
            services.AddSingleton<LicenseViewModel>();

            services.AddKeyedSingleton<IEncryptionSymmetric, AESEncryption>("AES");
            services.AddKeyedSingleton<IEncryptionSymmetric, DESEncryption>("DES");
            services.AddKeyedSingleton<IEncryptionSymmetric, SM4Encryption>("SM4");
            services.AddSingleton<IEncryptionCode, Base64Encryption>();
            services.AddSingleton<IUiDispatcher, AvaloniaUiDispatcher>();
            services.AddSingleton<INotificationService, ContentDialogNotificationService>();
            services.AddSingleton<ContentDialogService>();
            services.AddSingleton<IDialogService>(sp => sp.GetRequiredService<ContentDialogService>());
            services.AddSingleton<CliSkillPromptService>();
            services.AddSingleton<IFileDialogService, FileDialogService>();
            services.AddTransient<ISerialPortService, SerialPortSession>();
            services.AddSingleton<ISerialPortHub, SerialPortHub>();
            // TCP / UDP 会话由 Hub 按需创建，不经根容器解析服务接口。
            services.AddSingleton<ISessionHub<ITcpServerService>>(sp => new SessionHub<ITcpServerService>(
                () => ActivatorUtilities.CreateInstance<TcpServerService>(sp),
                sp.GetRequiredService<ILogger<SessionHub<ITcpServerService>>>()));
            services.AddSingleton<ISessionHub<IUdpService>>(sp => new SessionHub<IUdpService>(
                () => ActivatorUtilities.CreateInstance<UdpService>(sp),
                sp.GetRequiredService<ILogger<SessionHub<IUdpService>>>()));
            services.AddSingleton<TcpLinkTestService>();
            services.AddSingleton<UdpLinkTestService>();
            services.AddSingleton<TerminalTicker>();

            services.AddTransient<MainWindowViewModel>();
            services.AddSingleton<SettingsViewModel>();
            services.AddTransient<SymmetricEncryptionViewModel>();
            services.AddTransient<AsymmetricEncryptionViewModel>();
            services.AddTransient<HashEncryptionViewModel>();
            services.AddTransient<Base64ViewModel>();
            services.AddSingleton<SerialPortViewModel>();
            services.AddSingleton<TcpServerViewModel>();
            services.AddSingleton<UdpViewModel>();

            services.AddSingleton<IFileEncryptionService, FileEncryptionService>();
            services.AddSingleton<IFolderCompareService, FolderCompareService>();
            services.AddHttpClient<ModelDownloadService>();
            services.AddSingleton<IVideoSuperResolutionService, VideoSuperResolutionService>();
            services.AddSingleton<IVideoInterpolationService, VideoInterpolationService>();
            services.AddSingleton<ISuperResolutionService>(sp => new SuperResolutionService(
                sp.GetRequiredService<ILogger<SuperResolutionService>>(),
                sp.GetRequiredService<AppPreferences>(),
                sp.GetRequiredService<ModelDownloadService>()));
            services.AddSingleton<IImageConversionService, ImageConversionService>();

            services.AddSingleton<IFfmpegService, FfmpegService>();
            services.AddSingleton<IVideoTranscodeService, VideoTranscodeService>();
            services.AddSingleton<AudioEnhancement.IAudioUpsamplingBackend, AudioEnhancement.ManagedDspUpsamplingBackend>();
            services.AddSingleton<AudioEnhancement.AudioUpsamplingBackendRegistry>();
            services.AddSingleton<IAudioConvertService, AudioConvertService>();

            services.AddTransient<FileEncryptionViewModel>();
            services.AddTransient<FolderCompareViewModel>();
            services.AddTransient<Img2Base64ViewModel>();
            services.AddTransient<ImageConvertViewModel>();
            services.AddTransient<VideoTranscodeViewModel>();
            services.AddTransient<AudioConvertViewModel>();
        }
    }
}
