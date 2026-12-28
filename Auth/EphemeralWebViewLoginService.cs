using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Boombox.Core.Models;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Windows.Graphics;
using Windows.Storage;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace Boombox.Auth;

public sealed record WebViewLoginResult(
    IReadOnlyList<StoredCookie> Cookies,
    AuthBootstrapMetadata Metadata);

internal sealed record YtCfgBootstrapPayload(
    [property: JsonPropertyName("loggedIn")] bool LoggedIn,
    [property: JsonPropertyName("dataSyncId")] string? DataSyncId,
    [property: JsonPropertyName("visitorData")] string? VisitorData,
    [property: JsonPropertyName("clientVersion")] string? ClientVersion,
    [property: JsonPropertyName("apiKey")] string? ApiKey);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(YtCfgBootstrapPayload))]
internal sealed partial class WebViewBridgeJsonContext : JsonSerializerContext;

public sealed class EphemeralWebViewLoginService
{
    private const string EphemeralFolderName = "WebView2Ephemeral";

    /// <summary>
    /// Turns off device-bound sessions. Google binds a sign-in to a key that only the browser holds
    /// (<c>__Secure-1PSIDRTS</c>, renewed every 10 minutes). The app keeps the cookies and deletes the
    /// browser profile, key included, so such a session can't be renewed and Google ends it within hours.
    /// Without the feature Google issues an ordinary session.
    /// </summary>
    internal const string GoogleSessionBrowserArguments =
        "--disable-features=DeviceBoundSessions,EnableBoundSessionCredentials";

    private static readonly Uri LoginEntryUri = new(
        "https://accounts.google.com/ServiceLogin?service=youtube&uilel=3&passive=true" +
        "&continue=https%3A%2F%2Fmusic.youtube.com%2F");

    private static readonly HashSet<string> SignInHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "accounts.google.com",
        "accounts.youtube.com"
    };

    private static readonly HashSet<string> HelpHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "support.google.com",
        "policies.google.com"
    };

    private static readonly string[] CookieQueryUris =
    [
        "https://music.youtube.com",
        "https://www.youtube.com",
        "https://accounts.google.com"
    ];

    private static readonly HashSet<string> AllowedCookieDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        ".youtube.com", "youtube.com", "music.youtube.com", "www.youtube.com", "accounts.youtube.com",
        ".google.com", "google.com", "accounts.google.com"
    };

    private static readonly string[] DisallowedMusicPaths =
    [
        "/signin", "/accounts", "/logout", "/error", "/consent"
    ];

    // Sign-in profile folders that exist now, with their browser; deleted at exit if still there.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, LoginSession> s_profilesInUse = new();

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _shutdownCts = new();
    private LoginSession? _active;

    public static Task SweepOrphanedProfilesAsync()
    {
        // Snapshot the leftovers now, before anything in this session can create a profile;
        // a sweep that lists the folder later could delete a pot-/login- profile in use.
        string[] orphans;
        try
        {
            var root = Path.Combine(Boombox.Storage.AppDataPaths.GetLocalCacheFolderPath(), EphemeralFolderName);
            orphans = Directory.Exists(root) ? Directory.GetDirectories(root) : [];
        }
        catch
        {
            return Task.CompletedTask;
        }

        if (orphans.Length == 0)
        {
            return Task.CompletedTask;
        }

        return Task.Run(() =>
        {
            foreach (var dir in orphans)
            {
                try
                {
                    TryDeleteDirectorySafe(dir);
                }
                catch
                {
                    // Best-effort startup cleanup.
                }
            }
        });
    }

    /// <summary>
    /// Closes the sign-in window now and makes every running or later sign-in end without a result.
    /// Call on the UI thread while the app quits, before the main window closes: the sign-in window
    /// is owned by the main window, and if Windows destroys it with its owner, WinUI still counts it
    /// as open and the process never exits. Its profile folder is deleted by
    /// <see cref="CleanUpAfterShutdown"/> once the UI thread has stopped.
    /// </summary>
    public void Shutdown()
    {
        if (!_shutdownCts.IsCancellationRequested)
        {
            _shutdownCts.Cancel();
        }

        if (Volatile.Read(ref _active) is { } session)
        {
            TearDownWindow(session);
        }
    }

    /// <summary>
    /// After the UI thread has stopped: waits (within <paramref name="budget"/>) for the browser of
    /// any sign-in that was still open and deletes its profile folder. What's left is swept at the
    /// next start.
    /// </summary>
    public static void CleanUpAfterShutdown(TimeSpan budget)
    {
        var deadline = Stopwatch.StartNew();
        foreach (var (folder, session) in s_profilesInUse)
        {
            try
            {
                var pid = Volatile.Read(ref session.BrowserPid);
                if (pid != 0)
                {
                    using var proc = Process.GetProcessById((int)pid);
                    var remaining = budget - deadline.Elapsed;
                    if (remaining > TimeSpan.Zero)
                    {
                        proc.WaitForExit(remaining);
                    }
                }
            }
            catch
            {
                // Already gone.
            }

            while (!TryDeleteDirectorySafe(folder) && deadline.Elapsed < budget)
            {
                Thread.Sleep(100);
            }

            s_profilesInUse.TryRemove(folder, out _);
        }
    }

    /// <param name="owner">
    /// The window that asks to sign in. The sign-in window stays above it and opens beside its centre.
    /// </param>
    public async Task<WebViewLoginResult?> SignInAsync(
        DispatcherQueue uiDispatcher,
        WindowId? owner = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(CoreWebView2Environment.GetAvailableBrowserVersionString()))
        {
            throw new InvalidOperationException("Microsoft Edge WebView2 Runtime is not installed.");
        }

        if (_shutdownCts.IsCancellationRequested)
        {
            return null;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
        try
        {
            await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        var udfPath = Path.Combine(
            Boombox.Storage.AppDataPaths.GetLocalCacheFolderPath(),
            EphemeralFolderName,
            $"login-{Guid.NewGuid():N}");
        var session = new LoginSession();
        s_profilesInUse[udfPath] = session;

        try
        {
            Directory.CreateDirectory(udfPath);
            Volatile.Write(ref _active, session);
            return await RunIsolatedLoginWindowAsync(uiDispatcher, udfPath, owner, session, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // The app is quitting: a cancelled sign-in, not an error.
            return null;
        }
        finally
        {
            Interlocked.CompareExchange(ref _active, null, session);
            await DeleteDirectoryWithRetryAsync(udfPath).ConfigureAwait(false);
            if (!Directory.Exists(udfPath))
            {
                s_profilesInUse.TryRemove(udfPath, out _);
            }

            _gate.Release();
        }
    }

    /// <summary>One sign-in window. Window and WebView are only touched on the UI thread.</summary>
    private sealed class LoginSession
    {
        public Window? Window;
        public WebView2? WebView;
        public uint BrowserPid;

        /// <summary>The user closed the window.</summary>
        public bool WindowClosed;

        /// <summary>The window was closed by the app; nothing may create it again.</summary>
        public bool TornDown;
    }

    /// <summary>UI thread only. Idempotent.</summary>
    private static void TearDownWindow(LoginSession session)
    {
        if (session.TornDown)
        {
            return;
        }

        session.TornDown = true;
        try
        {
            if (session.WebView?.CoreWebView2 is { } core)
            {
                try { core.Stop(); } catch { }
                try { core.CookieManager.DeleteAllCookies(); } catch { }
            }

            session.WebView?.Close();

            if (session.Window is { } window && !session.WindowClosed)
            {
                window.Content = null;
                window.Close();
            }
        }
        catch
        {
            // Best-effort UI teardown.
        }
        finally
        {
            session.WebView = null;
            session.Window = null;
        }
    }

    private static async Task<WebViewLoginResult?> RunIsolatedLoginWindowAsync(
        DispatcherQueue uiDispatcher,
        string udfPath,
        WindowId? owner,
        LoginSession session,
        CancellationToken cancellationToken)
    {
        var resultTcs = new TaskCompletionSource<WebViewLoginResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var processExitedTcs = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        var initTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        CoreWebView2Environment? env = null;
        var completing = 0;

        void OnBrowserProcessExited(CoreWebView2Environment sender, CoreWebView2BrowserProcessExitedEventArgs args)
        {
            processExitedTcs.TrySetResult(args.BrowserProcessId);
        }

        // Cancel (or the app quitting) ends both waits below, even if the UI thread never runs the
        // queued work again.
        using var ctr = cancellationToken.Register(() =>
        {
            initTcs.TrySetCanceled(cancellationToken);
            resultTcs.TrySetCanceled(cancellationToken);
        });

        var initQueued = uiDispatcher.TryEnqueue(async () =>
        {
            try
            {
                if (session.TornDown)
                {
                    initTcs.TrySetResult();
                    return;
                }

                var envOptions = new CoreWebView2EnvironmentOptions
                {
                    Language = CultureInfo.CurrentUICulture.Name,
                    ExclusiveUserDataFolderAccess = true,
                    AllowSingleSignOnUsingOSPrimaryAccount = false,
                    AdditionalBrowserArguments = GoogleSessionBrowserArguments,
                    IsCustomCrashReportingEnabled = true
                };

                env = await CoreWebView2Environment.CreateWithOptionsAsync(
                    browserExecutableFolder: string.Empty,
                    userDataFolder: udfPath,
                    options: envOptions);

                env.BrowserProcessExited += OnBrowserProcessExited;

                // Cancelled or quitting while the environment started: don't open a window now.
                if (session.TornDown)
                {
                    initTcs.TrySetResult();
                    resultTcs.TrySetResult(null);
                    return;
                }

                var controllerOptions = env.CreateCoreWebView2ControllerOptions();
                controllerOptions.IsInPrivateModeEnabled = true;
                controllerOptions.ProfileName = "boombox-ephemeral-auth";

                var webView = new WebView2();
                var loginWindow = new Window
                {
                    Title = Boombox.Core.Loc.Get("LoginWindow_Title"),
                    Content = webView
                };
                session.WebView = webView;
                session.Window = loginWindow;
                loginWindow.AppWindow.SetIcon("Assets/AppIcon.ico");

                var hwnd = Win32Interop.GetWindowFromWindowId(loginWindow.AppWindow.Id);
                var dpiScale = PInvoke.GetDpiForWindow(new HWND(hwnd)) / 96.0;
                if (dpiScale <= 0)
                {
                    dpiScale = 1.0;
                }

                var size = new SizeInt32((int)(520 * dpiScale), (int)(700 * dpiScale));
                if (owner is { } ownerId && AppWindow.GetFromWindowId(ownerId) is { } ownerWindow)
                {
                    // GWLP_HWNDPARENT sets the owner of a top-level window: it stays above the owner and
                    // closes with it. There's no WinUI API to give an existing Window an owner.
                    PInvoke.SetWindowLongPtr(
                        new HWND(hwnd),
                        Windows.Win32.UI.WindowsAndMessaging.WINDOW_LONG_PTR_INDEX.GWLP_HWNDPARENT,
                        Win32Interop.GetWindowFromWindowId(ownerId));

                    // Beside the owner's sign-in panel, so its Cancel button stays visible.
                    var area = DisplayArea.GetFromWindowId(ownerId, DisplayAreaFallback.Nearest).WorkArea;
                    var placed = Boombox.Integration.WindowLifecyclePolicy.PlaceSignInWindow(
                        new Boombox.Integration.PixelRect(ownerWindow.Position.X, ownerWindow.Position.Y, ownerWindow.Size.Width, ownerWindow.Size.Height),
                        size.Width,
                        size.Height,
                        new Boombox.Integration.PixelRect(area.X, area.Y, area.Width, area.Height),
                        (int)(Boombox.Integration.WindowLifecyclePolicy.AuthPanelHalfWidthDip * dpiScale));
                    loginWindow.AppWindow.MoveAndResize(new RectInt32(placed.X, placed.Y, placed.Width, placed.Height));
                }
                else
                {
                    loginWindow.AppWindow.Resize(size);
                }

                loginWindow.Closed += (_, _) =>
                {
                    session.WindowClosed = true;
                    resultTcs.TrySetResult(null);
                };
                loginWindow.Activate();

                // The click came from this app, so Windows lets it take the foreground.
                PInvoke.SetForegroundWindow(new HWND(hwnd));

                await webView.EnsureCoreWebView2Async(env, controllerOptions);
                if (session.TornDown || session.WindowClosed)
                {
                    initTcs.TrySetResult();
                    resultTcs.TrySetResult(null);
                    return;
                }

                var core = webView.CoreWebView2;
                Volatile.Write(ref session.BrowserPid, core.BrowserProcessId);

                core.Settings.AreDevToolsEnabled = false;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.AreBrowserAcceleratorKeysEnabled = false;
                core.Profile.IsPasswordAutosaveEnabled = false;
                core.Profile.IsGeneralAutofillEnabled = false;

                // The teardown only closes this window, so nothing may open another one. Sign-in
                // pages continue here; Google's help and policy links open in the browser.
                core.NewWindowRequested += (sender, e) =>
                {
                    e.Handled = true;
                    if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var target) || target.Scheme != Uri.UriSchemeHttps)
                    {
                        return;
                    }

                    if (SignInHosts.Contains(target.Host))
                    {
                        core.Navigate(target.AbsoluteUri);
                    }
                    else if (e.IsUserInitiated && HelpHosts.Contains(target.Host))
                    {
                        _ = Windows.System.Launcher.LaunchUriAsync(target);
                    }
                };
                core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;

                async Task TryCompleteLoginAsync()
                {
                    if (Volatile.Read(ref completing) != 0)
                    {
                        return;
                    }

                    if (!Uri.TryCreate(core.Source, UriKind.Absolute, out var currentUri) ||
                        !IsMusicHomeReached(currentUri))
                    {
                        return;
                    }

                    var musicCookies = await core.CookieManager.GetCookiesAsync("https://music.youtube.com");
                    if (!HasRequiredAuthCookies(musicCookies))
                    {
                        return;
                    }

                    var ytcfg = await TryReadYtCfgAsync(core);
                    if (ytcfg is null || !ytcfg.LoggedIn)
                    {
                        return;
                    }

                    if (Interlocked.CompareExchange(ref completing, 1, 0) != 0)
                    {
                        return;
                    }

                    var allCookies = await ExtractAllowedCookiesAsync(core.CookieManager);
                    var metadata = new AuthBootstrapMetadata(
                        DataSyncId: ytcfg.DataSyncId,
                        VisitorData: ytcfg.VisitorData,
                        ClientVersion: ytcfg.ClientVersion,
                        ApiKey: ytcfg.ApiKey);

                    resultTcs.TrySetResult(new WebViewLoginResult(allCookies, metadata));
                }

                core.NavigationCompleted += async (_, _) =>
                {
                    try { await TryCompleteLoginAsync(); } catch { }
                };

                core.SourceChanged += async (_, _) =>
                {
                    try { await TryCompleteLoginAsync(); } catch { }
                };

                core.Navigate(LoginEntryUri.AbsoluteUri);
                initTcs.TrySetResult();
            }
            catch (Exception) when (session.WindowClosed || session.TornDown)
            {
                // The sign-in window was closed (by the user, a cancel or the app quitting) while
                // WebView2 was still starting: that's a cancelled sign-in, not an error.
                initTcs.TrySetResult();
                resultTcs.TrySetResult(null);
            }
            catch (Exception ex)
            {
                initTcs.TrySetException(ex);
                resultTcs.TrySetException(ex);
            }
        });

        if (!initQueued)
        {
            // UI thread gone (app closing): nothing was created.
            return null;
        }

        WebViewLoginResult? loginResult = null;
        try
        {
            // Inside the try so a failed initialization still runs the teardown below.
            await initTcs.Task.ConfigureAwait(false);
            loginResult = await resultTcs.Task.ConfigureAwait(false);
        }
        finally
        {
            // Deterministic 6-step Zero Residual RAM teardown.
            var closeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var closeQueued = uiDispatcher.TryEnqueue(() =>
            {
                TearDownWindow(session);
                closeTcs.TrySetResult();
            });

            var closed = false;
            if (closeQueued)
            {
                try
                {
                    // A UI thread that is shutting down may accept the work and never run it.
                    await closeTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    closed = true;
                }
                catch (TimeoutException)
                {
                }
            }

            if (env is { } environment)
            {
                try
                {
                    if (closed)
                    {
                        await processExitedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    }
                    else
                    {
                        await WaitForPidExitBestEffortAsync(Volatile.Read(ref session.BrowserPid)).ConfigureAwait(false);
                    }
                }
                catch (TimeoutException)
                {
                    await WaitForPidExitBestEffortAsync(Volatile.Read(ref session.BrowserPid)).ConfigureAwait(false);
                }
                finally
                {
                    environment.BrowserProcessExited -= OnBrowserProcessExited;
                    env = null;
                }
            }
        }

        return loginResult;
    }

    internal static async Task<IReadOnlyList<StoredCookie>> ExtractAllowedCookiesAsync(CoreWebView2CookieManager cookieManager)
    {
        var map = new Dictionary<(string Name, string Domain, string Path), StoredCookie>();
        foreach (var queryUri in CookieQueryUris)
        {
            var list = await cookieManager.GetCookiesAsync(queryUri);
            foreach (var c in list)
            {
                if (string.IsNullOrEmpty(c.Name) || !AllowedCookieDomains.Contains(c.Domain))
                {
                    continue;
                }

                var expires = c.IsSession || double.IsNaN(c.Expires) || double.IsInfinity(c.Expires) || c.Expires <= 0
                    ? -1.0
                    : c.Expires;

                var path = string.IsNullOrEmpty(c.Path) ? "/" : c.Path;
                var key = (c.Name, c.Domain.ToLowerInvariant(), path);
                map[key] = new StoredCookie(
                    Name: c.Name,
                    Value: c.Value,
                    Domain: c.Domain,
                    Path: path,
                    ExpiresUnixSeconds: expires,
                    IsSecure: c.IsSecure,
                    IsHttpOnly: c.IsHttpOnly,
                    SameSite: (int)c.SameSite);
            }
        }

        return map.Values.ToList();
    }

    private static bool IsMusicHomeReached(Uri uri)
    {
        if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !uri.Host.Equals("music.youtube.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var path = uri.AbsolutePath;
        foreach (var blocked in DisallowedMusicPaths)
        {
            if (path.StartsWith(blocked, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasRequiredAuthCookies(IReadOnlyList<CoreWebView2Cookie> cookies)
    {
        var hasSapisid = false;
        var hasSid = false;
        var hasLoginInfo = false;

        foreach (var c in cookies)
        {
            if (string.IsNullOrEmpty(c.Value))
            {
                continue;
            }

            if (c.Name is "SAPISID" or "__Secure-3PAPISID" or "__Secure-1PAPISID")
            {
                hasSapisid = true;
            }
            else if (c.Name is "SID" or "__Secure-3PSID" or "__Secure-1PSID")
            {
                hasSid = true;
            }
            else if (c.Name == "LOGIN_INFO" && c.Value.Length > 10)
            {
                hasLoginInfo = true;
            }
        }

        return hasSapisid && hasSid && hasLoginInfo;
    }

    private static async Task<YtCfgBootstrapPayload?> TryReadYtCfgAsync(CoreWebView2 core)
    {
        const string script = """
            (() => {
              const cfg = window.ytcfg;
              if (!cfg || typeof cfg.get !== 'function') return null;
              return {
                loggedIn: Boolean(cfg.get('LOGGED_IN')),
                dataSyncId: cfg.get('DATASYNC_ID') || null,
                visitorData: cfg.get('VISITOR_DATA') || null,
                clientVersion: cfg.get('INNERTUBE_CLIENT_VERSION') || null,
                apiKey: cfg.get('INNERTUBE_API_KEY') || null
              };
            })()
            """;

        var rawJson = await core.ExecuteScriptAsync(script);
        if (string.IsNullOrWhiteSpace(rawJson) || rawJson == "null")
        {
            return null;
        }

        return JsonSerializer.Deserialize(rawJson, WebViewBridgeJsonContext.Default.YtCfgBootstrapPayload);
    }

    internal static async Task WaitForPidExitBestEffortAsync(uint pid)
    {
        if (pid == 0)
        {
            return;
        }

        try
        {
            using var proc = Process.GetProcessById((int)pid);
            if (!proc.HasExited)
            {
                await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
        }
        catch
        {
            // Process already exited.
        }
    }

    internal static async Task DeleteDirectoryWithRetryAsync(string path)
    {
        int[] delaysMs = [100, 300, 700];
        for (var i = 0; i <= delaysMs.Length; i++)
        {
            if (TryDeleteDirectorySafe(path))
            {
                return;
            }

            if (i < delaysMs.Length)
            {
                await Task.Delay(delaysMs[i]).ConfigureAwait(false);
            }
        }
    }

    private static bool TryDeleteDirectorySafe(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }
}
