using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Torifune.ViewModels;

public sealed partial class VideoListSearchViewModel : ViewModelBase
{
    private string _term = "";
    private ObservableCollection<ManagedVideoItemViewModel>? _matches;

    public VideoListSearchViewModel(ObservableCollection<ManagedVideoItemViewModel> videos)
    {
        Videos = videos;
        Videos.CollectionChanged += OnVideosChanged;
    }

    public ObservableCollection<ManagedVideoItemViewModel> Videos { get; }
    public IReadOnlyList<ManagedVideoItemViewModel> Results => _matches ?? Videos;

    [ObservableProperty]
    private string? _searchText;

    [ObservableProperty]
    private bool _isFuzzy;

    [ObservableProperty]
    private bool _hasNoMatches;

    partial void OnSearchTextChanged(string? value)
    {
        _term = value?.Trim() ?? "";
        Refresh();
    }

    partial void OnIsFuzzyChanged(bool value) => Refresh();

    private void Refresh()
    {
        _matches = _term.Length == 0 ? null : new(Videos.Where(video => Matches(video.FileName)));
        UpdateEmptyState();
        OnPropertyChanged(nameof(Results));
    }

    private void OnVideosChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_matches is not null)
        {
            // Folder loading appends one file at a time; don't rescan the folder for each one.
            if (e.Action != NotifyCollectionChangedAction.Add || e.NewStartingIndex != Videos.Count - 1)
            {
                Refresh();
                return;
            }
            var video = Videos[^1];
            if (Matches(video.FileName))
            {
                _matches.Add(video);
            }
        }
        UpdateEmptyState();
    }

    private void UpdateEmptyState() => HasNoMatches = Videos.Count > 0 && Results.Count == 0;

    private bool Matches(string fileName)
    {
        if (!IsFuzzy)
        {
            return fileName.Contains(_term, StringComparison.OrdinalIgnoreCase);
        }

        var characters = fileName.EnumerateRunes();
        foreach (var wanted in _term.EnumerateRunes())
        {
            var folded = Rune.ToUpperInvariant(wanted);
            do
            {
                if (!characters.MoveNext())
                {
                    return false;
                }
            } while (Rune.ToUpperInvariant(characters.Current) != folded);
        }
        return true;
    }
}
