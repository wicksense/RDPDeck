using System.Collections.ObjectModel;
using System.Windows.Input;

namespace RDPDeck.ViewModels;

public sealed class ConnectionSectionViewModel : ObservableObject
{
    private bool _isCollapsed;

    public ConnectionSectionViewModel(
        string sectionId,
        string title,
        string? groupId,
        bool isFavoritesSection,
        bool isRecentSection,
        bool isUngroupedSection,
        bool isCollapsed,
        IEnumerable<ConnectionTileViewModel> tiles,
        Action<ConnectionSectionViewModel> onToggleCollapse)
    {
        SectionId = sectionId;
        Title = title;
        GroupId = groupId;
        IsFavoritesSection = isFavoritesSection;
        IsRecentSection = isRecentSection;
        IsUngroupedSection = isUngroupedSection;
        _isCollapsed = isCollapsed;
        Tiles = new ObservableCollection<ConnectionTileViewModel>(tiles);
        ToggleCollapseCommand = new RelayCommand(() =>
        {
            IsCollapsed = !IsCollapsed;
            onToggleCollapse(this);
        });
    }

    public string SectionId { get; }
    public string Title { get; }
    public string? GroupId { get; }
    public bool IsFavoritesSection { get; }
    public bool IsRecentSection { get; }
    public bool IsUngroupedSection { get; }
    public bool IsUserGroup => !string.IsNullOrEmpty(GroupId);
    public ObservableCollection<ConnectionTileViewModel> Tiles { get; }
    public ICommand ToggleCollapseCommand { get; }

    public int Count => Tiles.Count;
    public string CountLabel => Tiles.Count.ToString();
    public bool IsEmpty => Tiles.Count == 0;

    public bool IsCollapsed
    {
        get => _isCollapsed;
        set
        {
            if (SetProperty(ref _isCollapsed, value))
            {
                OnPropertyChanged(nameof(IsExpanded));
                OnPropertyChanged(nameof(ChevronGlyph));
            }
        }
    }

    public bool IsExpanded => !IsCollapsed;
    public string ChevronGlyph => IsCollapsed ? "▸" : "▾";
}
