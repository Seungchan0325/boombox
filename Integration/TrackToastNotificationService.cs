using Boombox.Controls;
using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.Storage;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace Boombox.Integration;

/// <summary>
/// Silent "now playing" toast while the window is in the tray (02-native-playback.md §6.3).
/// Fixed Tag/Group so each track replaces the previous toast; previous/next buttons act without
/// opening the window, a body click restores it.
/// A track that fails to play while in the tray gets its own toast with the error the player shows
/// (see <see cref="PlaybackErrorToastPolicy"/>); it ignores the now-playing toast setting, since
/// otherwise playback would just stop without a word.
/// </summary>
public sealed partial class TrackToastNotificationService : IDisposable
{
    private const string Tag = "now-playing";
    private const string ErrorTag = "playback-error";
    private const string Group = "playback";
    private const string ActionKey = "action";

    private static readonly Lock s_pendingGate = new();
    private static readonly List<IDictionary<string, string>> s_pendingInvocations = [];
    private static TrackToastNotificationService? s_instance;
    private static bool s_registered;
    private static string? s_registerError;

    private readonly IAudioPlaybackEngine _engine;
    private readonly IQueueService _queue;
    private readonly SettingsStore _settings;
    private readonly UiActivityGate _uiGate;
    private readonly PlaybackErrorToastPolicy _errorPolicy = new();
    private string? _lastSeenVideoId;
    private bool _disposed;

    public TrackToastNotificationService(
        IAudioPlaybackEngine engine,
        IQueueService queue,
        SettingsStore settings,
        UiActivityGate uiGate)
    {
        _engine = engine;
        _queue = queue;
        _settings = settings;
        _uiGate = uiGate;

        _engine.SnapshotChanged += OnSnapshotChanged;
        _uiGate.Resumed += OnUiResumed;
        _lastSeenVideoId = engine.CurrentSnapshot.CurrentTrack?.VideoId;
        Log(s_registered ? "App notifications registered" : $"App notifications unavailable: {s_registerError ?? "not supported"}");

        IDictionary<string, string>[] pending;
        lock (s_pendingGate)
        {
            s_instance = this;
            pending = s_pendingInvocations.ToArray();
            s_pendingInvocations.Clear();
        }

        foreach (var args in pending)
        {
            HandleInvocation(args);
        }
    }

    /// <summary>A toast body was clicked: bring the window back.</summary>
    public event EventHandler? OpenWindowRequested;

    /// <summary>
    /// Must run before <c>AppInstance.GetActivatedEventArgs()</c> (Windows App SDK rule) so toast
    /// clicks reach <see cref="AppNotificationManager.NotificationInvoked"/> in this process.
    /// </summary>
    public static void RegisterEarly()
    {
        try
        {
            if (!AppNotificationManager.IsSupported())
            {
                return;
            }

            AppNotificationManager.Default.NotificationInvoked += OnNotificationInvoked;
            AppNotificationManager.Default.Register();
            s_registered = true;
        }
        catch (Exception ex)
        {
            // DiagLog is reset later in OnLaunched; keep the reason for the instance constructor to log.
            s_registerError = $"0x{ex.HResult:X8} {ex.Message}";
            DiagLog.Write("Toast", $"AppNotificationManager.Register failed: {s_registerError}");
        }
    }

    public static void Shutdown()
    {
        if (!s_registered)
        {
            return;
        }

        try
        {
            _ = AppNotificationManager.Default.RemoveByTagAndGroupAsync(Tag, Group);
            _ = AppNotificationManager.Default.RemoveByTagAndGroupAsync(ErrorTag, Group);
            AppNotificationManager.Default.Unregister();
        }
        catch
        {
            // Process is exiting.
        }

        s_registered = false;
    }

    /// <summary>Cold start from a toast: the activation carries the arguments instead of the event.</summary>
    public static void HandleColdActivation(IDictionary<string, string> arguments)
        => Dispatch(arguments);

    private static void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
        => Dispatch(args.Arguments);

    private static void Dispatch(IDictionary<string, string> arguments)
    {
        TrackToastNotificationService? instance;
        lock (s_pendingGate)
        {
            instance = s_instance;
            if (instance is null)
            {
                s_pendingInvocations.Add(new Dictionary<string, string>(arguments));
                return;
            }
        }

        instance.HandleInvocation(arguments);
    }

    private void HandleInvocation(IDictionary<string, string> arguments)
    {
        arguments.TryGetValue(ActionKey, out var action);
        switch (action)
        {
            case "prev":
                _ = RunQueueCommandAsync("Toast Previous", () => _queue.PreviousAsync());
                break;
            case "next":
                _ = RunQueueCommandAsync("Toast Next", () => _queue.NextAsync());
                break;
            default:
                OpenWindowRequested?.Invoke(this, EventArgs.Empty);
                break;
        }
    }

    // A cold start from a toast button gets here before the saved queue is loaded; the runner
    // waits for it so "Next" moves past the restored track instead of acting on an empty queue.
    private Task<bool> RunQueueCommandAsync(string name, Func<Task> command)
        => QueueCommandRunner.RunAsync(
            name,
            command,
            _queue.StateRestored,
            QueueCommandRunner.DefaultRestoreWaitLimit,
            Log);

    /// <summary>Debug log, and the opt-in perf log in Release (LocalState\perf-log), so tray toast problems can be traced.</summary>
    private static void Log(string message)
    {
        DiagLog.Write("Toast", message);
        PerfLog.Write("Toast", message);
    }

    private void OnSnapshotChanged(object? sender, PlaybackSnapshot snapshot)
    {
        // Runs on the MTA playback thread; never touches the UI dispatcher.
        if (_errorPolicy.OnSnapshot(snapshot, isHiddenInTray: !_uiGate.IsUiActive, DateTimeOffset.UtcNow) is { } errorToast &&
            s_registered)
        {
            _ = ShowErrorAsync(errorToast);
        }

        var track = snapshot.CurrentTrack;
        var videoId = track?.VideoId;
        if (track is null || string.Equals(videoId, _lastSeenVideoId, StringComparison.Ordinal))
        {
            return;
        }

        if (snapshot.Status is not (PlaybackStatus.Playing or PlaybackStatus.Opening or PlaybackStatus.Buffering))
        {
            return;
        }

        _lastSeenVideoId = videoId;
        if (_uiGate.IsUiActive)
        {
            return;
        }

        // In the tray every skip says why: a Release build has no other trace (laptop QA, 2026-12-04).
        if (!s_registered)
        {
            Log($"Track changed in tray, no toast: notifications unavailable ({s_registerError ?? "not supported"})");
            return;
        }

        if (!_settings.Current.EnableBackgroundTrackToasts)
        {
            Log("Track changed in tray, no toast: turned off in Settings");
            return;
        }

        _ = ShowAsync(track);
    }

    private void OnUiResumed(object? sender, EventArgs e)
    {
        _errorPolicy.OnWindowShown();
        if (!s_registered)
        {
            return;
        }

        // The window is back: the toasts in Action Center are stale (the player shows the error itself).
        try
        {
            _ = AppNotificationManager.Default.RemoveByTagAndGroupAsync(Tag, Group);
            _ = AppNotificationManager.Default.RemoveByTagAndGroupAsync(ErrorTag, Group);
        }
        catch
        {
            // Best effort.
        }
    }

    private async Task ShowAsync(Track track)
    {
        try
        {
            var builder = new AppNotificationBuilder()
                .AddArgument(ActionKey, "open")
                .AddText(track.Title)
                .AddText(string.IsNullOrWhiteSpace(track.ArtistsDisplay) ? "Boombox Deck" : track.ArtistsDisplay)
                .SetAttributionText(Loc.Get("Toast_Attribution"))
                .MuteAudio()
                .SetTag(Tag)
                .SetGroup(Group)
                .AddButton(new AppNotificationButton(Loc.Get("Shell_Previous")).AddArgument(ActionKey, "prev"))
                .AddButton(new AppNotificationButton(Loc.Get("Shell_Next")).AddArgument(ActionKey, "next"));

            var artPath = await GetLocalArtworkPathAsync(track.ThumbnailUrl).ConfigureAwait(false);
            if (artPath is not null)
            {
                builder.SetAppLogoOverride(new Uri(artPath), AppNotificationImageCrop.Default);
            }

            if (_disposed || _uiGate.IsUiActive)
            {
                Log("Now-playing toast dropped: window shown again while its artwork loaded");
                return;
            }

            // The track failed while its artwork loaded: the error toast is (or will be) up, and a
            // "now playing" toast popping up after it would claim the failed track plays.
            if (_engine.CurrentSnapshot is { Status: PlaybackStatus.Error, CurrentTrack.VideoId: var failedId } &&
                string.Equals(failedId, track.VideoId, StringComparison.Ordinal))
            {
                return;
            }

            var notification = builder.BuildNotification();
            notification.ExpiresOnReboot = true;
            AppNotificationManager.Default.Show(notification);
            Log($"Now-playing toast shown (id={notification.Id}, art={(artPath is not null ? "local" : "none")})");
        }
        catch (Exception ex)
        {
            Log($"Showing now-playing toast failed: 0x{ex.HResult:X8} {ex.Message}");
        }
    }

    private async Task ShowErrorAsync(PlaybackErrorToast toast)
    {
        try
        {
            var track = toast.Track;
            var title = toast.FailureCount > 1
                ? Loc.Format("Toast_PlaybackFailedManyFormat", toast.FailureCount)
                : Loc.Get("Playback_FailedTitle");
            var trackLine = string.IsNullOrWhiteSpace(track.ArtistsDisplay)
                ? track.Title
                : $"{track.Title} · {track.ArtistsDisplay}";

            var builder = new AppNotificationBuilder()
                .AddArgument(ActionKey, "open")
                .AddText(title)
                .AddText(trackLine)
                .AddText(toast.Reason)
                .SetAttributionText(Loc.Get("Toast_PlaybackErrorAttribution"))
                .MuteAudio()
                .SetTag(ErrorTag)
                .SetGroup(Group);

            var artPath = await GetLocalArtworkPathAsync(track.ThumbnailUrl).ConfigureAwait(false);
            if (artPath is not null)
            {
                builder.SetAppLogoOverride(new Uri(artPath), AppNotificationImageCrop.Default);
            }

            if (_disposed || _uiGate.IsUiActive)
            {
                return;
            }

            // The now-playing toast would still claim the failed track is playing.
            _ = AppNotificationManager.Default.RemoveByTagAndGroupAsync(Tag, Group);

            var notification = builder.BuildNotification();
            notification.ExpiresOnReboot = true;

            // A failure in a burst updates the toast already up instead of popping up again.
            notification.SuppressDisplay = toast.Silent;
            AppNotificationManager.Default.Show(notification);
            DiagLog.Write("Toast", $"Playback error toast shown (count={toast.FailureCount}, silent={toast.Silent}): {toast.Reason}");
        }
        catch (Exception ex)
        {
            DiagLog.Write("Toast", $"Showing playback error toast failed: {ex.Message}");
        }
    }

    /// <summary>Toast images must be local files; reuse the artwork disk cache, with an image extension.</summary>
    private static async Task<string?> GetLocalArtworkPathAsync(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var cached = await CachedArtworkImage.GetOrDownloadArtworkPathAsync(url).ConfigureAwait(false);
        if (cached is null)
        {
            return null;
        }

        var jpgPath = Path.ChangeExtension(cached, ".jpg");
        try
        {
            if (!File.Exists(jpgPath))
            {
                File.Copy(cached, jpgPath, overwrite: true);
            }

            return jpgPath;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _engine.SnapshotChanged -= OnSnapshotChanged;
        _uiGate.Resumed -= OnUiResumed;
        lock (s_pendingGate)
        {
            if (ReferenceEquals(s_instance, this))
            {
                s_instance = null;
            }
        }
    }
}
