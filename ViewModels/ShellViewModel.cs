using System.Collections.ObjectModel;
using Boombox.Auth;
using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.Playback;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;

namespace Boombox.ViewModels;

public sealed record CollectionNavigationArgs(string BrowseId, string? TitleHint = null);
public sealed record ArtistNavigationArgs(string BrowseId, string? NameHint = null);
public sealed record BrowseCategoryNavigationArgs(string BrowseId, string? BrowseParams, string Title)
{
    /// <summary>Set by the shell. Kept with the page, so it stays right after back, forward and a tray restore.</summary>
    public AppSection OpenedFrom { get; init; }
}

public sealed partial class ShellViewModel : ObservableObject
{
    private readonly AuthSessionManager _authSession;
    private readonly IInnerTubeClient _innerTube;
    private readonly IInnerTubeWriteClient _writeClient;
    private readonly IAudioPlaybackEngine _playbackEngine;
    private readonly IQueueService _queueService;
    private readonly UiActivityGate _uiGate;
    private readonly PlaybackWarmup _playbackWarmup;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue? _dispatcher;

    private CancellationTokenSource? _suggestCts;
    private bool _playlistsLoaded;

    public PlayerBarViewModel PlayerBar { get; }
    public QueueViewModel Queue { get; }

    public ObservableCollection<SearchSuggestionItem> SearchSuggestions { get; } = [];
    public ObservableCollection<PlaylistSummary> UserPlaylists { get; } = [];

    [ObservableProperty]
    public partial string SelectedNavTag { get; set; }

    [ObservableProperty]
    public partial string SearchQuery { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLyricsPanelActive))]
    [NotifyPropertyChangedFor(nameof(IsQueuePanelActive))]
    [NotifyPropertyChangedFor(nameof(IsRelatedPanelActive))]
    public partial bool IsRightPanelOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLyricsTabSelected))]
    [NotifyPropertyChangedFor(nameof(IsQueueTabSelected))]
    [NotifyPropertyChangedFor(nameof(IsRelatedTabSelected))]
    [NotifyPropertyChangedFor(nameof(IsLyricsPanelActive))]
    [NotifyPropertyChangedFor(nameof(IsQueuePanelActive))]
    [NotifyPropertyChangedFor(nameof(IsRelatedPanelActive))]
    public partial string RightPanelTab { get; set; }

    /// <summary>Full-screen now-playing view (artwork + synced lyrics) over the content area.</summary>
    [ObservableProperty]
    public partial bool IsNowPlayingExpanded { get; set; }

    /// <summary>The Google account photo; null shows the initials.</summary>
    [ObservableProperty]
    public partial string? AccountPhotoUrl { get; set; }

    [ObservableProperty]
    public partial string AccountName { get; set; }

    [ObservableProperty]
    public partial string AccountInitials { get; set; }

    [ObservableProperty]
    public partial string PremiumStatusText { get; set; }

    [ObservableProperty]
    public partial bool IsBannerOpen { get; set; }

    [ObservableProperty]
    public partial string BannerTitle { get; set; }

    [ObservableProperty]
    public partial string BannerMessage { get; set; }

    [ObservableProperty]
    public partial InfoBarSeverity BannerSeverity { get; set; }

    public bool IsLyricsTabSelected => string.Equals(RightPanelTab, "lyrics", StringComparison.Ordinal);
    public bool IsQueueTabSelected => string.Equals(RightPanelTab, "queue", StringComparison.Ordinal);
    public bool IsLyricsPanelActive => IsRightPanelOpen && IsLyricsTabSelected;
    public bool IsQueuePanelActive => IsRightPanelOpen && IsQueueTabSelected;
    public bool IsRelatedTabSelected => string.Equals(RightPanelTab, "related", StringComparison.Ordinal);
    public bool IsRelatedPanelActive => IsRightPanelOpen && IsRelatedTabSelected;

    public ShellViewModel(
        AuthSessionManager authSession,
        IInnerTubeClient innerTube,
        IInnerTubeWriteClient writeClient,
        IAudioPlaybackEngine playbackEngine,
        IQueueService queueService,
        PlayerBarViewModel playerBar,
        QueueViewModel queue,
        AudioOutputDeviceManager outputDevices,
        UiActivityGate uiGate,
        PlaybackWarmup playbackWarmup)
    {
        _uiGate = uiGate;
        _playbackWarmup = playbackWarmup;
        _dispatcher = App.CurrentApp.UiDispatcher;
        _authSession = authSession;
        _innerTube = innerTube;
        _writeClient = writeClient;
        _playbackEngine = playbackEngine;
        _queueService = queueService;
        PlayerBar = playerBar;
        Queue = queue;

        SelectedNavTag = "home";
        SearchQuery = string.Empty;
        RightPanelTab = "queue";
        AccountName = Loc.Get("Common_DefaultAccountName");
        AccountInitials = "B";
        PremiumStatusText = "YouTube Premium";
        BannerTitle = string.Empty;
        BannerMessage = string.Empty;
        BannerSeverity = InfoBarSeverity.Informational;

        PlayerBar.PropertyChanged += OnPlayerBarPropertyChanged;
        outputDevices.PinnedDeviceLost += OnPinnedDeviceLost;
        RefreshAccountSummary();
    }

    private void OnPlayerBarPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(PlayerBarViewModel.ErrorMessage), StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(PlayerBar.ErrorMessage))
        {
            // The player bar already shows the failed track; the message says why (and whether it was skipped).
            var title = PlayerBar.HasTrack
                ? Loc.Format("Playback_ErrorTitleFormat", PlayerBar.TrackTitle)
                : Loc.Get("Playback_ErrorTitle");
            ShowBanner(InfoBarSeverity.Error, title, PlayerBar.ErrorMessage);
        }
    }

    private void OnPinnedDeviceLost(object? sender, AudioDeviceLostInfo info)
    {
        // Background thread. Hidden in the tray there is no banner to show; skip the UI wakeup.
        if (!_uiGate.IsUiActive)
        {
            return;
        }

        var message = Loc.Format(info.PlaybackPaused ? "AudioOutput_LostPausedMessage" : "AudioOutput_LostMessage", info.DeviceName);
        (_dispatcher ?? App.CurrentApp.UiDispatcher)?.TryEnqueue(
            () => ShowBanner(InfoBarSeverity.Warning, Loc.Get("AudioOutput_LostTitle"), message));
    }

    public event EventHandler<(string PageTag, object? Parameter)>? NavigationRequested;
    public event EventHandler? SignedOutRequested;
    public event EventHandler? PlaylistsUpdated;

    public void RefreshAccountSummary()
    {
        var meta = _authSession.Metadata;
        var displayName = !string.IsNullOrWhiteSpace(meta?.AccountName)
            ? meta.AccountName
            : Loc.Get("Common_DefaultAccountName");

        AccountName = displayName;
        AccountInitials = UiFormat.GetInitials(displayName);
        AccountPhotoUrl = meta?.AccountAvatarUrl;

        var verification = _authSession.LastPremiumVerification;
        PremiumStatusText = verification?.Status switch
        {
            PremiumStatus.Active => Loc.Get("Premium_ActiveShort"),
            PremiumStatus.GracePeriodOffline => Loc.Get("Premium_GraceShort"),
            PremiumStatus.NotSubscribed => Loc.Get("Premium_FreeShort"),
            _ => "YouTube Music"
        };
    }

    public async Task InitializeShellDataAsync()
    {
        await _queueService.RestorePersistedStateAsync();

        // Before the playlists: it waits a few seconds and runs in the background anyway, and a
        // slow playlist request shouldn't push it past the user's first click.
        _playbackWarmup.Start();
        await LoadUserPlaylistsAsync(forceRefresh: false);
    }

    public async Task LoadUserPlaylistsAsync(bool forceRefresh = false)
    {
        if (_playlistsLoaded && !forceRefresh)
        {
            return;
        }

        try
        {
            // A refresh follows a change (created, deleted, saved, removed): the cached list is out of date.
            var playlists = await _innerTube.GetLibraryPlaylistsAsync(bypassCache: forceRefresh);
            UserPlaylists.Clear();
            foreach (var pl in playlists)
            {
                UserPlaylists.Add(pl);
            }

            _playlistsLoaded = true;
            PlaylistsUpdated?.Invoke(this, EventArgs.Empty);
        }
        catch
        {
            // Keep shell responsive if sidebar playlist fetch fails.
        }
    }

    public async Task<string?> CreatePlaylistAsync(string title, string? description, string privacyStatus, IReadOnlyList<string>? videoIds = null)
    {
        try
        {
            var newId = await _writeClient.CreatePlaylistAsync(title, description, privacyStatus, videoIds);
            await LoadUserPlaylistsAsync(forceRefresh: true);
            ShowBanner(
                InfoBarSeverity.Success,
                Loc.Get("Playlist_CreatedTitle"),
                videoIds is { Count: > 0 }
                    ? Loc.Format("Playlist_CreatedWithSongsFormat", title)
                    : Loc.Format("Playlist_CreatedFormat", title));
            return newId;
        }
        catch (Exception ex)
        {
            ShowBanner(InfoBarSeverity.Error, Loc.Get("Playlist_CreateFailedTitle"), ex.Message);
            return null;
        }
    }

    public void NavigateTo(string pageTag, object? parameter = null)
    {
        if (pageTag is "home" or "explore" or "library" or "offline" or "settings")
        {
            SelectedNavTag = pageTag;
        }

        NavigationRequested?.Invoke(this, (pageTag, parameter));
    }

    public void OpenCollection(string browseId, string? titleHint = null)
    {
        NavigationRequested?.Invoke(this, ("collection", new CollectionNavigationArgs(browseId, titleHint)));
    }

    public void OpenArtist(string browseId, string? nameHint = null)
    {
        // Library "track artists" use MPLA + channel id, which browses to your saved tracks of that
        // artist rather than the artist page; open the channel itself.
        if (browseId.StartsWith("MPLA", StringComparison.Ordinal) && browseId.Length > 4)
        {
            browseId = browseId[4..];
        }

        NavigationRequested?.Invoke(this, ("artist", new ArtistNavigationArgs(browseId, nameHint)));
    }

    public void OpenBrowseItem(BrowseItem item)
    {
        switch (item.Kind)
        {
            case BrowseItemKind.Mix when !string.IsNullOrWhiteSpace(item.PlaylistId):
                _ = PlayMixWithFeedbackAsync(item.PlaylistId, item.Track?.VideoId, item.WatchParams);
                break;

            case BrowseItemKind.Track when item.Track is not null:
                _ = PlaySingleTrackWithFeedbackAsync(item.Track);
                break;

            case BrowseItemKind.Album when !string.IsNullOrWhiteSpace(item.BrowseId):
            case BrowseItemKind.Playlist when !string.IsNullOrWhiteSpace(item.BrowseId):
                OpenCollection(item.BrowseId, item.Title);
                break;

            case BrowseItemKind.Artist when !string.IsNullOrWhiteSpace(item.BrowseId):
                OpenArtist(item.BrowseId, item.Title);
                break;

            case BrowseItemKind.Category when !string.IsNullOrWhiteSpace(item.BrowseId):
                NavigationRequested?.Invoke(this, ("category", new BrowseCategoryNavigationArgs(item.BrowseId, item.BrowseParams, item.Title)));
                break;
        }
    }

    /// <summary>Plays a card: a track (with radio), a mix, or an album/playlist from its first track.</summary>
    public Task PlayBrowseItemAsync(BrowseItem item, bool shuffle = false) => item.Kind switch
    {
        BrowseItemKind.Mix when !string.IsNullOrWhiteSpace(item.PlaylistId) =>
            PlayMixWithFeedbackAsync(item.PlaylistId, item.Track?.VideoId, item.WatchParams),
        BrowseItemKind.Album or BrowseItemKind.Playlist => PlayCollectionAsync(item, shuffle),
        _ when item.Track is not null => PlaySingleTrackWithFeedbackAsync(item.Track),
        _ => Task.CompletedTask
    };

    /// <summary>Tracks of an album/playlist card: get_queue by playlist id, else the detail page.</summary>
    private async Task<(IReadOnlyList<Track> Tracks, string? PlaylistId)> LoadCollectionTracksAsync(BrowseItem item)
    {
        var playlistId = item.PlaylistId;
        if (string.IsNullOrWhiteSpace(playlistId) && item.BrowseId is { } browseId && browseId.StartsWith("VL", StringComparison.Ordinal))
        {
            playlistId = browseId[2..];
        }

        if (!string.IsNullOrWhiteSpace(playlistId))
        {
            var tracks = await _innerTube.GetQueueTracksAsync(playlistId);
            if (tracks.Count > 0)
            {
                return (tracks, playlistId);
            }
        }

        if (!string.IsNullOrWhiteSpace(item.BrowseId))
        {
            var detail = await _innerTube.GetCollectionDetailAsync(item.BrowseId);
            if (detail.Tracks.Count > 0)
            {
                return (detail.Tracks, detail.PlaylistId ?? playlistId);
            }

            // Albums carry their playlist id on the detail page only.
            if (!string.IsNullOrWhiteSpace(detail.PlaylistId))
            {
                return (await _innerTube.GetQueueTracksAsync(detail.PlaylistId), detail.PlaylistId);
            }
        }

        return ([], playlistId);
    }

    public async Task PlayCollectionAsync(BrowseItem item, bool shuffle = false)
    {
        try
        {
            var (tracks, playlistId) = await LoadCollectionTracksAsync(item);
            if (tracks.Count == 0)
            {
                ShowBanner(InfoBarSeverity.Warning, Loc.Get("Playback_NothingTitle"), Loc.Format("Playback_NothingFormat", item.Title));
                return;
            }

            var playable = tracks.Where(static t => t.IsAvailable).ToList();
            var ordered = shuffle ? playable.OrderBy(static _ => Random.Shared.Next()).ToList() : playable;
            await _queueService.SetQueueAsync(ordered, 0, playlistId);
            _queueService.SetQueueSource(item.Title);
        }
        catch (Exception ex)
        {
            ShowPlaybackFailure(Loc.Get("Playback_FailedTitle"), ex);
        }
    }

    /// <summary>Starts the radio mix seeded by an album/playlist (RDAMPL…).</summary>
    public Task StartCollectionMixAsync(BrowseItem item)
    {
        var playlistId = item.PlaylistId ??
            (item.BrowseId is { } b && b.StartsWith("VL", StringComparison.Ordinal) ? b[2..] : null);
        return string.IsNullOrWhiteSpace(playlistId)
            ? PlayCollectionAsync(item)
            : PlayMixWithFeedbackAsync($"RDAMPL{playlistId}");
    }

    /// <summary>Card menu: save an album/playlist to the library or remove it.</summary>
    public async Task SetCollectionSavedAsync(BrowseItem item, bool save)
    {
        try
        {
            var browseId = item.BrowseId ?? (item.PlaylistId is { } p ? $"VL{p}" : null);
            if (string.IsNullOrWhiteSpace(browseId))
            {
                return;
            }

            // The card has no toggle tokens; read them (and the current state) from the page.
            var detail = await _innerTube.GetCollectionDetailAsync(browseId, bypassCache: true);
            if (detail.LibraryToggle is not { } toggle)
            {
                ShowBanner(InfoBarSeverity.Warning, Loc.Get("Common_Library"), Loc.Format("Library_CannotSaveFormat", item.Title));
                return;
            }

            if (toggle.IsSaved == save)
            {
                ShowBanner(InfoBarSeverity.Informational, Loc.Get("Common_Library"), save ? Loc.Format("Library_AlreadySavedFormat", item.Title) : Loc.Format("Library_NotInLibraryFormat", item.Title));
                return;
            }

            if (!await _writeClient.SetCollectionSavedAsync(toggle, save))
            {
                ShowBanner(InfoBarSeverity.Warning, Loc.Get("Library_ChangeFailedTitle"), Loc.Get("Common_RequestNotProcessed"));
                return;
            }

            ShowBanner(InfoBarSeverity.Success, save ? Loc.Get("Library_Saved") : Loc.Get("Library_Removed"), $"'{item.Title}'");
            if (item.Kind == BrowseItemKind.Playlist)
            {
                // The sidebar and the card menus read the library's playlists.
                await LoadUserPlaylistsAsync(forceRefresh: true);
            }
        }
        catch (Exception ex)
        {
            ShowBanner(InfoBarSeverity.Error, Loc.Get("Library_ChangeFailedTitle"), ex.Message);
        }
    }

    /// <summary>Whether a card is in the library: null when not known (albums, or the list not loaded yet).</summary>
    public bool? IsInLibrary(BrowseItem item) => LibraryMembership.IsInLibrary(item, UserPlaylists, _playlistsLoaded);

    /// <summary>Deletes one of your playlists (after the caller confirmed it).</summary>
    public async Task<bool> DeleteOwnedPlaylistAsync(BrowseItem item)
    {
        var playlistId = item.PlaylistId ?? (item.BrowseId is { } b && b.StartsWith("VL", StringComparison.Ordinal) ? b[2..] : null);
        if (!item.IsOwned || string.IsNullOrWhiteSpace(playlistId))
        {
            return false;
        }

        try
        {
            await _writeClient.DeletePlaylistAsync(playlistId);
            await LoadUserPlaylistsAsync(forceRefresh: true);
            ShowBanner(InfoBarSeverity.Success, Loc.Get("Playlist_DeletedTitle"), Loc.Format("Playlist_DeletedFormat", item.Title));
            return true;
        }
        catch (Exception ex)
        {
            ShowBanner(InfoBarSeverity.Error, Loc.Get("Playlist_DeleteFailedTitle"), ex.Message);
            return false;
        }
    }

    public async Task EnqueueCollectionAsync(BrowseItem item, bool playNext)
    {
        try
        {
            var (tracks, _) = await LoadCollectionTracksAsync(item);
            if (tracks.Count == 0)
            {
                return;
            }

            if (playNext)
            {
                // Insert in reverse so the collection keeps its order right after the current track.
                foreach (var track in tracks.Reverse())
                {
                    await _queueService.EnqueueNextAsync(track);
                }
            }
            else
            {
                foreach (var track in tracks)
                {
                    await _queueService.EnqueueLastAsync(track);
                }
            }

            ShowBanner(InfoBarSeverity.Informational, Loc.Get("Queue_AddedTitle"), Loc.Format(
                (playNext ? "Queue_CollectionNext" : "Queue_CollectionLast") + (tracks.Count == 1 ? "One" : string.Empty),
                item.Title,
                tracks.Count));
        }
        catch (Exception ex)
        {
            ShowBanner(InfoBarSeverity.Error, Loc.Get("Queue_AddFailedTitle"), ex.Message);
        }
    }

    public async Task PlayMixWithFeedbackAsync(string playlistId, string? seedVideoId = null, string? paramsToken = null)
    {
        try
        {
            await _queueService.PlayMixAsync(playlistId, seedVideoId, paramsToken);
        }
        catch (Exception ex)
        {
            ShowPlaybackFailure(Loc.Get("Playback_MixFailedTitle"), ex);
        }
    }

    public async Task PlaySingleTrackWithFeedbackAsync(Track track, bool startRadio = true)
    {
        if (!track.IsAvailable)
        {
            ShowBanner(InfoBarSeverity.Warning, Loc.Get("Playback_UnavailableTitle"), Loc.Format("Playback_UnavailableFormat", track.Title));
            return;
        }

        try
        {
            await _queueService.PlaySingleTrackAsync(track, startRadio);
        }
        catch (Exception ex)
        {
            ShowPlaybackFailure(Loc.Get("Playback_ErrorTitle"), ex);
        }
    }

    /// <param name="sourcePlaylistId">See <see cref="IQueueService.SetQueueAsync"/>.</param>
    public async Task PlayTracksQueueWithFeedbackAsync(
        IReadOnlyList<Track> tracks,
        int startIndex = 0,
        string? sourceTitle = null,
        string? sourcePlaylistId = null,
        Func<CancellationToken, Task<IReadOnlyList<Track>>>? loadRemaining = null,
        bool shuffleRemaining = false)
    {
        // Greyed-out rows (removed / blocked) can't be played: refuse them as a start and leave
        // them out of the queue so auto-advance never lands on one.
        if (startIndex >= 0 && startIndex < tracks.Count && !tracks[startIndex].IsAvailable)
        {
            ShowBanner(InfoBarSeverity.Warning, Loc.Get("Playback_UnavailableTitle"), Loc.Format("Playback_UnavailableFormat", tracks[startIndex].Title));
            return;
        }

        if (tracks.Any(static t => !t.IsAvailable))
        {
            var start = startIndex >= 0 && startIndex < tracks.Count ? tracks[startIndex] : null;
            tracks = tracks.Where(static t => t.IsAvailable).ToList();
            startIndex = start is null ? 0 : Math.Max(0, tracks.ToList().IndexOf(start));
        }

        try
        {
            await _queueService.SetQueueAsync(tracks, startIndex, sourcePlaylistId, loadRemaining: loadRemaining, shuffleRemaining: shuffleRemaining);
            _queueService.SetQueueSource(sourceTitle);
        }
        catch (Exception ex)
        {
            ShowPlaybackFailure(Loc.Get("Playback_ErrorTitle"), ex);
        }
    }

    public void SubmitSearch(string? query)
    {
        var trimmed = query?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return;
        }

        CancelSearchSuggestions();
        SearchQuery = trimmed;
        NavigationRequested?.Invoke(this, ("search", trimmed));
    }

    /// <summary>
    /// A search was submitted (or a suggestion opened): suggestions still being fetched for the typed
    /// text must not arrive afterwards and reopen the list over the results.
    /// </summary>
    public void CancelSearchSuggestions()
        => Interlocked.Exchange(ref _suggestCts, null).CancelQuietly();

    /// <summary>Chosen entity suggestion: play the song, or open the artist/album/playlist.</summary>
    public void OpenSuggestion(SearchSuggestionItem suggestion)
    {
        CancelSearchSuggestions();
        if (suggestion.Source.Item is { } item)
        {
            if (item.Kind == BrowseItemKind.Track && item.Track is { } track)
            {
                _ = PlaySingleTrackWithFeedbackAsync(track);
            }
            else
            {
                OpenBrowseItem(item);
            }

            return;
        }

        SubmitSearch(suggestion.Query);
    }

    /// <summary>Removes one entry from the account's search history (POST feedback).</summary>
    public async Task RemoveHistorySuggestionAsync(SearchSuggestionItem suggestion)
    {
        if (suggestion.Source.FeedbackToken is not { Length: > 0 } token)
        {
            return;
        }

        SearchSuggestions.Remove(suggestion);
        try
        {
            if (!await _writeClient.SendFeedbackAsync(new[] { token }))
            {
                ShowBanner(InfoBarSeverity.Warning, Loc.Get("Search_HistoryRemoveFailedTitle"), Loc.Get("Common_RequestNotProcessed"));
            }
        }
        catch (Exception ex)
        {
            ShowBanner(InfoBarSeverity.Error, Loc.Get("Search_HistoryRemoveFailedTitle"), ex.Message);
        }
    }

    /// <param name="input">Current text; empty shows the account's recent searches.</param>
    public async Task UpdateSearchSuggestionsAsync(string? input)
    {
        var trimmed = input?.Trim() ?? string.Empty;
        // Swap in the new token source atomically. The superseded request is only
        // cancelled here; each request disposes its own source in its finally block,
        // so a resuming request never touches a disposed CancellationTokenSource.
        var cts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _suggestCts, cts);
        previous.CancelQuietly();

        var token = cts.Token;
        try
        {
            if (trimmed.Length > 0)
            {
                await Task.Delay(300, token);
            }

            var suggestions = await _innerTube.GetSearchSuggestionsAsync(trimmed, token);
            if (token.IsCancellationRequested)
            {
                return;
            }

            // Text/history first (as on the web), then up to four direct song/artist/album hits.
            SearchSuggestions.Clear();
            foreach (var item in suggestions.Where(static s => s.Kind != SearchSuggestionKind.Entity).Take(7)
                         .Concat(suggestions.Where(static s => s.Kind == SearchSuggestionKind.Entity).Take(4)))
            {
                SearchSuggestions.Add(new SearchSuggestionItem(item));
            }
        }
        catch (OperationCanceledException)
        {
            // Ignore superseded suggestion debounce.
        }
        catch (Exception ex)
        {
            // Keep typing responsive if suggestions fail.
            Boombox.Core.DiagLog.Write("Search", $"Suggestions failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            Interlocked.CompareExchange(ref _suggestCts, null, cts);
            cts.Dispose();
        }
    }

    [RelayCommand]
    private void ToggleRightPanel(string? tab)
    {
        var normalized = string.IsNullOrWhiteSpace(tab) ? RightPanelTab : tab;
        if (IsRightPanelOpen && string.Equals(RightPanelTab, normalized, StringComparison.Ordinal))
        {
            IsRightPanelOpen = false;
            return;
        }

        RightPanelTab = normalized;
        IsRightPanelOpen = true;
    }

    /// <summary>재생 기록 (FEmusic_history), opened from the library header and the account menu.</summary>
    [RelayCommand]
    private void OpenHistory()
        => OpenBrowseItem(new BrowseItem(BrowseItemKind.Category, Loc.Get("Common_History"), BrowseId: "FEmusic_history"));

    [RelayCommand]
    private void ToggleNowPlaying()
    {
        IsNowPlayingExpanded = !IsNowPlayingExpanded;
    }

    [RelayCommand]
    private void CloseRightPanel()
    {
        IsRightPanelOpen = false;
    }

    [RelayCommand]
    private void OpenSettings()
    {
        NavigateTo("settings");
    }

    [RelayCommand]
    private async Task SignOutAsync()
    {
        IsRightPanelOpen = false;
        _playlistsLoaded = false;
        UserPlaylists.Clear();
        PlaylistsUpdated?.Invoke(this, EventArgs.Empty);
        await _queueService.ClearAsync();
        await _playbackEngine.StopAsync();
        await _authSession.SignOutAsync();
        SignedOutRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// A play request threw. A track that failed to open is already shown by the player's error (banner
    /// titled with the track, same message), so only other failures (loading a collection or mix) show here.
    /// </summary>
    private void ShowPlaybackFailure(string title, Exception ex)
    {
        if (ex is PlaybackFailureException)
        {
            return;
        }

        ShowBanner(InfoBarSeverity.Error, title, ex.Message);
    }

    public void ShowBanner(InfoBarSeverity severity, string title, string message)
    {
        BannerSeverity = severity;
        BannerTitle = title;
        BannerMessage = message;
        IsBannerOpen = true;
    }
}
