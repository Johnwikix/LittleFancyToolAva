using CommunityToolkit.Mvvm.ComponentModel;
using FluentAvalonia.UI.Controls;
using FancyToolAva.ViewModels;
using FancyToolAva.Services;
using System.Collections.ObjectModel;

namespace FancyToolAva.Models
{
    public partial class PageNavigationItem : ObservableObject
    {
        public PageNavigationItem(string label, FASymbol icon)
        {
            Label = label;
            IconSource = new FASymbolIconSource { Symbol = icon };
        }

        public PageNavigationItem(string label, FASymbol icon, ViewModelBase content)
            : this(label, icon)
        {
            _content = content;
            ContentType = content.GetType();
        }

        internal PageNavigationItem(string label, FASymbol icon, Type type, Func<ViewModelBase> create)
            : this(label, icon)
        {
            ContentType = type;
            _create = create;
        }

        public string Label
        {
            get;
            set => SetProperty(ref field, value);
        } = string.Empty;

        internal string? LabelKey { get; init; }
        internal string? TileId { get; init; }
        internal string SearchTerms { get; init; } = string.Empty;

        public string TileName
        {
            get;
            private set => SetProperty(ref field, value);
        } = string.Empty;

        internal void RefreshLanguage()
        {
            if (LabelKey != null) Label = LocalizationRegistry.Get(LabelKey);
            if (TileId != null)
            {
                TileName = LocalizationRegistry.Get($"Home.Tile_{TileId}_Name");
                Description = LocalizationRegistry.Get($"Home.Tile_{TileId}_Desc");
            }
            foreach (var child in Children) child.RefreshLanguage();
        }

        public string Description
        {
            get;
            set => SetProperty(ref field, value);
        } = string.Empty;

        public FAIconSource IconSource
        {
            get;
            set => SetProperty(ref field, value);
        }

        private ViewModelBase? _content;
        private readonly Func<ViewModelBase>? _create;

        public Type? ContentType { get; }
        public bool IsContentCreated => _content != null;

        // 在 UI 线程首次选中时解析。创建失败不会缓存异常，用户可重试。
        public ViewModelBase? Content => _content ??= _create?.Invoke();

        public ObservableCollection<PageNavigationItem> Children { get; } = new();

    }
}
