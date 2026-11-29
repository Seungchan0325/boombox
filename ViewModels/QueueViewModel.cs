using System.Collections.ObjectModel;
using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;

namespace Boombox.ViewModels;

public sealed partial class QueueViewModel : ObservableObject
{
    private readonly IQueueService _queueService;
    private readonly DispatcherQueue? _dispatcher;
    private readonly UiActivityGate _uiGate;
    private readonly SettingsStore _settings;
    private IReadOnlyList<QueueChip> _chipModels = [];
    private bool _suppressCollectionSync;
    private int _refreshPendingWhileSuspended;

    public ObservableCollection<QueueItemViewModel> Items { get; } = [];

    /// <summary>Radio tuner chips (전체 / 친숙한 곡 / 숨은 명곡 / moods) for the current queue.</summary>
    public ObservableCollection<MoodChipViewModel> Chips { get; } = [];

    [ObservableProperty]
    public partial bool HasChips { get; set; }

    [ObservableProperty]
    public partial bool IsApplyingChip { get; set; }

    [ObservableProperty]
    public partial string SourceText { get; set; } = string.Empty;

    /// <summary>"자동재생": continue with similar tracks when the queue ends. Persisted.</summary>
    [ObservableProperty]
    public partial bool IsAutoplayEnabled { get; set; }

    [ObservableProperty]
    public partial bool HasItems { get; set; }

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    [ObservableProperty]
    public partial string QueueSummaryText { get; set; }

    [ObservableProperty]
    public partial bool HasNextTrack { get; set; }

    [ObservableProperty]
    public partial string NextTrackTitle { get; set; }

    [ObservableProperty]
    public partial string NextTrackSubtitle { get; set; }

    [ObservableProperty]
    public partial string? NextTrackArtworkUrl { get; set; }

    public QueueViewModel(IQueueService queueService, UiActivityGate uiGate, SettingsStore settings)
    {
        _queueService = queueService;
        _uiGate = uiGate;
        _settings = settings;
        IsAutoplayEnabled = settings.Current.EnableAutoplay;
        _queueService.IsAutoplayEnabled = IsAutoplayEnabled;
        _dispatcher = App.CurrentApp.UiDispatcher;

        IsEmpty = true;
        QueueSummaryText = "대기열 비어 있음";
        NextTrackTitle = "다음 곡 없음";
        NextTrackSubtitle = "곡을 재생하면 자동으로 대기열이 구성됩니다";

        _queueService.QueueChanged += OnQueueChanged;
        _uiGate.Resumed += OnUiResumed;
        RefreshFromService();
    }

    public bool IsSuppressingSync => _suppressCollectionSync;

    partial void OnIsAutoplayEnabledChanged(bool value)
    {
        _queueService.IsAutoplayEnabled = value;
        if (_settings.Current.EnableAutoplay != value)
        {
            _settings.Update(s => s with { EnableAutoplay = value });
        }
    }

    /// <summary>Video ids of the whole queue, for saving it as a playlist.</summary>
    public IReadOnlyList<string> VideoIds => Items.Select(static i => i.VideoId).Distinct(StringComparer.Ordinal).ToArray();

    public async Task ApplyChipAsync(MoodChipViewModel chipVm)
    {
        var index = Chips.IndexOf(chipVm);
        if (index < 0 || index >= _chipModels.Count || chipVm.IsSelected || IsApplyingChip)
        {
            return;
        }

        IsApplyingChip = true;
        try
        {
            await RunQueueActionAsync(() => _queueService.ApplyQueueChipAsync(_chipModels[index]));
        }
        finally
        {
            IsApplyingChip = false;
        }
    }

    [RelayCommand]
    private async Task ClearQueueAsync()
    {
        await _queueService.ClearAsync();
    }

    public async Task PlayItemAsync(QueueItemViewModel item)
    {
        var idx = Items.IndexOf(item);
        if (idx >= 0)
        {
            await RunQueueActionAsync(() => _queueService.PlayAtIndexAsync(idx));
        }
    }

    public async Task RemoveItemAsync(QueueItemViewModel item)
    {
        var idx = Items.IndexOf(item);
        if (idx >= 0)
        {
            await RunQueueActionAsync(() => _queueService.RemoveAtAsync(idx));
        }
    }

    /// <summary>
    /// These run from async void click handlers, where an exception would end the app.
    /// A failed track open is already shown to the user through the playback snapshot's error.
    /// </summary>
    private static async Task RunQueueActionAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            DiagLog.Write("Queue", $"Queue action failed: {ex.Message}");
        }
    }

    public async Task CommitReorderFromUiAsync(QueueItemViewModel movedItem, int newIndex)
    {
        var oldIndex = movedItem.QueueIndex;
        if (oldIndex == newIndex || oldIndex < 0 || newIndex < 0)
        {
            return;
        }

        await _queueService.MoveAsync(oldIndex, newIndex);
    }

    private void OnUiResumed(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _refreshPendingWhileSuspended, 0) == 1)
        {
            OnQueueChanged(this, EventArgs.Empty);
        }
    }

    private void OnQueueChanged(object? sender, EventArgs e)
    {
        if (!_uiGate.IsUiActive)
        {
            // Hidden in the tray: remember to refresh, but don't wake the UI thread.
            Volatile.Write(ref _refreshPendingWhileSuspended, 1);
            return;
        }

        var dispatcher = _dispatcher ?? App.CurrentApp.UiDispatcher;
        if (dispatcher is not null && !dispatcher.HasThreadAccess)
        {
            dispatcher.TryEnqueue(RefreshFromService);
            return;
        }

        RefreshFromService();
    }

    /// <summary>
    /// Updates Items to match the service with as few collection changes as possible. Track
    /// changes and drag-reorders keep the same items (so the list keeps its scroll position and
    /// focus); radio extensions only append. Anything else falls back to a rebuild.
    /// </summary>
    private void SyncItems(IReadOnlyList<Core.Models.Track> tracks, int currentIndex)
    {
        var shared = 0;
        while (shared < Items.Count && shared < tracks.Count &&
               string.Equals(Items[shared].VideoId, tracks[shared].VideoId, StringComparison.Ordinal))
        {
            shared++;
        }

        // Same prefix and the service only added at the end (or nothing changed).
        if (shared == Items.Count && tracks.Count >= Items.Count)
        {
            for (var i = 0; i < shared; i++)
            {
                UpdateItemInPlace(i, tracks[i], currentIndex);
            }

            for (var i = shared; i < tracks.Count; i++)
            {
                Items.Add(new QueueItemViewModel(tracks[i], i, isCurrent: i == currentIndex));
            }

            return;
        }

        Items.Clear();
        for (var i = 0; i < tracks.Count; i++)
        {
            Items.Add(new QueueItemViewModel(tracks[i], i, isCurrent: i == currentIndex));
        }
    }

    private void SyncChips(IReadOnlyList<QueueChip> chips)
    {
        if (ReferenceEquals(chips, _chipModels) || chips.SequenceEqual(_chipModels))
        {
            return;
        }

        _chipModels = chips;
        Chips.Clear();
        foreach (var chip in chips)
        {
            Chips.Add(new MoodChipViewModel(chip.Title, chip.Params, chip.IsSelected, automationPrefix: "QueueChip"));
        }

        HasChips = Chips.Count > 0;
    }

    private void UpdateItemInPlace(int index, Core.Models.Track track, int currentIndex)
    {
        var item = Items[index];
        if (!ReferenceEquals(item.Track, track) && item.Track != track)
        {
            // Metadata changed (e.g. duration stamped after opening, like state): replace this row only.
            Items[index] = new QueueItemViewModel(track, index, isCurrent: index == currentIndex);
            return;
        }

        item.QueueIndex = index;
        item.IsCurrent = index == currentIndex;
    }

    private void RefreshFromService()
    {
        var tracks = _queueService.Items;
        var currentIndex = _queueService.CurrentIndex;

        _suppressCollectionSync = true;
        try
        {
            SyncItems(tracks, currentIndex);
        }
        finally
        {
            _suppressCollectionSync = false;
        }

        HasItems = tracks.Count > 0;
        IsEmpty = tracks.Count == 0;
        var source = _queueService.QueueSourceTitle;
        SourceText = string.IsNullOrWhiteSpace(source) ? string.Empty : $"재생 출처: {source}";
        SyncChips(_queueService.QueueChips);
        QueueSummaryText = tracks.Count > 0
            ? $"{tracks.Count}곡 대기열"
            : "대기열 비어 있음";

        var next = _queueService.NextTrack;
        if (next is not null)
        {
            HasNextTrack = true;
            NextTrackTitle = next.Title;
            NextTrackSubtitle = next.ArtistsDisplay;
            NextTrackArtworkUrl = next.ThumbnailUrl;
        }
        else
        {
            HasNextTrack = false;
            NextTrackTitle = "다음 곡 자동 라디오";
            NextTrackSubtitle = HasItems ? "대기열 끝에 도달하면 추천 곡이 이어집니다" : "곡을 선택해 감상을 시작하세요";
            NextTrackArtworkUrl = null;
        }
    }
}
