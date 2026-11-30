using System.Collections.ObjectModel;
using System.ComponentModel;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;

namespace Boombox.ViewModels;

public sealed partial class ArtistDetailViewModel : ObservableObject
{
    private readonly IInnerTubeClient _innerTube;
    private readonly IInnerTubeWriteClient _writeClient;
    private readonly PlayerBarViewModel _playerBar;
    private readonly ShellViewModel _shell;

    private CancellationTokenSource? _loadCts;
    private ArtistDetail? _detail;

    public ObservableCollection<TrackItemViewModel> TopSongs { get; } = [];
    public ObservableCollection<BrowseSectionViewModel> Sections { get; } = [];

    [ObservableProperty]
    public partial string BrowseId { get; set; }

    [ObservableProperty]
    public partial string Name { get; set; }

    [ObservableProperty]
    public partial string Description { get; set; }

    [ObservableProperty]
    public partial string? BannerUrl { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SubscribeButtonLabel))]
    public partial string SubscriberCountText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SubscribeButtonLabel))]
    public partial bool IsSubscribed { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    // True while loading with nothing on screen yet (first load); drives the skeleton placeholder.
    [ObservableProperty]
    public partial bool IsInitialLoading { get; set; }

    [ObservableProperty]
    public partial bool HasTopSongs { get; set; }

    [ObservableProperty]
    public partial string MonthlyListenersText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DescriptionMaxLines))]
    [NotifyPropertyChangedFor(nameof(DescriptionToggleLabel))]
    public partial bool IsDescriptionExpanded { get; set; }

    [ObservableProperty]
    public partial bool CanShuffle { get; set; }

    [ObservableProperty]
    public partial bool CanStartMix { get; set; }

    [ObservableProperty]
    public partial bool HasAllTopSongs { get; set; }

    public int DescriptionMaxLines => IsDescriptionExpanded ? 0 : 2;
    public string DescriptionToggleLabel => IsDescriptionExpanded ? "간략히" : "더보기";
    public bool CanExpandDescription => Description.Length > 140;

    // "구독 1040만" / "구독 중 1040만", as on YouTube Music.
    public string SubscribeButtonLabel
    {
        get
        {
            var count = SubscriberCountText.Replace("구독자", string.Empty, StringComparison.Ordinal).Replace("명", string.Empty, StringComparison.Ordinal).Trim();
            var label = IsSubscribed ? "구독 중" : "구독";
            return string.IsNullOrEmpty(count) ? label : $"{label} {count}";
        }
    }

    public ArtistDetailViewModel(
        IInnerTubeClient innerTube,
        IInnerTubeWriteClient writeClient,
        PlayerBarViewModel playerBar,
        ShellViewModel shell)
    {
        _innerTube = innerTube;
        _writeClient = writeClient;
        _playerBar = playerBar;
        _shell = shell;

        BrowseId = string.Empty;
        Name = "아티스트";
        Description = string.Empty;
        SubscriberCountText = string.Empty;

        _playerBar.PropertyChanged += OnPlayerBarPropertyChanged;
    }

    public void Detach()
    {
        _playerBar.PropertyChanged -= OnPlayerBarPropertyChanged;
        var prev = Interlocked.Exchange(ref _loadCts, null);
        prev.CancelQuietly();
    }

    /// <summary>Pull-to-refresh: reload this artist page, bypassing the feed cache.</summary>
    public Task RefreshAsync() =>
        string.IsNullOrWhiteSpace(BrowseId) ? Task.CompletedTask : LoadAsync(BrowseId, nameHint: null, bypassCache: true);

    public async Task LoadAsync(string browseId, string? nameHint = null, bool bypassCache = false)
    {
        var prev = Interlocked.Exchange(ref _loadCts, null);
        prev.CancelQuietly();

        var cts = new CancellationTokenSource();
        _loadCts = cts;

        BrowseId = browseId;
        if (!string.IsNullOrWhiteSpace(nameHint))
        {
            Name = nameHint;
        }

        IsLoading = true;
        IsInitialLoading = TopSongs.Count == 0 && Sections.Count == 0;
        try
        {
            var detail = await _innerTube.GetArtistDetailAsync(browseId, bypassCache: bypassCache, cancellationToken: cts.Token);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            _detail = detail;
            Name = detail.Name;
            Description = detail.Description ?? string.Empty;
            BannerUrl = detail.BannerThumbnailUrl;
            SubscriberCountText = detail.SubscriberCountText ?? string.Empty;
            MonthlyListenersText = detail.MonthlyListenerCountText ?? string.Empty;
            IsSubscribed = detail.IsSubscribed;
            IsDescriptionExpanded = false;
            OnPropertyChanged(nameof(CanExpandDescription));
            CanShuffle = !string.IsNullOrWhiteSpace(detail.ShufflePlaylistId);
            CanStartMix = !string.IsNullOrWhiteSpace(detail.RadioPlaylistId);
            HasAllTopSongs = !string.IsNullOrWhiteSpace(detail.TopSongsBrowseId);

            var playingId = _playerBar.CurrentTrackVideoId;
            TopSongs.Clear();
            var idx = 1;
            foreach (var track in detail.TopSongs)
            {
                TopSongs.Add(new TrackItemViewModel(
                    track,
                    isPlaying: string.Equals(track.VideoId, playingId, StringComparison.Ordinal),
                    indexNumber: idx++));
            }

            HasTopSongs = TopSongs.Count > 0;

            Sections.Clear();
            foreach (var section in detail.Sections)
            {
                Sections.Add(new BrowseSectionViewModel(section, maxItems: 24));
            }
        }
        catch (OperationCanceledException)
        {
            // Ignore superseded load.
        }
        catch (Exception ex)
        {
            _shell.ShowBanner(InfoBarSeverity.Error, "아티스트 로드 실패", ex.Message);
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
    private async Task PlayTopSongsAsync()
    {
        if (TopSongs.Count == 0)
        {
            return;
        }

        await _shell.PlayTracksQueueWithFeedbackAsync(TopSongs.Select(static t => t.Track).ToList(), 0, $"{Name} 인기곡");
    }

    [RelayCommand]
    private Task ShuffleAsync()
        => _detail?.ShufflePlaylistId is { Length: > 0 } id
            ? _shell.PlayMixWithFeedbackAsync(id, paramsToken: _detail.ShuffleParams)
            : Task.CompletedTask;

    [RelayCommand]
    private Task StartMixAsync()
        => _detail?.RadioPlaylistId is { Length: > 0 } id
            ? _shell.PlayMixWithFeedbackAsync(id, paramsToken: _detail.RadioParams)
            : Task.CompletedTask;

    [RelayCommand]
    private void CopyLink()
    {
        var id = _detail?.SubscribeChannelId ?? BrowseId;
        if (!string.IsNullOrWhiteSpace(id))
        {
            Boombox.Views.Helpers.LinkClipboard.Copy($"https://music.youtube.com/channel/{Uri.EscapeDataString(id)}");
            _shell.ShowBanner(InfoBarSeverity.Success, "링크 복사됨", $"'{Name}' 링크를 클립보드에 복사했습니다.");
        }
    }

    [RelayCommand]
    private void ToggleDescription() => IsDescriptionExpanded = !IsDescriptionExpanded;

    [RelayCommand]
    private void OpenAllTopSongs()
    {
        if (_detail?.TopSongsBrowseId is { Length: > 0 } id)
        {
            _shell.OpenCollection(id, $"{Name} 인기곡");
        }
    }

    [RelayCommand]
    private async Task ToggleSubscribeAsync()
    {
        if (string.IsNullOrWhiteSpace(BrowseId))
        {
            return;
        }

        var prev = IsSubscribed;
        var next = !prev;
        IsSubscribed = next;

        try
        {
            // The artist page (browseId) and the channel you subscribe to are often different channels.
            await _writeClient.SetArtistSubscriptionAsync(_detail?.SubscribeChannelId ?? BrowseId, next, _detail?.SubscribeParams);
        }
        catch (Exception ex)
        {
            IsSubscribed = prev;
            _shell.ShowBanner(InfoBarSeverity.Error, "구독 변경 실패", ex.Message);
        }
    }

    public async Task PlaySongAsync(TrackItemViewModel item)
    {
        var idx = TopSongs.IndexOf(item);
        if (idx >= 0)
        {
            await _shell.PlayTracksQueueWithFeedbackAsync(TopSongs.Select(static t => t.Track).ToList(), idx, $"{Name} 인기곡");
        }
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

    private void OnPlayerBarPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!string.Equals(e.PropertyName, nameof(PlayerBarViewModel.CurrentTrackVideoId), StringComparison.Ordinal))
        {
            return;
        }

        var playingId = _playerBar.CurrentTrackVideoId;
        foreach (var item in TopSongs)
        {
            item.IsPlaying = string.Equals(item.VideoId, playingId, StringComparison.Ordinal);
        }
    }
}
