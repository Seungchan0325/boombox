using System.Collections.ObjectModel;
using System.ComponentModel;
using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Boombox.ViewModels;

/// <summary>
/// Right-panel "관련 항목" tab: the related page (MPTRt_…) of the playing track, as YouTube Music
/// shows it next to the queue. Loaded only while the tab is visible, once per track.
/// </summary>
public sealed partial class RelatedViewModel : ObservableObject
{
    private readonly IInnerTubeClient _innerTube;
    private readonly PlayerBarViewModel _playerBar;
    private readonly ShellViewModel _shell;

    private CancellationTokenSource? _loadCts;
    private string? _loadedVideoId;

    public ObservableCollection<BrowseSectionViewModel> Sections { get; } = [];

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial bool HasSections { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = Loc.Get("Related_NoTrack");

    [ObservableProperty]
    public partial bool ShowStatus { get; set; } = true;

    public RelatedViewModel(IInnerTubeClient innerTube, PlayerBarViewModel playerBar, ShellViewModel shell)
    {
        _innerTube = innerTube;
        _playerBar = playerBar;
        _shell = shell;

        _playerBar.PropertyChanged += OnSourceChanged;
        _shell.PropertyChanged += OnSourceChanged;
    }

    private void OnSourceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PlayerBarViewModel.CurrentTrackVideoId) or nameof(ShellViewModel.IsRelatedPanelActive))
        {
            _ = EnsureLoadedAsync();
        }
    }

    /// <summary>Loads the related page for the playing track if the tab is showing and it changed.</summary>
    public async Task EnsureLoadedAsync()
    {
        var videoId = _playerBar.CurrentTrackVideoId;
        if (!_shell.IsRelatedPanelActive)
        {
            // Leaving the tab drops a load still in flight; it is loaded again (for whatever is
            // playing then) the next time the tab shows.
            if (Interlocked.Exchange(ref _loadCts, null) is { } pending)
            {
                pending.CancelQuietly();
                _loadedVideoId = null;
                IsLoading = false;
            }

            return;
        }

        if (string.Equals(videoId, _loadedVideoId, StringComparison.Ordinal))
        {
            return;
        }

        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _loadCts, cts).CancelQuietly();
        _loadedVideoId = videoId;
        Sections.Clear();
        HasSections = false;

        if (string.IsNullOrWhiteSpace(videoId))
        {
            SetStatus(Loc.Get("Related_NoTrack"));
            return;
        }

        IsLoading = true;
        ShowStatus = false;
        try
        {
            var next = await _innerTube.GetWatchNextQueueAsync(videoId, cancellationToken: cts.Token);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(next.RelatedBrowseId))
            {
                SetStatus(Loc.Get("Related_Empty"));
                return;
            }

            var page = await _innerTube.GetBrowseFeedAsync(next.RelatedBrowseId, cancellationToken: cts.Token);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            foreach (var section in page.Sections)
            {
                Sections.Add(new BrowseSectionViewModel(section, maxItems: 24, playingVideoId: videoId, itemsPerColumn: 4));
            }

            HasSections = Sections.Count > 0;
            if (!HasSections)
            {
                SetStatus(Loc.Get("Related_Empty"));
            }
        }
        catch (OperationCanceledException)
        {
            // A newer track or the tab closing superseded this load.
        }
        catch (Exception ex)
        {
            DiagLog.Write("Related", $"Related load failed: {ex.Message}");

            // A superseded load must not overwrite the state of the newer one.
            if (ReferenceEquals(_loadCts, cts))
            {
                _loadedVideoId = null;
                SetStatus(Loc.Get("Related_LoadFailed"));
            }
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                IsLoading = false;
            }

            Interlocked.CompareExchange(ref _loadCts, null, cts);
            cts.Dispose();
        }
    }

    private void SetStatus(string text)
    {
        StatusText = text;
        ShowStatus = true;
    }

    public Task PlayTrackAsync(TrackItemViewModel item) => _shell.PlaySingleTrackWithFeedbackAsync(item.Track);

    public Task PlaySectionAsync(BrowseSectionViewModel section)
    {
        var tracks = section.Tracks.Select(static t => t.Track).ToList();
        return tracks.Count == 0 ? Task.CompletedTask : _shell.PlayTracksQueueWithFeedbackAsync(tracks, null, section.Title);
    }

    public void OpenCard(BrowseCardViewModel card) => _shell.OpenBrowseItem(card.Item);

    public void OpenSectionMore(BrowseSectionViewModel section)
    {
        if (!string.IsNullOrWhiteSpace(section.MoreBrowseId))
        {
            _shell.OpenBrowseItem(new BrowseItem(BrowseItemKind.Category, section.Title, BrowseId: section.MoreBrowseId, BrowseParams: section.MoreParams));
        }
    }
}
