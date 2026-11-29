using System.Collections.ObjectModel;
using System.ComponentModel;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;

namespace Boombox.ViewModels;

public sealed partial class ExploreViewModel : ObservableObject
{
    private readonly IInnerTubeClient _innerTube;
    private readonly PlayerBarViewModel _playerBar;
    private readonly ShellViewModel _shell;

    private CancellationTokenSource? _loadCts;

    public ObservableCollection<BrowseCardViewModel> QuickCategories { get; } = [];
    public ObservableCollection<BrowseSectionViewModel> Sections { get; } = [];

    [ObservableProperty]
    public partial string PageTitle { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    // True while loading with nothing on screen yet (first load); drives the skeleton placeholder.
    [ObservableProperty]
    public partial bool IsInitialLoading { get; set; }

    [ObservableProperty]
    public partial bool HasQuickCategories { get; set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; set; }

    public ExploreViewModel(IInnerTubeClient innerTube, PlayerBarViewModel playerBar, ShellViewModel shell)
    {
        _innerTube = innerTube;
        _playerBar = playerBar;
        _shell = shell;
        PageTitle = "탐색";

        // Keep the "now playing" highlight in the shelves current, as on Home.
        _playerBar.PropertyChanged += OnPlayerBarPropertyChanged;
    }

    private void OnPlayerBarPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PlayerBarViewModel.CurrentTrackVideoId))
        {
            var playingId = _playerBar.CurrentTrackVideoId;
            foreach (var section in Sections)
            {
                section.SyncPlayingTrack(playingId);
            }
        }
    }

    private string _lastBrowseId = "FEmusic_explore";
    private string? _lastBrowseParams;
    private string? _lastTitleOverride;

    public void Detach()
    {
        _playerBar.PropertyChanged -= OnPlayerBarPropertyChanged;
        var prev = Interlocked.Exchange(ref _loadCts, null);
        prev.CancelQuietly();
    }

    /// <summary>Pull-to-refresh: reload the current explore / category page, bypassing the feed cache.</summary>
    public Task RefreshAsync() =>
        LoadAsync(_lastBrowseId, _lastBrowseParams, _lastTitleOverride, bypassCache: true);

    public async Task LoadAsync(
        string browseId = "FEmusic_explore",
        string? browseParams = null,
        string? titleOverride = null,
        bool bypassCache = false)
    {
        _lastBrowseId = browseId;
        _lastBrowseParams = browseParams;
        _lastTitleOverride = titleOverride;

        var prev = Interlocked.Exchange(ref _loadCts, null);
        prev.CancelQuietly();

        var cts = new CancellationTokenSource();
        _loadCts = cts;

        PageTitle = !string.IsNullOrWhiteSpace(titleOverride) ? titleOverride : "탐색";
        ErrorMessage = null;
        IsLoading = true;
        IsInitialLoading = Sections.Count == 0 && QuickCategories.Count == 0;

        try
        {
            var page = await _innerTube.GetBrowseFeedAsync(browseId, browseParams, bypassCache: bypassCache, cancellationToken: cts.Token);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            QuickCategories.Clear();
            Sections.Clear();

            var playingId = _playerBar.CurrentTrackVideoId;
            foreach (var section in page.Sections)
            {
                if ((section.Layout == BrowseSectionLayout.CategoryGrid || section.Items.All(static i => i.Kind == BrowseItemKind.Category)) &&
                    QuickCategories.Count == 0)
                {
                    foreach (var cat in section.Items)
                    {
                        QuickCategories.Add(new BrowseCardViewModel(cat));
                    }
                    continue;
                }

                Sections.Add(new BrowseSectionViewModel(section, maxItems: 24, playingVideoId: playingId, maxTrackListItems: 24));
            }

            HasQuickCategories = QuickCategories.Count > 0;
        }
        catch (OperationCanceledException)
        {
            // Ignore superseded load.
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            _shell.ShowBanner(InfoBarSeverity.Error, "탐색 로드 실패", ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                IsLoading = false;
                IsInitialLoading = false;
            }

            Interlocked.CompareExchange(ref _loadCts, null, cts);
            cts.Dispose();
        }
    }

    [RelayCommand]
    private async Task OpenShortcutAsync(string? browseId)
    {
        if (string.IsNullOrWhiteSpace(browseId))
        {
            return;
        }

        var title = browseId switch
        {
            "FEmusic_new_releases" => "새 앨범 및 싱글",
            "FEmusic_charts" => "인기 차트",
            "FEmusic_moods_and_genres" => "분위기 및 장르",
            "FEmusic_history" => "최근 재생 기록",
            _ => "탐색"
        };

        await LoadAsync(browseId, null, title);
    }

    public void OpenCard(BrowseCardViewModel card)
    {
        if (card.Kind == BrowseItemKind.Category && !string.IsNullOrWhiteSpace(card.BrowseId))
        {
            _ = LoadAsync(card.BrowseId, card.BrowseParams, card.Title);
            return;
        }

        _shell.OpenBrowseItem(card.Item);
    }

    public async Task PlayTrackAsync(Track track)
    {
        foreach (var section in Sections)
        {
            if (section.IsTrackList && section.Tracks.Any(t => string.Equals(t.VideoId, track.VideoId, StringComparison.Ordinal)))
            {
                var list = section.Tracks.Select(static t => t.Track).ToList();
                var idx = Math.Max(0, list.FindIndex(t => string.Equals(t.VideoId, track.VideoId, StringComparison.Ordinal)));
                await _shell.PlayTracksQueueWithFeedbackAsync(list, idx);
                return;
            }
        }

        await _shell.PlaySingleTrackWithFeedbackAsync(track, startRadio: true);
    }

    public async Task PlaySectionTracksAsync(BrowseSectionViewModel section)
    {
        var list = section.Tracks.Select(static t => t.Track).ToList();
        if (list.Count > 0)
        {
            await _shell.PlayTracksQueueWithFeedbackAsync(list, 0);
        }
    }

    public void OpenSectionMore(BrowseSectionViewModel section)
    {
        if (!string.IsNullOrWhiteSpace(section.MoreBrowseId))
        {
            _ = LoadAsync(section.MoreBrowseId, section.MoreParams, section.Title);
        }
    }
}
