using System.Net;
using Boombox.Auth;
using Boombox.Core.Abstractions;
using Boombox.InnerTube;
using Boombox.InnerTube.Streaming;
using Boombox.InnerTube.Telemetry;
using Boombox.Integration;
using Boombox.Playback;
using Boombox.Storage;
using Boombox.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;

namespace Boombox;

public partial class App : Application
{
    private readonly AppInstance _mainInstance;
    private readonly bool _startMinimizedToTray;
    private readonly AppActivationArguments _initialActivationArgs;

    private MainWindow? _window;
    private SmtcIntegrationBridge? _smtcBridge;
    private int _servicesShutDown;
    private int _shuttingDown;
    private TrackToastNotificationService? _toastService;

    public static App CurrentApp => (App)Current;
    public IServiceProvider Services { get; }
    public MainWindow? MainWindow => _window;
    public DispatcherQueue? UiDispatcher => _window?.DispatcherQueue;
    public string? InitialPlayQuery { get; }

    public App(
        AppInstance mainInstance,
        bool startMinimizedToTray,
        AppActivationArguments initialActivationArgs,
        string? initialPlayQuery = null)
    {
        _mainInstance = mainInstance;
        _startMinimizedToTray = startMinimizedToTray;
        _initialActivationArgs = initialActivationArgs;
        InitialPlayQuery = initialPlayQuery;

        InitializeComponent();
        Services = ConfigureServices();

        // Record UI-thread failures in the diag log instead of losing them.
        UnhandledException += (_, e) => Boombox.Core.DiagLog.Write("Crash", $"Unhandled UI exception: {e.Exception}");
        DebugSettings.XamlResourceReferenceFailed += (_, e) => Boombox.Core.DiagLog.Write("Xaml", $"Resource reference failed: {e.Message}");
        DebugSettings.BindingFailed += (_, e) => Boombox.Core.DiagLog.Write("Xaml", $"Binding failed: {e.Message}");

        _mainInstance.Activated += OnAppInstanceActivated;
    }

    /// <summary>
    /// The main window is closing for good: take no more activations. The instance key is released
    /// so the next launch starts its own instance instead of being redirected to this one, whose
    /// window and services are going away (routing into them crashed with RO_E_CLOSED).
    /// </summary>
    public void BeginShutdown()
    {
        if (Interlocked.Exchange(ref _shuttingDown, 1) == 1)
        {
            return;
        }

        _mainInstance.Activated -= OnAppInstanceActivated;
        try
        {
            _mainInstance.UnregisterKey();
        }
        catch (Exception ex)
        {
            Boombox.Core.DiagLog.Write("App", $"Releasing the instance key failed: {ex.Message}");
        }
    }

    private bool IsShuttingDown => Volatile.Read(ref _shuttingDown) == 1 || _window is null or { IsClosed: true };

    /// <summary>
    /// Saves the playback queue and disposes every singleton (media player, open stream
    /// caches, SMTC, telemetry, HTTP clients). Called once when the main window closes.
    /// </summary>
    public void ShutdownServices()
    {
        if (Interlocked.Exchange(ref _servicesShutDown, 1) == 1)
        {
            return;
        }

        try
        {
            // Persist first; the controller only writes once its saved state was restored.
            Services.GetService<DeferredPlaybackQueueController>()?.Dispose();
        }
        catch
        {
            // Ignore shutdown save errors.
        }

        try
        {
            if (Services is IAsyncDisposable asyncDisposable)
            {
                // Every disposable singleton here completes synchronously; the timeout only
                // keeps a misbehaving one from hanging window close.
                asyncDisposable.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3));
            }
        }
        catch
        {
            // Ignore shutdown dispose errors.
        }
    }

    private ServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection();

        // Storage & Settings (Phase 2)
        services.AddSingleton<BoomboxDatabase>();
        services.AddSingleton<SettingsStore>();
        services.AddSingleton<PlaybackStateRepository>();
        services.AddSingleton<StreamCacheRepository>(sp => new StreamCacheRepository(
            sp.GetRequiredService<BoomboxDatabase>(),
            sp.GetRequiredService<SettingsStore>()));
        services.AddSingleton<OfflineRepository>(sp => new OfflineRepository(sp.GetRequiredService<BoomboxDatabase>()));
        services.AddSingleton<ICacheStore>(sp => sp.GetRequiredService<StreamCacheRepository>());

        // Auth & Session (03-authentication.md)
        services.AddSingleton<SapisidHashGenerator>();
        services.AddSingleton<DpapiSessionStore>();
        services.AddSingleton<AuthSessionManager>();
        services.AddSingleton<IAuthSessionProvider>(sp => sp.GetRequiredService<AuthSessionManager>());
        services.AddSingleton<EphemeralWebViewLoginService>();
        services.AddSingleton<AuthenticatedEphemeralWebViewRunner>(sp =>
            new AuthenticatedEphemeralWebViewRunner(
                sp.GetRequiredService<AuthSessionManager>(),
                () => UiDispatcher));
        services.AddSingleton<IPoTokenProvider>(sp => sp.GetRequiredService<AuthenticatedEphemeralWebViewRunner>());

        // Authenticated HttpClient for InnerTube & script fetching (UseCookies=false + rotation handler)
        services.AddSingleton<InnerTubeAuthHandler>();
        services.AddSingleton<HttpClient>(sp =>
        {
            var handler = sp.GetRequiredService<InnerTubeAuthHandler>();
            return new HttpClient(handler, disposeHandler: true)
            {
                Timeout = TimeSpan.FromSeconds(30)
            };
        });

        // InnerTube, Caching, Write APIs & Telemetry (01-innertube-api.md)
        services.AddSingleton<FeedMemoryCache>();
        services.AddSingleton<InnerTubeClient>();
        services.AddSingleton<IInnerTubeClient>(sp => sp.GetRequiredService<InnerTubeClient>());
        services.AddSingleton<InnerTubeWriteClient>();
        services.AddSingleton<IInnerTubeWriteClient>(sp => sp.GetRequiredService<InnerTubeWriteClient>());
        services.AddSingleton<PlaybackTelemetryReporter>();
        services.AddSingleton<CompositePremiumVerifier>();
        services.AddSingleton<IPremiumEntitlementVerifier>(sp => sp.GetRequiredService<CompositePremiumVerifier>());
        services.AddSingleton<PlayerScriptProvider>();
        services.AddSingleton<AcornimaJintDecipher>();

        // Native Playback, Queue & SMTC (02-native-playback.md)
        services.AddSingleton<CodecCapabilityProbe>();
        services.AddSingleton<IStreamResolver>(sp => new WebRemixStreamResolver(
            sp.GetRequiredService<InnerTubeClient>(),
            sp.GetRequiredService<PlayerScriptProvider>(),
            sp.GetRequiredService<AcornimaJintDecipher>(),
            sp.GetRequiredService<IPoTokenProvider>(),
            () => sp.GetRequiredService<CodecCapabilityProbe>().IsOpusSupported));
        services.AddSingleton<ThreeTierStreamResolver>(sp => new ThreeTierStreamResolver(
            sp.GetRequiredService<IStreamResolver>(),
            sp.GetRequiredService<OfflineRepository>(),
            sp.GetRequiredService<StreamCacheRepository>(),
            () => sp.GetRequiredService<CodecCapabilityProbe>().IsOpusSupported));

        // Audio downloads must not send account cookies, so they don't use the InnerTube client.
        static HttpClient CreateStreamHttpClient() => new(new SocketsHttpHandler
        {
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            EnableMultipleHttp2Connections = true
        }, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(30)
        };

        services.AddSingleton<AudioPlaybackEngine>(sp =>
        {
            var streamHttp = CreateStreamHttpClient();
            var settings = sp.GetRequiredService<SettingsStore>().Current;
            var engine = new AudioPlaybackEngine(
                sp.GetRequiredService<ThreeTierStreamResolver>(),
                sp.GetRequiredService<StreamCacheRepository>(),
                streamHttp,
                sp.GetRequiredService<CodecCapabilityProbe>(),
                sp.GetRequiredService<PlaybackTelemetryReporter>())
            {
                StreamingQuality = settings.StreamingQuality,
                // Always Opus first, whatever an older settings.json says: Media Foundation can't play
                // YouTube's fragmented-MP4 AAC, so "AAC first" only wasted a download before falling
                // back to Opus. AAC is still used when no Opus decoder is installed (see
                // AudioFormatPriority / docs/02-native-playback.md §3.3).
                CodecPreference = Boombox.Core.Models.CodecPreference.OpusFirst,
                EnableLoudnessNormalization = settings.EnableLoudnessNormalization
            };

            // The saved output device is applied by AudioOutputDeviceManager once enumeration completes.
            return engine;
        });
        services.AddSingleton<IAudioPlaybackEngine>(sp => sp.GetRequiredService<AudioPlaybackEngine>());
        services.AddSingleton<DeferredPlaybackQueueController>();
        services.AddSingleton<IQueueService>(sp => sp.GetRequiredService<DeferredPlaybackQueueController>());
        services.AddSingleton<SmtcIntegrationBridge>();
        services.AddSingleton<PlaybackWarmup>();
        services.AddSingleton<LyricsPrefetcher>();
        services.AddSingleton<TrackLikeService>();
        services.AddSingleton<AudioOutputDeviceManager>();

        // Synced lyrics: YTM lyrics tab -> LRCLIB -> SQLite cache (Phase 4)
        services.AddSingleton<LyricsCacheRepository>();
        services.AddSingleton<Boombox.InnerTube.Lyrics.LrcLibClient>();
        services.AddSingleton<Boombox.InnerTube.Lyrics.CompositeLyricsService>();
        services.AddSingleton<ILyricsService>(sp => sp.GetRequiredService<Boombox.InnerTube.Lyrics.CompositeLyricsService>());

        // Offline downloads and playlist sync (Phase 4)
        services.AddSingleton<OfflineSyncService>(sp =>
        {
            var repository = sp.GetRequiredService<OfflineRepository>();
            var codecProbe = sp.GetRequiredService<CodecCapabilityProbe>();
            var lyrics = sp.GetRequiredService<ILyricsService>();
            return new OfflineSyncService(
                repository,
                new OfflineDownloader(
                    sp.GetRequiredService<IStreamResolver>(),
                    sp.GetRequiredService<StreamCacheRepository>(),
                    CreateStreamHttpClient(),
                    () => codecProbe.IsOpusSupported,
                    repository.AudioDirectory),
                sp.GetRequiredService<IInnerTubeClient>(),
                () => sp.GetRequiredService<AuthSessionManager>().Metadata?.DataSyncId,
                () => sp.GetRequiredService<SettingsStore>().Current,
                async (artworkUrl, track) =>
                {
                    if (!string.IsNullOrWhiteSpace(artworkUrl) &&
                        await Boombox.Controls.CachedArtworkImage.GetOrDownloadArtworkPathAsync(artworkUrl).ConfigureAwait(false) is { } path)
                    {
                        repository.SaveArtwork(artworkUrl, path);
                    }

                    if (track is not null)
                    {
                        await lyrics.GetLyricsAsync(track).ConfigureAwait(false); // Fills the lyrics cache.
                    }
                });
        });
        services.AddSingleton<IOfflineSyncService>(sp => sp.GetRequiredService<OfflineSyncService>());
        services.AddSingleton<DataSaverMonitor>();

        // Windows 11 shell integration & two-stage tray power saving (Phase 3)
        services.AddSingleton<Boombox.Core.UiActivityGate>();
        services.AddSingleton<IdleMemoryController>();
        services.AddSingleton<IIdleMemoryController>(sp => sp.GetRequiredService<IdleMemoryController>());
        services.AddSingleton<NavigationStateStore>();
        services.AddSingleton<JumpListService>();
        services.AddSingleton<StartupTaskService>();
        services.AddSingleton<TrackToastNotificationService>();

        // ViewModels (Phase 1.5 + Phase 2)
        services.AddSingleton<PlayerBarViewModel>();
        services.AddSingleton<QueueViewModel>();
        services.AddSingleton<RelatedViewModel>();
        services.AddSingleton<LyricsViewModel>();
        services.AddSingleton<AuthGateViewModel>();
        services.AddSingleton<ShellViewModel>();
        services.AddTransient<HomeViewModel>();
        services.AddTransient<ExploreViewModel>();
        services.AddTransient<LibraryViewModel>();
        services.AddTransient<CollectionDetailViewModel>();
        services.AddTransient<ArtistDetailViewModel>();
        services.AddTransient<SearchViewModel>();
        services.AddTransient<SettingsViewModel>();
        services.AddTransient<OfflineViewModel>();

        return services.BuildServiceProvider();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Boombox.Core.DiagLog.Reset();
        Services.GetRequiredService<BoomboxDatabase>().EnsureInitialized();
        _ = EphemeralWebViewLoginService.SweepOrphanedProfilesAsync();
        _ = Task.Run(() =>
        {
            CachingRandomAccessStream.SweepOrphanedCacheFiles();
            Services.GetRequiredService<StreamCacheRepository>().Reconcile();
        });
        _ = Services.GetRequiredService<CodecCapabilityProbe>().ProbeAsync();
        try
        {
            _smtcBridge = Services.GetRequiredService<SmtcIntegrationBridge>();
        }
        catch (Exception ex)
        {
            // Media keys / the Windows media flyout are optional; playback works without them.
            Boombox.Core.DiagLog.Write("Smtc", $"System media controls unavailable: {ex}");
        }
        Services.GetRequiredService<LyricsPrefetcher>();
        Services.GetRequiredService<DataSaverMonitor>(); // Sets the streaming quality before the first track.
        Services.GetRequiredService<AudioOutputDeviceManager>().Start();

        _window = new MainWindow();
        _window.InitializeShellIntegration();

        _toastService = Services.GetRequiredService<TrackToastNotificationService>();
        _toastService.OpenWindowRequested += OnToastOpenWindowRequested;
        _ = Services.GetRequiredService<JumpListService>().RefreshAsync();

        // Apply saved theme immediately on startup
        var savedTheme = Services.GetRequiredService<SettingsStore>().Current.Theme;
        var theme = savedTheme switch
        {
            "Light" => ElementTheme.Light,
            "Dark" => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        _window.ApplyTheme(theme);

        if (_startMinimizedToTray)
        {
            // Startup task: start quietly in the tray (Stage 1 → Stage 2 after the idle window).
            Services.GetRequiredService<IdleMemoryController>().EnterTrayStage1();
        }
        else
        {
            _window.Activate();
        }

        RouteActivation(ReadActivation(_initialActivationArgs), args.Arguments, isInitial: true);
    }

    private void OnAppInstanceActivated(object? sender, AppActivationArguments e)
    {
        // Redirected from a second launch (Start menu, JumpList, toast); arrives off the UI thread.
        if (IsShuttingDown)
        {
            return;
        }

        // Read the arguments now, while the launching instance still waits for the redirect.
        var request = ReadActivation(e);
        UiDispatcher?.TryEnqueue(() =>
        {
            if (!IsShuttingDown)
            {
                RouteActivation(request, launchArguments: null, isInitial: false);
            }
        });
    }

    private static ActivationRequest ReadActivation(AppActivationArguments activation)
        => ActivationRequest.Capture(
            () => activation.Kind switch
            {
                ExtendedActivationKind.AppNotification when
                    ActivationData.AsNotificationArgs(activation.Data) is { } toastArgs
                    => new ActivationRequest(
                        ActivationRequestKind.AppNotification,
                        NotificationArguments: new Dictionary<string, string>(toastArgs.Arguments)),
                ExtendedActivationKind.Launch => new ActivationRequest(
                    ActivationRequestKind.Launch,
                    LaunchArguments: ActivationData.AsLaunchArgs(activation.Data)?.Arguments),
                ExtendedActivationKind.StartupTask => new ActivationRequest(ActivationRequestKind.StartupTask),
                _ => new ActivationRequest(ActivationRequestKind.Other)
            },
            ex => Boombox.Core.DiagLog.Write("Activation", $"Activation arguments unreadable, treating as a launch: {ex.Message}"));

    private void OnToastOpenWindowRequested(object? sender, EventArgs e)
    {
        UiDispatcher?.TryEnqueue(() =>
        {
            if (!IsShuttingDown)
            {
                Services.GetRequiredService<IdleMemoryController>().RestoreFromTray();
            }
        });
    }

    private void RouteActivation(ActivationRequest activation, string? launchArguments, bool isInitial)
    {
        if (_window is null)
        {
            return;
        }

        if (activation is { Kind: ActivationRequestKind.AppNotification, NotificationArguments: { } toastArguments })
        {
            TrackToastNotificationService.HandleColdActivation(toastArguments);
            return;
        }

        var arguments = launchArguments;
        if (activation.Kind == ActivationRequestKind.Launch && string.IsNullOrWhiteSpace(arguments))
        {
            arguments = activation.LaunchArguments;
        }

        if (JumpListArguments.TryParse(arguments, out var target) && target is not null)
        {
            _window.HandleJump(target);
            return;
        }

        if (!isInitial && activation.Kind != ActivationRequestKind.StartupTask)
        {
            Services.GetRequiredService<IdleMemoryController>().RestoreFromTray();

            // A redirected second launch may carry --play-query; the initial launch's query is
            // handled by MainWindow once the shell is shown.
            if (Program.ParsePlayQuery(arguments) is { } playQuery)
            {
                _window.RequestPlayQuery(playQuery);
            }
        }
    }
}
