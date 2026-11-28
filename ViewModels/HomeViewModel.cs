using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using Boombox.Auth;
using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Boombox.ViewModels;

public sealed partial class HomeViewModel : ObservableObject
{
    private static readonly ConcurrentDictionary<string, IReadOnlyList<Track>> MoodTrackCache = new(StringComparer.Ordinal);

    private readonly AuthSessionManager _authSession;
    private readonly IInnerTubeClient _innerTube;
    private readonly IAudioPlaybackEngine _playbackEngine;
    private readonly ShellViewModel _shell;

    private CancellationTokenSource? _loadCts;
    private Track? _featuredMixTrack;
    private Track? _fallbackHeroTrack;

    public PlayerBarViewModel PlayerBar { get; }

    public ObservableCollection<MoodChipViewModel> Moods { get; } = [];
    public ObservableCollection<TrackItemViewModel> QuickPicks { get; } = [];
    public ObservableCollection<TrackItemViewModel> ReplayItems { get; } = [];

    [ObservableProperty]
    public partial string GreetingTitle { get; set; }

    [ObservableProperty]
    public partial string SelectedMoodLabel { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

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
        PlayerBarViewModel playerBar,
        ShellViewModel shell)
    {
        _authSession = authSession;
        _innerTube = innerTube;
        _playbackEngine = playbackEngine;
        PlayerBar = playerBar;
        _shell = shell;

        GreetingTitle = "안녕하세요";
        SelectedMoodLabel = "전체";
        HeroEyebrow = "추천 트랙 · 바로 시작";
        HeroTitle = "boombox에서 음악을 찾아보세요";
        HeroSubtitle = "상단 검색창이나 아래 빠른 선곡을 클릭해 256kbps Opus로 감상하세요.";
        HeroPrimaryActionLabel = "재생 시작";
        MixTitle = "나만을 위한 오늘의 믹스";
        MixSubtitle = "실시간 추천 트랙 불러오는 중...";

        Moods.Add(new MoodChipViewModel("전체", "아이유 aespa NewJeans", isSelected: true));
        Moods.Add(new MoodChipViewModel("집중", "Lo-Fi hip hop study beats"));
        Moods.Add(new MoodChipViewModel("에너지 충전", "K-Pop dance hits"));
        Moods.Add(new MoodChipViewModel("출퇴근길", "Korean city pop drive"));
        Moods.Add(new MoodChipViewModel("휴식", "Korean acoustic indie chill"));
        Moods.Add(new MoodChipViewModel("운동", "Electronic workout hits"));
        Moods.Add(new MoodChipViewModel("새벽 감성", "백예린 혁오 감성"));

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
        var activeMood = Moods.FirstOrDefault(static m => m.IsSelected) ?? Moods[0];
        await LoadMoodAsync(activeMood);
    }

    public async Task SelectMoodAsync(MoodChipViewModel mood)
    {
        foreach (var item in Moods)
        {
            item.IsSelected = ReferenceEquals(item, mood);
        }

        SelectedMoodLabel = mood.Label;
        await LoadMoodAsync(mood);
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
    private void OpenCurrentMoodSearch()
    {
        var activeMood = Moods.FirstOrDefault(static m => m.IsSelected) ?? Moods[0];
        _shell.SubmitSearch(activeMood.SearchQuery);
    }

    [RelayCommand]
    private async Task PlayFeaturedMixAsync()
    {
        var target = _featuredMixTrack ?? _fallbackHeroTrack;
        if (target is not null)
        {
            await PlayTrackAsync(target);
        }
    }

    [RelayCommand]
    private async Task PlayAllQuickPicksAsync()
    {
        if (QuickPicks.Count > 0)
        {
            await PlayTrackAsync(QuickPicks[0].Track);
        }
    }

    public async Task PlayTrackAsync(Track track)
    {
        try
        {
            await _playbackEngine.PlayTrackAsync(track);
        }
        catch (Exception ex)
        {
            _shell.ShowBanner(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error, "재생 오류", ex.Message);
        }
    }

    private async Task LoadMoodAsync(MoodChipViewModel mood)
    {
        var prev = Interlocked.Exchange(ref _loadCts, null);
        prev?.Cancel();
        prev?.Dispose();

        var cts = new CancellationTokenSource();
        _loadCts = cts;

        if (MoodTrackCache.TryGetValue(mood.Label, out var cached))
        {
            PopulateFromTracks(mood, cached);
            return;
        }

        IsLoading = true;
        try
        {
            var tracks = await _innerTube.SearchSongsAsync(mood.SearchQuery, cts.Token);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            MoodTrackCache[mood.Label] = tracks;
            PopulateFromTracks(mood, tracks);
        }
        catch (OperationCanceledException)
        {
            // Ignore superseded mood switch.
        }
        catch
        {
            // Keep shell responsive if initial home fetch fails.
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                IsLoading = false;
            }
        }
    }

    private void PopulateFromTracks(MoodChipViewModel mood, IReadOnlyList<Track> tracks)
    {
        var playingId = PlayerBar.CurrentTrackVideoId;
        QuickPicks.Clear();
        ReplayItems.Clear();

        foreach (var track in tracks.Take(6))
        {
            QuickPicks.Add(new TrackItemViewModel(track, isPlaying: string.Equals(track.VideoId, playingId, StringComparison.Ordinal)));
        }

        var replaySource = tracks.Count > 6 ? tracks.Skip(6).Take(6) : tracks.Take(6);
        foreach (var track in replaySource)
        {
            ReplayItems.Add(new TrackItemViewModel(track, isPlaying: string.Equals(track.VideoId, playingId, StringComparison.Ordinal)));
        }

        _fallbackHeroTrack = tracks.Count > 0 ? tracks[0] : null;
        _featuredMixTrack = tracks.Count > 1 ? tracks[1] : _fallbackHeroTrack;

        MixTitle = string.Equals(mood.Label, "전체", StringComparison.Ordinal)
            ? "나만을 위한 오늘의 믹스"
            : $"나만을 위한 {mood.Label} 믹스";

        var distinctArtists = tracks
            .Select(static t => t.ArtistsDisplay)
            .Where(static a => !string.IsNullOrWhiteSpace(a))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(3)
            .ToArray();

        MixSubtitle = distinctArtists.Length > 0
            ? $"{string.Join(", ", distinctArtists)} 외 {tracks.Count}곡"
            : $"{tracks.Count}곡 준비됨";
        MixArtworkUrl = _featuredMixTrack?.ThumbnailUrl;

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

        foreach (var item in ReplayItems)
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
