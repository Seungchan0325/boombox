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
    private readonly AuthSessionManager _authSession;
    private readonly IInnerTubeClient _innerTube;
    private readonly IAudioPlaybackEngine _playbackEngine;
    private readonly IQueueService _queueService;
    private readonly ShellViewModel _shell;

    private CancellationTokenSource? _loadCts;
    private Track? _featuredMixTrack;
    private Track? _fallbackHeroTrack;
    private string? _continuationToken;

    public PlayerBarViewModel PlayerBar { get; }

    public ObservableCollection<MoodChipViewModel> Moods { get; } = [];
    public ObservableCollection<TrackItemViewModel> QuickPicks { get; } = [];
    public ObservableCollection<BrowseCardViewModel> ReplayItems { get; } = [];
    public ObservableCollection<BrowseSectionViewModel> ExtraSections { get; } = [];

    [ObservableProperty]
    public partial string GreetingTitle { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingMore { get; set; }

    [ObservableProperty]
    public partial bool HasMore { get; set; }

    [ObservableProperty]
    public partial string QuickPicksTitle { get; set; }

    [ObservableProperty]
    public partial string ReplayTitle { get; set; }

    [ObservableProperty]
    public partial bool HasQuickPicks { get; set; }

    [ObservableProperty]
    public partial bool HasReplayItems { get; set; }

    [ObservableProperty]
    public partial string HeroEyebrow { get; set; }

    [ObservableProperty]
    public partial string HeroTitle { get; set; }

    [ObservableProperty]
    public partial string HeroSubtitle { get; set; }

    [ObservableProperty]
    public partial string? HeroArtworkUrl { get; set; }

    [ObservableProperty]
    public partial string HeroPrimaryActionLabel { get; set; }

    [ObservableProperty]
    public partial string MixTitle { get; set; }

    [ObservableProperty]
    public partial string MixSubtitle { get; set; }

    [ObservableProperty]
    public partial string? MixArtworkUrl { get; set; }

    public HomeViewModel(
        AuthSessionManager authSession,
        IInnerTubeClient innerTube,
        IAudioPlaybackEngine playbackEngine,
        IQueueService queueService,
        PlayerBarViewModel playerBar,
        ShellViewModel shell)
    {
        _authSession = authSession;
        _innerTube = innerTube;
        _playbackEngine = playbackEngine;
        _queueService = queueService;
        PlayerBar = playerBar;
        _shell = shell;

        GreetingTitle = "안녕하세요";
        QuickPicksTitle = "빠른 선곡";
        ReplayTitle = "다시 듣기";
        HeroEyebrow = "추천 트랙 · 바로 시작";
        HeroTitle = "boombox에서 음악을 찾아보세요";
        HeroSubtitle = "YouTube Music 맞춤 홈 피드를 불러오는 중입니다.";
        HeroPrimaryActionLabel = "재생 시작";
        MixTitle = "나만을 위한 오늘의 믹스";
        MixSubtitle = "실시간 피드 불러오는 중...";

        BuildGreeting();
        SyncHeroFromPlayerBar();
        PlayerBar.PropertyChanged += OnPlayerBarPropertyChanged;
    }

    public void Detach()
    {
        PlayerBar.PropertyChanged -= OnPlayerBarPropertyChanged;
        var prev = Interlocked.Exchange(ref _loadCts, null);
        prev?.Cancel();
        prev?.Dispose();
    }

    public async Task EnsureLoadedAsync()
    {
        await LoadHomeFeedAsync(moodParams: null, resetMoods: true);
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
        try
        {
            var page = await _innerTube.GetHomeFeedAsync(continuation: _continuationToken);
            _continuationToken = page.ContinuationToken;
            HasMore = !string.IsNullOrWhiteSpace(_continuationToken);

            foreach (var section in page.Sections)
            {
                ExtraSections.Add(new BrowseSectionViewModel(section, maxItems: 6));
            }
        }
        catch
        {
            HasMore = false;
        }
        finally
        {
            IsLoadingMore = false;
        }
    }

    [RelayCommand]
    private async Task HeroPrimaryActionAsync()
    {
        if (PlayerBar.HasTrack)
        {
            await _playbackEngine.PlayPauseToggleAsync();
            return;
        }

        if (_fallbackHeroTrack is not null)
        {
            await PlayTrackAsync(_fallbackHeroTrack);
        }
    }

    [RelayCommand]
    private void OpenExplore()
    {
        _shell.NavigateTo("explore");
    }

    [RelayCommand]
    private async Task PlayFeaturedMixAsync()
    {
        var tracks = QuickPicks.Select(static q => q.Track).ToList();
        if (tracks.Count > 0)
        {
            await _shell.PlayTracksQueueWithFeedbackAsync(tracks, 0);
            return;
        }

        var target = _featuredMixTrack ?? _fallbackHeroTrack;
        if (target is not null)
        {
            await PlayTrackAsync(target);
        }
    }

    [RelayCommand]
    private async Task PlayAllQuickPicksAsync()
    {
        var tracks = QuickPicks.Select(static q => q.Track).ToList();
        if (tracks.Count > 0)
        {
            await _shell.PlayTracksQueueWithFeedbackAsync(tracks, 0);
        }
    }

    public async Task PlayTrackAsync(Track track)
    {
        var idx = QuickPicks.ToList().FindIndex(t => string.Equals(t.VideoId, track.VideoId, StringComparison.Ordinal));
        if (idx >= 0 && QuickPicks.Count > 1)
        {
            await _shell.PlayTracksQueueWithFeedbackAsync(QuickPicks.Select(static q => q.Track).ToList(), idx);
            return;
        }

        await _shell.PlaySingleTrackWithFeedbackAsync(track, startRadio: true);
    }

    public void OpenCard(BrowseCardViewModel card)
    {
        _shell.OpenBrowseItem(card.Item);
    }

    private async Task LoadHomeFeedAsync(string? moodParams, bool resetMoods)
    {
        var prev = Interlocked.Exchange(ref _loadCts, null);
        prev?.Cancel();
        prev?.Dispose();

        var cts = new CancellationTokenSource();
        _loadCts = cts;

        IsLoading = true;
        try
        {
            var page = await _innerTube.GetHomeFeedAsync(moodParams: moodParams, cancellationToken: cts.Token);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            if (resetMoods || Moods.Count == 0)
            {
                Moods.Clear();
                Moods.Add(new MoodChipViewModel("전체", null, isSelected: string.IsNullOrWhiteSpace(moodParams)));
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
            _shell.ShowBanner(InfoBarSeverity.Warning, "홈 피드 로드 실패", ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                IsLoading = false;
            }
        }
    }

    private void ApplyFeedPage(BrowseFeedPage page)
    {
        var playingId = PlayerBar.CurrentTrackVideoId;
        QuickPicks.Clear();
        ReplayItems.Clear();
        ExtraSections.Clear();

        _continuationToken = page.ContinuationToken;
        HasMore = !string.IsNullOrWhiteSpace(_continuationToken);

        BrowseSection? quickPickSection = null;
        BrowseSection? cardSection = null;

        foreach (var section in page.Sections)
        {
            var trackCount = section.Items.Count(static i => i.Kind == BrowseItemKind.Track && i.Track is not null);
            if (quickPickSection is null && trackCount >= 3)
            {
                quickPickSection = section;
                continue;
            }

            if (cardSection is null && section.Items.Count >= 2)
            {
                cardSection = section;
                continue;
            }

            ExtraSections.Add(new BrowseSectionViewModel(section, maxItems: 6));
        }

        if (quickPickSection is not null)
        {
            QuickPicksTitle = string.IsNullOrWhiteSpace(quickPickSection.Title) ? "빠른 선곡" : quickPickSection.Title;
            foreach (var item in quickPickSection.Items.Where(static i => i.Track is not null).Take(8))
            {
                var track = item.Track!;
                QuickPicks.Add(new TrackItemViewModel(track, isPlaying: string.Equals(track.VideoId, playingId, StringComparison.Ordinal)));
            }
        }

        if (cardSection is not null)
        {
            ReplayTitle = string.IsNullOrWhiteSpace(cardSection.Title) ? "다시 듣기" : cardSection.Title;
            foreach (var item in cardSection.Items.Take(6))
            {
                ReplayItems.Add(new BrowseCardViewModel(item));
            }
        }

        HasQuickPicks = QuickPicks.Count > 0;
        HasReplayItems = ReplayItems.Count > 0;

        _fallbackHeroTrack = QuickPicks.FirstOrDefault()?.Track
            ?? ReplayItems.FirstOrDefault(static r => r.Track is not null)?.Track;
        _featuredMixTrack = QuickPicks.Skip(1).FirstOrDefault()?.Track ?? _fallbackHeroTrack;

        var mixSource = QuickPicks.Select(static q => q.Track).ToList();
        var distinctArtists = mixSource
            .Select(static t => t.ArtistsDisplay)
            .Where(static a => !string.IsNullOrWhiteSpace(a))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(3)
            .ToArray();

        MixTitle = "나만을 위한 오늘의 믹스";
        MixSubtitle = distinctArtists.Length > 0
            ? $"{string.Join(", ", distinctArtists)} 외 {mixSource.Count}곡"
            : (ReplayItems.FirstOrDefault()?.Title ?? "맞춤 추천 준비 완료");
        MixArtworkUrl = _featuredMixTrack?.ThumbnailUrl ?? ReplayItems.FirstOrDefault()?.ThumbnailUrl;

        SyncHeroFromPlayerBar();
    }

    private void OnPlayerBarPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PlayerBarViewModel.CurrentTrackVideoId)
            or nameof(PlayerBarViewModel.IsPlaying)
            or nameof(PlayerBarViewModel.HasTrack)
            or nameof(PlayerBarViewModel.TrackTitle)
            or nameof(PlayerBarViewModel.TrackSubtitle)
            or nameof(PlayerBarViewModel.ArtworkUrl))
        {
            SyncHeroFromPlayerBar();
            SyncPlayingIndicators();
        }
    }

    private void SyncHeroFromPlayerBar()
    {
        if (PlayerBar.HasTrack)
        {
            HeroEyebrow = PlayerBar.IsPlaying ? "이어서 듣기 · 지금 재생 중" : "이어서 듣기 · 일시정지됨";
            HeroTitle = PlayerBar.TrackTitle;
            HeroSubtitle = PlayerBar.TrackSubtitle;
            HeroArtworkUrl = PlayerBar.ArtworkUrl;
            HeroPrimaryActionLabel = UiFormat.PlayPauseLabel(PlayerBar.IsPlaying);
            return;
        }

        if (_fallbackHeroTrack is not null)
        {
            HeroEyebrow = "추천 트랙 · 바로 시작";
            HeroTitle = _fallbackHeroTrack.Title;
            HeroSubtitle = UiFormat.JoinTrackMeta(_fallbackHeroTrack);
            HeroArtworkUrl = _fallbackHeroTrack.ThumbnailUrl;
            HeroPrimaryActionLabel = "바로 재생";
        }
    }

    private void SyncPlayingIndicators()
    {
        var playingId = PlayerBar.CurrentTrackVideoId;
        foreach (var item in QuickPicks)
        {
            item.IsPlaying = string.Equals(item.VideoId, playingId, StringComparison.Ordinal);
        }
    }

    private void BuildGreeting()
    {
        var hour = DateTime.Now.Hour;
        var timeGreeting = hour switch
        {
            >= 5 and < 12 => "좋은 아침이에요",
            >= 12 and < 18 => "좋은 오후예요",
            _ => "좋은 저녁이에요"
        };

        var name = _authSession.Metadata?.AccountName;
        GreetingTitle = !string.IsNullOrWhiteSpace(name)
            ? $"{timeGreeting}, {name}님"
            : timeGreeting;
    }
}
