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

        _mainInstance.Activated += OnAppInstanceActivated;
    }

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

        services.AddSingleton<AudioPlaybackEngine>(sp =>
        {
            var streamHttp = new HttpClient(new SocketsHttpHandler
            {
                UseCookies = false,
                AutomaticDecompression = DecompressionMethods.None,
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                EnableMultipleHttp2Connections = true
            }, disposeHandler: true)
            {
                Timeout = TimeSpan.FromSeconds(30)
            };

            var settings = sp.GetRequiredService<SettingsStore>().Current;
            var engine = new AudioPlaybackEngine(
                sp.GetRequiredService<IStreamResolver>(),
                streamHttp,
                sp.GetRequiredService<CodecCapabilityProbe>(),
                sp.GetRequiredService<PlaybackTelemetryReporter>())
            {
                StreamingQuality = settings.StreamingQuality,
                CodecPreference = settings.CodecPreference,
                EnableLoudnessNormalization = settings.EnableLoudnessNormalization
            };

            if (!string.IsNullOrWhiteSpace(settings.PreferredAudioDeviceId))
            {
                _ = engine.SetAudioDeviceAsync(settings.PreferredAudioDeviceId);
            }

            return engine;
        });
        services.AddSingleton<IAudioPlaybackEngine>(sp => sp.GetRequiredService<AudioPlaybackEngine>());
        services.AddSingleton<DeferredPlaybackQueueController>();
        services.AddSingleton<IQueueService>(sp => sp.GetRequiredService<DeferredPlaybackQueueController>());
        services.AddSingleton<SmtcIntegrationBridge>();
        services.AddSingleton<TrackLikeService>();

        // ViewModels (Phase 1.5 + Phase 2)
        services.AddSingleton<PlayerBarViewModel>();
        services.AddSingleton<QueueViewModel>();
        services.AddSingleton<AuthGateViewModel>();
        services.AddSingleton<ShellViewModel>();
        services.AddTransient<HomeViewModel>();
        services.AddTransient<ExploreViewModel>();
        services.AddTransient<LibraryViewModel>();
        services.AddTransient<CollectionDetailViewModel>();
        services.AddTransient<ArtistDetailViewModel>();
        services.AddTransient<SearchViewModel>();
        services.AddTransient<SettingsViewModel>();

        return services.BuildServiceProvider();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Boombox.Core.DiagLog.Reset();
        Services.GetRequiredService<BoomboxDatabase>().EnsureInitialized();
        _ = EphemeralWebViewLoginService.SweepOrphanedProfilesAsync();
        _ = Task.Run(CachingRandomAccessStream.SweepOrphanedCacheFiles);
        _ = Services.GetRequiredService<CodecCapabilityProbe>().ProbeAsync();
        _smtcBridge = Services.GetRequiredService<SmtcIntegrationBridge>();

        _window = new MainWindow();

        // Apply saved theme immediately on startup
        var savedTheme = Services.GetRequiredService<SettingsStore>().Current.Theme;
        var theme = savedTheme switch
        {
            "Light" => ElementTheme.Light,
            "Dark" => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        _window.ApplyTheme(theme);

        _window.Activate();
        if (_startMinimizedToTray)
        {
            // Started at sign-in by the StartupTask. There is no tray icon yet, so a hidden
            // window would leave an unreachable process: start minimized on the taskbar instead.
            if (_window.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
            {
                presenter.Minimize();
            }
        }
    }

    private void OnAppInstanceActivated(object? sender, AppActivationArguments e)
    {
        // A second launch was redirected here; it may carry --play-query (e.g. from a jump list).
        var playQuery = e.Kind == ExtendedActivationKind.Launch &&
                        e.Data is Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs launchArgs
            ? Program.ParsePlayQuery(launchArgs.Arguments)
            : null;

        UiDispatcher?.TryEnqueue(() =>
        {
            if (_window is null)
            {
                return;
            }

            if (_window.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized } presenter)
            {
                presenter.Restore();
            }

            _window.AppWindow.Show();
            _window.Activate();

            if (!string.IsNullOrWhiteSpace(playQuery))
            {
                _window.RequestPlayQuery(playQuery);
            }
        });
    }
}
