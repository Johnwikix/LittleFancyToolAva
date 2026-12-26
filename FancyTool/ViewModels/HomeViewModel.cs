using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using FancyToolAva.Models;
using FancyToolAva.Services;
using FluentAvalonia.UI.Controls;

namespace FancyToolAva.ViewModels;

public partial class HomeViewModel : ViewModelBase, IDisposable
{
    private readonly PageNavigationItem _all = new(LocalizationRegistry.Get("Home.All"), FASymbol.Home) { LabelKey = "Home.All" };
    private readonly List<(PageNavigationItem Group, PageNavigationItem Tool)> _index = [];
    public Action<PageNavigationItem>? NavigateToPage { get; set; }
    public ObservableCollection<PageNavigationItem> ToolGroups { get; } = [];
    public IReadOnlyList<PageNavigationItem> Categories { get; }

    public HomeViewModel(IEnumerable<PageNavigationItem> categories)
    {
        foreach (var category in categories)
        {
            category.RefreshLanguage();
            ToolGroups.Add(category);
            foreach (var tool in category.Children) _index.Add((category, tool));
        }
        Categories = [_all, .. ToolGroups];
        SelectedCategory = _all;
    }

    public PageNavigationItem? SelectedCategory
    {
        get;
        set
        {
            if (value != null && SetProperty(ref field, value)) Filter();
        }
    }

    public string Query
    {
        get;
        set { if (SetProperty(ref field, value ?? string.Empty)) Filter(); }
    } = string.Empty;

    public IReadOnlyList<PageNavigationItem> VisibleTools
    {
        get;
        private set => SetProperty(ref field, value);
    } = [];

    public bool HasMatches => VisibleTools.Count > 0;
    public bool HasFilter => Query.Length > 0 || SelectedCategory != _all;

    internal void RefreshLanguage()
    {
        _all.RefreshLanguage();
        Filter();
    }

    private void Filter()
    {
        // 这里只查 13 个工具的导航元数据，不能访问会触发 DI 构造的 Content。
        string query = Query.Trim();
        var matches = new List<PageNavigationItem>(_index.Count);
        foreach (var (group, tool) in _index)
        {
            if (SelectedCategory != _all && SelectedCategory != group) continue;
            if (query.Length == 0 || Contains(group.Label) || Contains(tool.Label) || Contains(tool.TileName) ||
                Contains(tool.Description) || Contains(tool.SearchTerms))
                matches.Add(tool);
        }
        VisibleTools = matches;
        OnPropertyChanged(nameof(HasMatches));
        OnPropertyChanged(nameof(HasFilter));
        OpenFirstCommand.NotifyCanExecuteChanged();

        bool Contains(string term) => term.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    [RelayCommand]
    private void Reset()
    {
        Query = string.Empty;
        SelectedCategory = _all;
    }

    [RelayCommand(CanExecute = nameof(HasMatches))]
    private void OpenFirst()
    {
        if (HasMatches) NavigateToTool(VisibleTools[0]);
    }

    [RelayCommand]
    private void NavigateToTool(PageNavigationItem? item)
    {
        if (item != null) NavigateToPage?.Invoke(item);
    }

    public void Dispose() => NavigateToPage = null;
}
