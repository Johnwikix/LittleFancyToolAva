using Avalonia.Input;
using FluentAvalonia.UI.Windowing;
using Avalonia.Controls;
using Avalonia.Media;
using FluentAvalonia.UI.Controls;
using Serilog;
using FancyToolAva.Models;
using FancyToolAva.Services;
using FancyToolAva.ViewModels;

namespace FancyToolAva.Views
{
    public partial class MainWindow : FAAppWindow
    {
        private readonly ContentDialogService? _dialogs;

        public MainWindow()
        {
            InitializeComponent();

            if (App.Current is App app && app.TryGetService<NavigationFactory>() is { } navFactory)
            {
                app.TryGetService<IBackdropService>()?.Attach(this, RootLayers);
                _dialogs = app.TryGetService<ContentDialogService>();
                _dialogs?.Attach(this);

                // 工作区复用首次解析的工具，离开页面仅挂起显示工作，退出时统一停止和释放。
                navFactory.Register<HomeViewModel, HomeView>(keepAlive: true);
                navFactory.Register<SymmetricEncryptionViewModel, SymmetricEncryptionView>(keepAlive: true);
                navFactory.Register<AsymmetricEncryptionViewModel, AsymmetricEncryptionView>(keepAlive: true);
                navFactory.Register<HashEncryptionViewModel, HashEncryptionView>(keepAlive: true);
                navFactory.Register<Base64ViewModel, Base64View>(keepAlive: true);
                navFactory.Register<TcpServerViewModel, TcpServerView>(keepAlive: true);
                navFactory.Register<UdpViewModel, UdpView>(keepAlive: true);
                navFactory.Register<SerialPortViewModel, SerialPortView>(keepAlive: true);
                navFactory.Register<SettingsViewModel, SettingsView>(keepAlive: true);
                navFactory.Register<FileEncryptionViewModel, FileEncryptionView>(keepAlive: true);
                navFactory.Register<FolderCompareViewModel, FolderCompareView>(keepAlive: true);
                navFactory.Register<Img2Base64ViewModel, Img2Base64View>(keepAlive: true);
                navFactory.Register<ImageConvertViewModel, ImageConvertView>(keepAlive: true);
                navFactory.Register<VideoTranscodeViewModel, VideoTranscodeView>(keepAlive: true);
                navFactory.Register<AudioConvertViewModel, AudioConvertView>(keepAlive: true);
                FrameView.NavigationPageFactory = navFactory;
            }

            NavigationService.Instance.SetFrame(FrameView, Sidebar);

            Closed += (_, _) => NavigationService.Instance.ClearFrame(FrameView);

            Loaded += (_, _) =>
            {
                if (FrameView.Content == null && DataContext is MainWindowViewModel vm && vm.SelectedPage is PageNavigationItem page)
                {
                    vm.TryNavigate(page);
                }
            };
        }

        private bool _waitingForTools;
        private bool _canClose;

        protected override void OnClosing(WindowClosingEventArgs e)
        {
            base.OnClosing(e);
            if (e.Cancel || _canClose || DataContext is not MainWindowViewModel vm) return;
            if (_waitingForTools)
            {
                e.Cancel = true;
                return;
            }

            _waitingForTools = true;
            Task completion = vm.StopAsync();
            if (completion.IsCompletedSuccessfully)
            {
                _canClose = true;
                return;
            }

            // 继续泵送 UI 消息，让异步收尾、进度回调和原生调用有机会真正结束。
            e.Cancel = true;
            RootLayers.IsEnabled = false;
            _ = CloseWhenStoppedAsync(completion);
        }

        private async Task CloseWhenStoppedAsync(Task completion)
        {
            await Task.Yield();
            try { await completion; }
            catch (Exception ex) { Log.Warning(ex, "等待后台任务退出失败"); }
            _canClose = true;
            try { Close(); }
            catch (Exception ex)
            {
                RootLayers.IsEnabled = true;
                Log.Error(ex, "关闭主窗口失败");
            }
        }

        protected override void OnApplyTemplate(Avalonia.Controls.Primitives.TemplateAppliedEventArgs e)
        {
            base.OnApplyTemplate(e);
            TitleBar.ExtendsContentIntoTitleBar = true;
            TitleBar.Height = 48;
        }

        internal async Task ShowLicensePromptAsync(ILicenseService license)
        {
            if (DataContext is not MainWindowViewModel vm || license.CanUseApplication || !IsVisible) return;
            var dialog = new FAContentDialog
            {
                Title = vm.License.TitleText,
                Content = new TextBlock
                {
                    Text = vm.License.StatusText,
                    TextWrapping = TextWrapping.Wrap,
                    MaxWidth = 480
                },
                PrimaryButtonText = vm.License.ShowPurchase ? LocalizationRegistry.Get("License.Purchase") : string.Empty,
                CloseButtonText = LocalizationRegistry.Get("Common.Button_Close"),
                DefaultButton = FAContentDialogButton.Primary
            };
            void OnLicenseChanged()
            {
                if (license.CanUseApplication) dialog.Hide();
            }
            license.StateChanged += OnLicenseChanged;
            try
            {
                if (_dialogs != null && await _dialogs.ShowAsync(dialog, () => !license.CanUseApplication) ==
                    FAContentDialogResult.Primary && !vm.IsStopping && !license.CanUseApplication)
                    await vm.License.PurchaseCommand.ExecuteAsync(null);
            }
            catch (Exception ex) { Log.Warning(ex, "显示购买提示失败，工具保持锁定"); }
            finally { license.StateChanged -= OnLicenseChanged; }
        }

        private void AppTitleBar_OnPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                BeginMoveDrag(e);
            }
        }
    }
}
