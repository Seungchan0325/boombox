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
    /// <summary>More changes than this in one update rebuild the list instead.</summary>
    private const int MaxIncrementalChanges = 50;

    private readonly IQueueService _queueService;
    private readonly DispatcherQueue? _dispatcher;
    private readonly UiActivityGate _uiGate;
    private readonly SettingsStore _settings;
    private IReadOnlyList<QueueChip> _chipModels = [];
    private bool _suppressCollectionSync;
    private int _refreshPendingWhileSuspended;
    private string? _currentVideoId;

    /// <summary>Another song became the current one (not just its details or position).</summary>
    public event EventHandler? CurrentItemChanged;

    public ObservableCollection<QueueItemViewModel> Items { get; } = [];

    /// <summary>Radio tuner chips (전체 / 친숙한 곡 / 숨은 명곡 / moods) for the current queue.</summary>
    public ObservableCollection<MoodChipViewModel> Chips { get; } = [];

    [ObservableProperty]
    public partial bool HasChips { get; set; }

    [ObservableProperty]
    public partial bool IsApplyingChip { get; set; }

    [ObservableProperty]
    public partial string SourceText { get; set; } = string.Empty;

    /// <summary>Where the queue came from, or null when unknown.</summary>
    public string? SourceTitle { get; private set; }

    [ObservableProperty]
    public partial string QueueCountText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasCurrentItem { get; set; }

    public QueueItemViewModel? CurrentItem => Items.FirstOrDefault(static i => i.IsCurrent);

    /// <summary>"자동재생": continue with similar tracks when the queue ends. Persisted.</summary>
    [ObservableProperty]
    public partial bool IsAutoplayEnabled { get; set; }

    [ObservableProperty]
    public partial bool HasItems { get; set; }

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    public QueueViewModel(IQueueService queueService, UiActivityGate uiGate, SettingsStore settings)
    {
        _queueService = queueService;
        _uiGate = uiGate;
        _settings = settings;
        IsAutoplayEnabled = settings.Current.EnableAutoplay;
        _queueService.IsAutoplayEnabled = IsAutoplayEnabled;
        _dispatcher = App.CurrentApp.UiDispatcher;

        IsEmpty = true;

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
    /// Updates Items to match the service with as few collection changes as possible: only the
    /// part between the shared start and end is replaced, so track changes, reorders, removals and
    /// radio extensions keep the list's scroll position and focus. Large changes rebuild the list.
    /// </summary>
    private void SyncItems(IReadOnlyList<Core.Models.Track> tracks, int currentIndex)
    {
        var shorter = Math.Min(Items.Count, tracks.Count);
        var start = 0;
        while (start < shorter && IsSameTrack(Items[start], tracks[start]))
        {
            start++;
        }

        var end = 0;
        while (end < shorter - start && IsSameTrack(Items[^(end + 1)], tracks[tracks.Count - 1 - end]))
        {
            end++;
        }

        var removeCount = Items.Count - start - end;
        var insertEnd = tracks.Count - end;
        var isAppend = removeCount == 0 && end == 0;
        if (!isAppend && removeCount + (insertEnd - start) > MaxIncrementalChanges)
        {
            Items.Clear();
            start = 0;
            removeCount = 0;
            insertEnd = tracks.Count;
        }

        for (var i = 0; i < removeCount; i++)
        {
            Items.RemoveAt(start);
        }

        for (var i = start; i < insertEnd; i++)
        {
            Items.Insert(i, new QueueItemViewModel(tracks[i], i, currentIndex));
        }

        for (var i = 0; i < tracks.Count; i++)
        {
            UpdateItemInPlace(i, tracks[i], currentIndex);
        }
    }

    private static bool IsSameTrack(QueueItemViewModel item, Core.Models.Track track)
        => string.Equals(item.VideoId, track.VideoId, StringComparison.Ordinal);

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
            Items[index] = new QueueItemViewModel(track, index, currentIndex);
            return;
        }

        item.UpdatePosition(index, currentIndex);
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
        QueueCountText = Loc.Format(tracks.Count == 1 ? "Queue_CountOne" : "Queue_Count", tracks.Count);
        var source = _queueService.QueueSourceTitle;
        SourceTitle = string.IsNullOrWhiteSpace(source) ? null : source;
        SourceText = SourceTitle is null ? string.Empty : Loc.Format("Queue_Source", SourceTitle);
        SyncChips(_queueService.QueueChips);

        var currentVideoId = currentIndex >= 0 && currentIndex < tracks.Count ? tracks[currentIndex].VideoId : null;
        HasCurrentItem = currentVideoId is not null;
        if (!string.Equals(currentVideoId, _currentVideoId, StringComparison.Ordinal))
        {
            _currentVideoId = currentVideoId;
            CurrentItemChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
