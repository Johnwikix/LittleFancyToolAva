using Avalonia.Styling;
using CommunityToolkit.Mvvm.ComponentModel;
using FancyToolAva.Services;

namespace FancyToolAva.Models
{
    public enum ThemeMode
    {
        System = 0,
        Light = 1,
        Dark = 2
    }

    public partial class AppPreferences : ObservableObject, ISuperResolutionPreferences
    {
        public int ThemeIndex
        {
            get;
            set => SetProperty(ref field, value is >= 0 and <= (int)ThemeMode.Dark ? value : (int)ThemeMode.System);
        } = (int)ThemeMode.System;

        public ThemeVariant ToAvalonia() => ThemeIndex switch
        {
            (int)ThemeMode.Light => ThemeVariant.Light,
            (int)ThemeMode.Dark => ThemeVariant.Dark,
            _ => ThemeVariant.Default
        };

        public ThemeMode Theme
        {
            get => (ThemeMode)ThemeIndex;
            set => ThemeIndex = (int)value;
        }

        public int BackdropIndex
        {
            get;
            // ComboBox 被禁用/重置时会推送 -1（无选中），不应覆盖用户的选择
            set => SetProperty(ref field, value < 0 ? field : Math.Clamp(value, 0, 4));
        } = (int)BackdropMode.Mica;

        public BackdropMode Backdrop
        {
            get => (BackdropMode)BackdropIndex;
            set => BackdropIndex = (int)value;
        }

        /// <summary>自定义亚克力色调预设索引，0 = 跟随主题。</summary>
        public int AcrylicTintIndex
        {
            get;
            // -1 是 ComboBox 失焦/禁用时的“无选中”哨兵，忽略而非回退 0
            set => SetProperty(ref field, value < 0 ? field : Math.Clamp(value, 0, BackdropService.TintPresetCount - 1));
        } = 0;

        /// <summary>着色层不透明度（0-100）。</summary>
        public int AcrylicTintOpacity
        {
            get;
            set => SetProperty(ref field, Math.Clamp(value, 0, 100));
        } = 50;

        /// <summary>材质层不透明度（0-100）。</summary>
        public int AcrylicMaterialOpacity
        {
            get;
            set => SetProperty(ref field, Math.Clamp(value, 0, 100));
        } = 65;

        private int _connectionTimeoutSec = 5;

        public int ConnectionTimeoutSec
        {
            get => _connectionTimeoutSec;
            set => SetProperty(ref _connectionTimeoutSec, Math.Clamp(value, 1, 30));
        }

        private string _language = LocalizationRegistry.ResolveInitialCulture(null).Name;

        public string Language
        {
            get => _language;
            set => SetProperty(ref _language, LocalizationRegistry.ResolveInitialCulture(value).Name);
        }

        /// <summary>旧版用户第一次加载时按已有内容迁移，新配置默认不保留工具输入。</summary>
        public bool? RememberToolInputs { get => field; set => SetProperty(ref field, value); }

        /// <summary>留空使用默认目录，迁移且保存成功后立即生效。</summary>
        public string ModelStorageDirectory
        {
            get;
            set => SetProperty(ref field, value?.Trim() ?? string.Empty);
        } = string.Empty;

        /// <summary>Gets or sets whether image enhancement prefers Windows ML NPU inference before GPU inference.</summary>
        public bool UseSuperResolutionNpu { get => field; set => SetProperty(ref field, value); } = true;

        public int SuperResolutionTileSizeIndex
        {
            get => field;
            set => SetProperty(ref field, Math.Clamp(value, 0, 3));
        } = 2;

        /// <summary>首次启动时是否已询问过将 CLI 用法安装到本机技能/AGENTS.md。</summary>
        public bool CliSkillPromptCompleted
        {
            get => field;
            set => SetProperty(ref field, value);
        }
    }
}
