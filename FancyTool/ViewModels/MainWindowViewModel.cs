using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using FluentAvalonia.UI.Controls;
using Lang.Avalonia;
using FancyToolAva.Models;
using FancyToolAva.Services;
using Microsoft.Extensions.DependencyInjection;

namespace FancyToolAva.ViewModels
{
    public partial class MainWindowViewModel : ViewModelBase, IDisposable
    {
        public AppObserveModel AppObserveModel { get; }

        private readonly IServiceProvider _serviceProvider;
        private readonly ILicenseService _licenseService;
        private readonly CliSkillPromptService? _skillPrompt;
        private readonly INotificationService? _notifications;
        private HomeViewModel? _home;
        private bool _toolsStarted;
        private bool _revocationRequested;
        private bool _disposed;
        private Task? _stopTask;
        public bool IsStopping { get; private set => SetProperty(ref field, value); }
        public LicenseViewModel License { get; }
        public bool HasStartedTools => _toolsStarted;
        public bool IsWorkspaceEnabled => _toolsStarted && !_revocationRequested && _licenseService.CanUseApplication;
        public event Action? WorkspaceRevoked;

        public ObservableCollection<PageNavigationItem> Pages { get; }

        public ObservableCollection<PageNavigationItem> FooterPages { get; }

        // 首页仍按分类展示。侧栏直接引用同一批工具，避免折叠弹出菜单回收子项后沿用旧的选择索引。
        public IReadOnlyList<PageNavigationItem> NavigationItems
        {
            get;
            private set => SetProperty(ref field, value);
        } = [];

        public object? SelectedPage
        {
            get;
            set
            {
                if (ReferenceEquals(field, value)) return;
                if (value is PageNavigationItem item && !TryNavigate(item))
                {
                    NavigationService.Instance.RestoreSelection(item);
                    return;
                }
                SetProperty(ref field, value);
            }
        }

        public MainWindowViewModel(AppObserveModel appObserveModel, IServiceProvider serviceProvider,
            ILicenseService licenseService, LicenseViewModel license, CliSkillPromptService? skillPrompt = null,
            INotificationService? notifications = null)
        {
            AppObserveModel = appObserveModel;
            _serviceProvider = serviceProvider;
            _licenseService = licenseService;
            _skillPrompt = skillPrompt;
            _notifications = notifications;
            License = license;
            Pages = new ObservableCollection<PageNavigationItem>();
            FooterPages = new ObservableCollection<PageNavigationItem>();
            _licenseService.StateChanged += OnLicenseStateChanged;
            if (_licenseService.CanUseApplication) InitializeTools();
        }

        private void OnLicenseStateChanged()
        {
            if (_disposed || _revocationRequested || IsStopping) return;
            if (_licenseService.CanUseApplication && !_toolsStarted) InitializeTools();
            _revocationRequested = _toolsStarted && !_licenseService.CanUseApplication;
            OnPropertyChanged(nameof(IsWorkspaceEnabled));
            if (_revocationRequested) WorkspaceRevoked?.Invoke();
        }

        private void InitializeTools()
        {
            // 唯一的延迟解析边界：MSIX 初查通过前不能构造工具 VM、启动通信或模型下载。
            var serviceProvider = _serviceProvider;
            FooterPages.Add(new PageNavigationItem(LocalizationRegistry.Get("Nav.Settings"), FASymbol.Setting,
                typeof(SettingsViewModel), () => serviceProvider.GetRequiredService<SettingsViewModel>())
                { LabelKey = "Nav.Settings" });

            var commCategory = BuildCommCategory(serviceProvider);
            var encryptionCategory = BuildEncryptionCategory(serviceProvider);
            var fileCategory = BuildFileCategory(serviceProvider);
            var imageCategory = BuildImageCategory(serviceProvider);
            var videoCategory = BuildVideoCategory(serviceProvider);

            var categories = new PageNavigationItem[]
            {
                commCategory, encryptionCategory, fileCategory, imageCategory, videoCategory,
            };

            var homeVm = _home = new HomeViewModel(categories);
            homeVm.NavigateToPage = item =>
            {
                if (!_disposed && !IsStopping && IsWorkspaceEnabled) SelectedPage = item;
            };

            var homeItem = new PageNavigationItem(LocalizationRegistry.Get("Nav.Home"), FASymbol.Home, homeVm) { LabelKey = "Nav.Home" };
            Pages.Add(homeItem);
            foreach (var cat in categories)
                Pages.Add(cat);

            NavigationItems = [homeItem, .. categories.SelectMany(group => group.Children)];
            SelectedPage = homeItem;

            I18nManager.Instance.CultureChanged += OnCultureChanged;
            _toolsStarted = true;
            OnPropertyChanged(nameof(IsWorkspaceEnabled));
        }

        public Task StopAsync() => _stopTask ??= StopCreatedToolsAsync();

        private Task StopCreatedToolsAsync()
        {
            IsStopping = true;
            // 不得为了退出才创建尚未访问的工具。先向所有工具发出停止请求，再一起等待。
            var running = Pages.SelectMany(category => category.Children).Concat(FooterPages)
                .Where(item => item.IsContentCreated)
                .Select(item => item.Content)
                .OfType<IShutdownParticipant>()
                .Select(StopOneAsync);
            if (_skillPrompt != null) running = running.Prepend(StopOneAsync(_skillPrompt));
            return Task.WhenAll(running);
        }

        private static async Task StopOneAsync(IShutdownParticipant tool)
        {
            try { await tool.StopAsync(); }
            catch (Exception ex) { Serilog.Log.Warning(ex, "停止工具 {Tool} 失败", tool.GetType().Name); }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _licenseService.StateChanged -= OnLicenseStateChanged;
            I18nManager.Instance.CultureChanged -= OnCultureChanged;
            _home?.Dispose();
            WorkspaceRevoked = null;
        }

        private void OnCultureChanged(object? sender, EventArgs e)
        {
            if (_disposed) return;
            foreach (var page in Pages) page.RefreshLanguage();
            foreach (var page in FooterPages) page.RefreshLanguage();
            _home?.RefreshLanguage();
        }

        // 登记时一次指定导航、首页和搜索共用的工具标识。切换语言不依赖分类序号，
        // 也不解析尚未访问的工具。第一次打开后由当前工作区保留输入和队列。
        private static PageNavigationItem Tool<T>(IServiceProvider sp, string id, FASymbol symbol, string terms = "")
            where T : ViewModelBase
        {
            string key = $"Nav.Item_{id}";
            return new PageNavigationItem(LocalizationRegistry.Get(key), symbol, typeof(T), () => sp.GetRequiredService<T>())
            {
                LabelKey = key,
                TileId = id,
                SearchTerms = terms
            };
        }

        private static PageNavigationItem Category(string key, FASymbol symbol) =>
            new(LocalizationRegistry.Get(key), symbol) { LabelKey = key };

        private static PageNavigationItem BuildCommCategory(IServiceProvider sp)
        {
            var category = Category("Nav.Category_Comm", FASymbol.Globe);
            category.Children.Add(Tool<TcpServerViewModel>(sp, "TCP", FASymbol.Link));
            category.Children.Add(Tool<UdpViewModel>(sp, "UDP", FASymbol.Wifi4));
            category.Children.Add(Tool<SerialPortViewModel>(sp, "Serial", FASymbol.Sync, "serial COM UART"));
            return category;
        }

        private static PageNavigationItem BuildEncryptionCategory(IServiceProvider sp)
        {
            var category = Category("Nav.Category_Encrypt", FASymbol.Permissions);
            category.Children.Add(Tool<SymmetricEncryptionViewModel>(sp, "Symmetric", FASymbol.Permissions));
            category.Children.Add(Tool<AsymmetricEncryptionViewModel>(sp, "Asymmetric", FASymbol.ProtectedDocument, "RSA SM2"));
            category.Children.Add(Tool<HashEncryptionViewModel>(sp, "Hash", FASymbol.Tag, "MD5 SHA1 SHA256 SHA384 SHA512 SM3"));
            category.Children.Add(Tool<Base64ViewModel>(sp, "Base64", FASymbol.Code, "UTF8"));
            return category;
        }

        private static PageNavigationItem BuildFileCategory(IServiceProvider sp)
        {
            var category = Category("Nav.Category_File", FASymbol.Document);
            category.Children.Add(Tool<FolderCompareViewModel>(sp, "FolderCompare", FASymbol.MoveToFolder, "folder SHA256"));
            category.Children.Add(Tool<FileEncryptionViewModel>(sp, "FileEncrypt", FASymbol.Document, "file AES"));
            return category;
        }

        private static PageNavigationItem BuildImageCategory(IServiceProvider sp)
        {
            var category = Category("Nav.Category_Image", FASymbol.Image);
            category.Children.Add(Tool<Img2Base64ViewModel>(sp, "Img2Base64", FASymbol.ImageAltText, "image Base64 PNG"));
            category.Children.Add(Tool<ImageConvertViewModel>(sp, "ImageConvert", FASymbol.ImageCopyFilled, "image ICO JPG JPEG PNG BMP TIFF DDS JXL WebP HEIC GIF RealESRGAN SPAN"));
            return category;
        }

        private static PageNavigationItem BuildVideoCategory(IServiceProvider sp)
        {
            var category = Category("Nav.Category_Video", FASymbol.Video);
            category.Children.Add(Tool<VideoTranscodeViewModel>(sp, "VideoTranscode", FASymbol.Video, "video FFmpeg MP4 MKV GIF H264 HEVC AV1"));
            // MusicInfo(E142) 在 FluentAvalonia 内嵌 Symbols 字体中无字形，会渲染成空框，只能用 Audio(E189)
            category.Children.Add(Tool<AudioConvertViewModel>(sp, "AudioTranscode", FASymbol.Audio, "audio MP3 AAC WAV FLAC OPUS"));
            return category;
        }

        internal bool TryNavigate(PageNavigationItem item)
        {
            if (_disposed || IsStopping || !_licenseService.CanUseApplication) return false;
            try
            {
                return item.Content is { } content && NavigationService.Instance.NavigateFromContext(content);
            }
            catch (Exception ex)
            {
                // 失败时仍停留在原页。只记录工具类型，提示中不暴露异常内的路径或输入内容。
                Serilog.Log.Warning(ex, "打开工具 {Tool} 失败", item.ContentType?.Name);
                _notifications?.ShowError(LocalizationRegistry.Get("Common.Msg_OpenToolFailed", item.Label));
                return false;
            }
        }
    }

}
