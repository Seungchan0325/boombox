using System.Collections.ObjectModel;
using System.ComponentModel;
using Boombox.Auth;
using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;

namespace Boombox.ViewModels;

public sealed partial class HomeViewModel : ObservableObject
{
    // PerfLog: the first home feed shown in this process.
    private static int s_perfFeedLogged;

    private readonly AuthSessionManager _authSession;
    private readonly IInnerTubeClient _innerTube;
    private readonly ShellViewModel _shell;

    private CancellationTokenSource? _loadCts;
    private string? _continuationToken;
    private string? _currentMoodParams;

    // Bumped whenever the feed is replaced, so an in-flight "load more" from the previous feed
    // doesn't append its (stale) continuation sections to the new one.
    private int _feedGeneration;

    // Cancelled when the page is left or the feed is reloaded, so a continuation that comes back
    // late neither appends to a hidden page nor re-triggers the next page in the background.
    private CancellationTokenSource? _moreCts;

    public PlayerBarViewModel PlayerBar { get; }

    public ObservableCollection<MoodChipViewModel> Moods { get; } = [];
    public ObservableCollection<BrowseSectionViewModel> Sections { get; } = [];

    [ObservableProperty]
    public partial string GreetingTitle { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    // True while loading with nothing on screen yet (first load); drives the skeleton placeholder.
    // Mood switches and refreshes keep the current sections visible instead.
    [ObservableProperty]
    public partial bool IsInitialLoading { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingMore { get; set; }

    [ObservableProperty]
    public partial bool HasMore { get; set; }

    public HomeViewModel(
        AuthSessionManager authSession,
        IInnerTubeClient innerTube,
        PlayerBarViewModel playerBar,
        ShellViewModel shell)
    {
        _authSession = authSession;
        _innerTube = innerTube;
        PlayerBar = playerBar;
        _shell = shell;

        GreetingTitle = Loc.Get("Home_Hello");

        BuildGreeting();
        PlayerBar.PropertyChanged += OnPlayerBarPropertyChanged;
    }

    public void Detach()
    {
        PlayerBar.PropertyChanged -= OnPlayerBarPropertyChanged;
        var prev = Interlocked.Exchange(ref _loadCts, null);
        prev.CancelQuietly();
        Interlocked.Exchange(ref _moreCts, null).CancelQuietly();
    }

    public async Task EnsureLoadedAsync()
    {
        await LoadHomeFeedAsync(moodParams: null, resetMoods: true);
    }

    /// <summary>Pull-to-refresh: reload the feed for the selected mood, bypassing the feed cache.</summary>
    public async Task RefreshAsync()
    {
        await LoadHomeFeedAsync(_currentMoodParams, resetMoods: false, bypassCache: true);
    }

    public async Task SelectMoodAsync(MoodChipViewModel mood)
    {
        var wasSelected = mood.IsSelected && !string.IsNullOrWhiteSpace(mood.BrowseParams);
        foreach (var item in Moods)
        {
            item.IsSelected = !wasSelected && ReferenceEquals(item, mood);
        }

        var targetParams = wasSelected ? null : mood.BrowseParams;
        if (wasSelected && Moods.Count > 0 && Moods[0].BrowseParams is null)
        {
            Moods[0].IsSelected = true;
        }

        await LoadHomeFeedAsync(moodParams: targetParams, resetMoods: false);
    }

    [RelayCommand]
    private async Task LoadMoreAsync()
    {
        if (IsLoadingMore || string.IsNullOrWhiteSpace(_continuationToken))
        {
            return;
        }

        IsLoadingMore = true;
        var generation = _feedGeneration;
        var requestedToken = _continuationToken;
        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _moreCts, cts).CancelQuietly();
        try
        {
            var page = await _innerTube.GetHomeFeedAsync(continuation: requestedToken, cancellationToken: cts.Token);
            if (generation != _feedGeneration || cts.IsCancellationRequested)
            {
                return;
            }

            // Stop paging when the server returns nothing new or hands back the same token.
            _continuationToken = page.Sections.Count == 0 || page.ContinuationToken == requestedToken
                ? null
                : page.ContinuationToken;
            HasMore = !string.IsNullOrWhiteSpace(_continuationToken);

            var playingId = PlayerBar.CurrentTrackVideoId;
            foreach (var section in page.Sections)
            {
                Sections.Add(new BrowseSectionViewModel(section, maxItems: 24, playingVideoId: playingId));
            }
        }
        catch (OperationCanceledException)
        {
            // Page left or feed reloaded.
        }
        catch
        {
            // Only end paging for the feed this request belonged to.
            if (generation == _feedGeneration)
            {
                HasMore = false;
            }
        }
        finally
        {
            IsLoadingMore = false;
            Interlocked.CompareExchange(ref _moreCts, null, cts);
            cts.Dispose();
        }
    }

    public async Task PlaySectionTracksAsync(BrowseSectionViewModel section, Track? startTrack = null)
    {
        var tracks = section.Tracks.Select(static t => t.Track).ToList();
        if (tracks.Count == 0)
        {
            return;
        }

        int? startIdx = startTrack is not null
            ? Math.Max(0, tracks.FindIndex(t => string.Equals(t.VideoId, startTrack.VideoId, StringComparison.Ordinal)))
            : null;

        await _shell.PlayTracksQueueWithFeedbackAsync(tracks, startIdx);
    }

    public async Task PlayTrackAsync(Track track)
    {
        foreach (var section in Sections)
        {
            if (section.IsTrackList && section.Tracks.Any(t => string.Equals(t.VideoId, track.VideoId, StringComparison.Ordinal)))
            {
                await PlaySectionTracksAsync(section, track);
                return;
            }
        }

        await _shell.PlaySingleTrackWithFeedbackAsync(track, startRadio: true);
    }

    public void OpenCard(BrowseCardViewModel card)
    {
        _shell.OpenBrowseItem(card.Item);
    }

    public void OpenSectionMore(BrowseSectionViewModel section)
    {
        if (!string.IsNullOrWhiteSpace(section.MoreBrowseId))
        {
            _shell.OpenBrowseItem(new BrowseItem(BrowseItemKind.Category, section.Title, BrowseId: section.MoreBrowseId, BrowseParams: section.MoreParams));
        }
    }

    private async Task LoadHomeFeedAsync(string? moodParams, bool resetMoods, bool bypassCache = false)
    {
        _currentMoodParams = moodParams;
        Interlocked.Exchange(ref _moreCts, null).CancelQuietly();
        var prev = Interlocked.Exchange(ref _loadCts, null);
        prev.CancelQuietly();

        var cts = new CancellationTokenSource();
        _loadCts = cts;

        IsLoading = true;
        IsInitialLoading = Sections.Count == 0;
        try
        {
            var page = await _innerTube.GetHomeFeedAsync(moodParams: moodParams, bypassCache: bypassCache, cancellationToken: cts.Token);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            if (resetMoods || Moods.Count == 0)
            {
                Moods.Clear();
                Moods.Add(new MoodChipViewModel(Loc.Get("Common_All"), null, isSelected: string.IsNullOrWhiteSpace(moodParams)));
                foreach (var chip in page.MoodChips.Take(8))
                {
                    Moods.Add(new MoodChipViewModel(chip.Label, chip.Params, chip.IsSelected));
                }
            }

            ApplyFeedPage(page);
        }
        catch (OperationCanceledException)
        {
            // Ignore superseded mood switch.
        }
        catch (Exception ex)
        {
            _shell.ShowBanner(InfoBarSeverity.Warning, Loc.Get("Home_LoadFailedTitle"), ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                IsLoading = false;
                IsInitialLoading = false;
                if (Sections.Count > 0 && PerfLog.IsEnabled && Interlocked.Exchange(ref s_perfFeedLogged, 1) == 0)
                {
                    PerfLog.Write("Start", $"home feed shown +{PerfLog.SinceProcessStart()}ms since process start");
                }
            }

            Interlocked.CompareExchange(ref _loadCts, null, cts);
            cts.Dispose();
        }
    }

    private void ApplyFeedPage(BrowseFeedPage page)
    {
        var playingId = PlayerBar.CurrentTrackVideoId;
        _feedGeneration++;
        Sections.Clear();

        _continuationToken = page.ContinuationToken;
        HasMore = !string.IsNullOrWhiteSpace(_continuationToken);

        foreach (var section in page.Sections)
        {
            Sections.Add(new BrowseSectionViewModel(section, maxItems: 24, playingVideoId: playingId));
        }
    }

    private void OnPlayerBarPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PlayerBarViewModel.CurrentTrackVideoId))
        {
            SyncPlayingIndicators();
        }
    }

    private void SyncPlayingIndicators()
    {
        var playingId = PlayerBar.CurrentTrackVideoId;
        foreach (var section in Sections)
        {
            section.SyncPlayingTrack(playingId);
        }
    }

    private void BuildGreeting()
    {
        var hour = DateTime.Now.Hour;
        var timeGreeting = hour switch
        {
            >= 5 and < 12 => Loc.Get("Home_Morning"),
            >= 12 and < 18 => Loc.Get("Home_Afternoon"),
            _ => Loc.Get("Home_Evening")
        };

        var name = _authSession.Metadata?.AccountName;
        GreetingTitle = !string.IsNullOrWhiteSpace(name)
            ? Loc.Format("Home_GreetingFormat", timeGreeting, name)
            : timeGreeting;
    }
}
