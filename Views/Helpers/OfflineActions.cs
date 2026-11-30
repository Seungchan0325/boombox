using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.Playback;
using Boombox.Storage;
using Boombox.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Boombox.Views.Helpers;

/// <summary>Save and remove actions shared by the track menu, card menu, collection page and offline page.</summary>
public static class OfflineActions
{
    private const int ConfirmTrackCount = 100;

    // About 4 minutes at 256 kbps.
    private const long EstimatedTrackBytes = 8L * 1024 * 1024;

    private static IServiceProvider Services => App.CurrentApp.Services;

    /// <summary>Endless mixes ("RD…") have no fixed track list to save.</summary>
    public static bool CanSaveCollection(string? browseId)
        => !string.IsNullOrWhiteSpace(browseId) &&
           !OfflineSyncService.NormalizeBrowseId(browseId).StartsWith("VLRD", StringComparison.Ordinal);

    public static bool IsCollectionSaved(string browseId)
        => Query(r => r.IsCollectionSaved(OfflineSyncService.NormalizeBrowseId(browseId)));

    public static void AddTrackItem(MenuFlyout flyout, Track track)
    {
        var isPinned = Query(r => r.IsPinned(track.VideoId));
        if (!isPinned && !track.IsAvailable)
        {
            return;
        }

        var item = new MenuFlyoutItem
        {
            Text = Loc.Get(isPinned ? "Offline_Remove" : "Offline_Save"),
            Icon = new FontIcon { Glyph = isPinned ? "" : "" }
        };
        item.Click += async (_, _) =>
        {
            if (isPinned)
            {
                await RemoveTrackAsync(track.VideoId, track.Title);
            }
            else
            {
                await RunAsync(async () =>
                {
                    await Services.GetRequiredService<IOfflineSyncService>().PinTrackAsync(track);
                    Banner(InfoBarSeverity.Success, "Offline_SaveStartedTitle", track.Title);
                });
            }
        };
        flyout.Items.Add(item);
    }

    public static void AddCollectionItem(MenuFlyout flyout, string? browseId, string title, XamlRoot? xamlRoot)
    {
        if (!CanSaveCollection(browseId) || xamlRoot is null)
        {
            return;
        }

        var isSaved = IsCollectionSaved(browseId!);
        var item = new MenuFlyoutItem
        {
            Text = Loc.Get(isSaved ? "Offline_Remove" : "Offline_Save"),
            Icon = new FontIcon { Glyph = isSaved ? "" : "" }
        };
        item.Click += async (_, _) =>
        {
            if (isSaved)
            {
                await RemoveCollectionAsync(browseId!, title, xamlRoot);
            }
            else
            {
                await SaveCollectionAsync(browseId!, xamlRoot);
            }
        };
        flyout.Items.Add(item);
    }

    public static Task SaveCollectionAsync(string browseId, XamlRoot xamlRoot) => RunAsync(async () =>
    {
        var sync = Services.GetRequiredService<IOfflineSyncService>();
        var snapshot = await sync.LoadCollectionAsync(browseId);
        var count = snapshot.Tracks.Count;
        if (count >= ConfirmTrackCount)
        {
            var confirmed = await ConfirmAsync(
                xamlRoot,
                Loc.Get("Offline_ConfirmSaveTitle"),
                Loc.Format("Offline_ConfirmSaveFormat", count, UiFormat.FormatByteSize(count * EstimatedTrackBytes)),
                Loc.Get("Offline_Save"),
                ContentDialogButton.Primary);
            if (!confirmed)
            {
                return;
            }
        }

        await sync.SaveCollectionAsync(snapshot);
        Banner(
            InfoBarSeverity.Success,
            "Offline_SaveStartedTitle",
            Loc.Format("Offline_SaveStartedFormat", snapshot.Collection.Title, count));
    });

    public static Task RemoveCollectionAsync(string browseId, string title, XamlRoot xamlRoot) => RunAsync(async () =>
    {
        var confirmed = await ConfirmAsync(
            xamlRoot,
            Loc.Get("Offline_ConfirmRemoveTitle"),
            Loc.Format("Offline_ConfirmRemoveFormat", title),
            Loc.Get("Offline_ConfirmRemoveButton"),
            ContentDialogButton.Close);
        if (confirmed)
        {
            await Services.GetRequiredService<IOfflineSyncService>().RemoveCollectionAsync(browseId);
            Banner(InfoBarSeverity.Success, "Offline_RemovedTitle", title);
        }
    });

    public static Task RemoveTrackAsync(string videoId, string title) => RunAsync(async () =>
    {
        await Services.GetRequiredService<IOfflineSyncService>().UnpinTrackAsync(videoId);
        Banner(InfoBarSeverity.Success, "Offline_RemovedTitle", title);
    });

    private static async Task<bool> ConfirmAsync(
        XamlRoot xamlRoot,
        string title,
        string message,
        string confirmText,
        ContentDialogButton defaultButton)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = confirmText,
            CloseButtonText = Loc.Get("Offline_Cancel"),
            DefaultButton = defaultButton
        };
        return await DialogHost.ShowAsync(dialog, xamlRoot) == ContentDialogResult.Primary;
    }

    private static bool Query(Func<OfflineRepository, bool> query)
    {
        try
        {
            return query(Services.GetRequiredService<OfflineRepository>());
        }
        catch (Exception ex)
        {
            DiagLog.Write("Offline", $"Could not read the saved state: {ex.Message}");
            return false;
        }
    }

    /// <summary>Callers are async void event handlers, where an escaping exception would end the app.</summary>
    private static async Task RunAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (IncompleteCollectionException)
        {
            Banner(InfoBarSeverity.Error, "Offline_ErrorTitle", Loc.Get("Offline_ErrorIncompleteList"));
        }
        catch (Exception ex)
        {
            Banner(InfoBarSeverity.Error, "Offline_ErrorTitle", ex.Message);
        }
    }

    private static void Banner(InfoBarSeverity severity, string titleKey, string message)
        => Services.GetRequiredService<ShellViewModel>().ShowBanner(severity, Loc.Get(titleKey), message);
}
