using System.Text.Json;
using Boombox.Core;
using Boombox.Core.Models;
using Boombox.Storage;
using Windows.UI.StartScreen;

namespace Boombox.Integration;

/// <summary>
/// Taskbar / Start JumpList (04-app-architecture.md §5.2): "좋아요 표시한 음악" pinned plus up to five
/// recently opened playlists/albums, each launching <c>--jump playlist:{browseId}</c>. Clicking an item
/// while boombox runs reaches <c>AppInstance.Activated</c> through Program.cs's redirect.
/// </summary>
public sealed class JumpListService
{
    private static readonly TimeSpan RefreshDebounce = TimeSpan.FromSeconds(2);

    private readonly string _storePath;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _saveLock = new(1, 1);
    private List<RecentCollectionEntry> _recent;
    private CancellationTokenSource? _pendingRefresh;

    public JumpListService(string? storePath = null)
    {
        _storePath = storePath ?? Path.Combine(AppDataPaths.GetLocalFolderPath(), "jumplist.json");
        _recent = Load(_storePath);
    }

    public IReadOnlyList<RecentCollectionEntry> Recent
    {
        get
        {
            lock (_gate)
            {
                return _recent.ToArray();
            }
        }
    }

    public void RecordVisit(string browseId, string? title)
    {
        List<RecentCollectionEntry> updated;
        lock (_gate)
        {
            updated = RecentCollectionList.Push(_recent, browseId, title);
            if (updated.SequenceEqual(_recent))
            {
                return;
            }

            _recent = updated;
        }

        Save(updated);
        ScheduleRefresh();
    }

    public void ScheduleRefresh()
    {
        var cts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _pendingRefresh, cts);
        previous?.Cancel();
        previous?.Dispose();
        _ = RefreshAfterDelayAsync(cts.Token);
    }

    private async Task RefreshAfterDelayAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(RefreshDebounce, cancellationToken).ConfigureAwait(false);
            await RefreshAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer visit.
        }
    }

    public async Task RefreshAsync()
    {
        await _saveLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!JumpList.IsSupported())
            {
                return;
            }

            var jumpList = await JumpList.LoadCurrentAsync();
            jumpList.SystemGroupKind = JumpListSystemGroupKind.None;
            jumpList.Items.Clear();

            var liked = JumpListItem.CreateWithArguments(
                JumpListArguments.ForPlaylist(JumpListArguments.LikedMusicBrowseId),
                Loc.Get("JumpList_LikedMusic"));
            liked.GroupName = "Boombox Deck";
            liked.Description = Loc.Get("JumpList_LikedMusicDescription");
            liked.Logo = new Uri("ms-appx:///Assets/Square44x44Logo.png");
            jumpList.Items.Add(liked);

            foreach (var entry in Recent)
            {
                var item = JumpListItem.CreateWithArguments(JumpListArguments.ForPlaylist(entry.BrowseId), entry.Title);
                item.GroupName = Loc.Get("JumpList_RecentGroup");
                item.Description = Loc.Format("JumpList_OpenFormat", entry.Title);
                item.Logo = new Uri("ms-appx:///Assets/Square44x44Logo.png");
                jumpList.Items.Add(item);
            }

            await jumpList.SaveAsync();
        }
        catch (Exception ex)
        {
            Core.DiagLog.Write("JumpList", $"JumpList refresh failed: {ex.Message}");
        }
        finally
        {
            _saveLock.Release();
        }
    }

    private static List<RecentCollectionEntry> Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var parsed = JsonSerializer.Deserialize(File.ReadAllText(path), StorageJsonContext.Default.ListRecentCollectionEntry);
                if (parsed is not null)
                {
                    return parsed
                        .Where(e => !string.IsNullOrWhiteSpace(e.BrowseId) && !string.IsNullOrWhiteSpace(e.Title))
                        .Take(RecentCollectionList.MaxEntries)
                        .ToList();
                }
            }
        }
        catch
        {
            // Corrupt file: start over.
        }

        return [];
    }

    private void Save(List<RecentCollectionEntry> entries)
    {
        try
        {
            var tmp = _storePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(entries, StorageJsonContext.Default.ListRecentCollectionEntry));
            File.Move(tmp, _storePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Core.DiagLog.Write("JumpList", $"Saving recent collections failed: {ex.Message}");
        }
    }
}
