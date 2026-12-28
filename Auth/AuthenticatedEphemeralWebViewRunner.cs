using System.Globalization;
using System.Text.Json;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Microsoft.UI.Dispatching;
using Microsoft.Web.WebView2.Core;
using Windows.Storage;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Boombox.Auth;

/// <summary>
/// Ephemeral invisible WebView2 host (HWND_MESSAGE) used solely to mint a session-bound BotGuard PO Token
/// and write back any cookies rotated by Google during execution before completely exiting the browser process.
/// </summary>
public sealed class AuthenticatedEphemeralWebViewRunner : IPoTokenProvider
{
    private const string EphemeralFolderName = "WebView2Ephemeral";
    private readonly AuthSessionManager _sessionManager;
    private readonly Func<DispatcherQueue?> _uiDispatcherProvider;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private PoTokenResult? _cachedToken;

    // Cancelled on sign-out / session invalidation so an in-flight mint stops early.
    private CancellationTokenSource _sessionCts = new();

    public AuthenticatedEphemeralWebViewRunner(
        AuthSessionManager sessionManager,
        Func<DispatcherQueue?> uiDispatcherProvider)
    {
        _sessionManager = sessionManager;
        _uiDispatcherProvider = uiDispatcherProvider;

        // A token is bound to the account that minted it; drop it when the session changes.
        _sessionManager.SessionInvalidated += (_, _) =>
        {
            Invalidate();
            var previous = Interlocked.Exchange(ref _sessionCts, new CancellationTokenSource());
            try { previous.Cancel(); } catch (ObjectDisposedException) { }
            previous.Dispose();
        };
    }

    public void Invalidate()
    {
        Volatile.Write(ref _cachedToken, null);
    }

    public PoTokenResult? TryGetCachedToken()
        => Volatile.Read(ref _cachedToken) is { } cached &&
           cached.ExpiresAtUtc - DateTimeOffset.UtcNow > TimeSpan.FromMinutes(15)
            ? cached
            : null;

    public async Task<PoTokenResult?> GetGvsTokenAsync(
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (!forceRefresh &&
            _cachedToken is { } existing &&
            existing.ExpiresAtUtc - DateTimeOffset.UtcNow > TimeSpan.FromMinutes(15))
        {
            return existing;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!forceRefresh &&
                _cachedToken is { } rechecked &&
                rechecked.ExpiresAtUtc - DateTimeOffset.UtcNow > TimeSpan.FromMinutes(15))
            {
                return rechecked;
            }

            var uiDispatcher = _uiDispatcherProvider();
            if (uiDispatcher is null || !_sessionManager.HasSession)
            {
                return null;
            }

            if (string.IsNullOrEmpty(CoreWebView2Environment.GetAvailableBrowserVersionString()))
            {
                return null;
            }

            var generation = _sessionManager.SessionGeneration;
            CancellationTokenSource linked;
            try
            {
                linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Volatile.Read(ref _sessionCts).Token);
            }
            catch (ObjectDisposedException)
            {
                return null;
            }

            using (linked)
            {
                var minted = await MintPoTokenHeadlessAsync(uiDispatcher, generation, linked.Token).ConfigureAwait(false);

                // Don't cache a token minted for a session that ended while it was running.
                if (minted is not null && generation == _sessionManager.SessionGeneration)
                {
                    Volatile.Write(ref _cachedToken, minted);
                    return minted;
                }

                return null;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<PoTokenResult?> MintPoTokenHeadlessAsync(
        DispatcherQueue uiDispatcher,
        int sessionGeneration,
        CancellationToken cancellationToken)
    {
        var udfPath = Path.Combine(
            Boombox.Storage.AppDataPaths.GetLocalCacheFolderPath(),
            EphemeralFolderName,
            $"pot-{Guid.NewGuid():N}");
        Directory.CreateDirectory(udfPath);

        var cookiesToInject = await _sessionManager.GetCookiesSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var bindingKey = SapisidHashGenerator.ExtractUserSessionId(_sessionManager.Metadata?.DataSyncId)
            ?? _sessionManager.Metadata?.VisitorData
            ?? string.Empty;

        var tokenTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var processExitedTcs = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);

        CoreWebView2Environment? env = null;
        CoreWebView2Controller? controller = null;
        HWND messageHwnd = default;
        uint browserPid = 0;

        void OnBrowserProcessExited(CoreWebView2Environment sender, CoreWebView2BrowserProcessExitedEventArgs args)
        {
            processExitedTcs.TrySetResult(args.BrowserProcessId);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));
        using var ctr = timeoutCts.Token.Register(() => tokenTcs.TrySetResult(null));

        try
        {
            var runTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var enqueued = uiDispatcher.TryEnqueue(async () =>
            {
                try
                {
                    messageHwnd = CreateMessageOnlyHostWindow();

                    if (messageHwnd.IsNull)
                    {
                        tokenTcs.TrySetResult(null);
                        runTcs.TrySetResult();
                        return;
                    }

                    var envOptions = new CoreWebView2EnvironmentOptions
                    {
                        Language = CultureInfo.CurrentUICulture.Name,
                        ExclusiveUserDataFolderAccess = true,
                        AllowSingleSignOnUsingOSPrimaryAccount = false,
                        AdditionalBrowserArguments = EphemeralWebViewLoginService.GoogleSessionBrowserArguments,
                        IsCustomCrashReportingEnabled = true
                    };

                    env = await CoreWebView2Environment.CreateWithOptionsAsync(
                        browserExecutableFolder: string.Empty,
                        userDataFolder: udfPath,
                        options: envOptions);

                    env.BrowserProcessExited += OnBrowserProcessExited;

                    var controllerOptions = env.CreateCoreWebView2ControllerOptions();
                    controllerOptions.IsInPrivateModeEnabled = true;
                    controllerOptions.ProfileName = "boombox-ephemeral-po";

                    var windowRef = CoreWebView2ControllerWindowReference.CreateFromWindowHandle(GetHwndValue(messageHwnd));
                    controller = await env.CreateCoreWebView2ControllerAsync(windowRef, controllerOptions);
                    controller.IsVisible = false;

#pragma warning disable WUI4001 // CoreWebView2Controller is already initialized via CreateCoreWebView2ControllerAsync (not XAML WebView2).
                    var core = controller.CoreWebView2;
#pragma warning restore WUI4001
                    browserPid = core.BrowserProcessId;
                    core.IsMuted = true;
                    core.Settings.AreDevToolsEnabled = false;
                    core.Settings.IsStatusBarEnabled = false;

                    // Headless page: no dialogs, popups or permission grants.
                    core.Settings.AreDefaultScriptDialogsEnabled = false;
                    core.Settings.AreDefaultContextMenusEnabled = false;
                    core.NewWindowRequested += (_, a) => a.Handled = true;
                    core.PermissionRequested += (_, a) => a.State = CoreWebView2PermissionState.Deny;

                    // Inject persisted session cookies safely (WinRT double Expires + SameSite=None requires Secure).
                    var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    foreach (var c in cookiesToInject)
                    {
                        if (string.IsNullOrEmpty(c.Name) || string.IsNullOrEmpty(c.Domain))
                        {
                            continue;
                        }

                        if (c.ExpiresUnixSeconds > 0 && c.ExpiresUnixSeconds <= nowUnix)
                        {
                            continue;
                        }

                        var webCookie = core.CookieManager.CreateCookie(
                            c.Name,
                            c.Value,
                            c.Domain,
                            string.IsNullOrEmpty(c.Path) ? "/" : c.Path);

                        webCookie.IsHttpOnly = c.IsHttpOnly;
                        webCookie.SameSite = (CoreWebView2CookieSameSiteKind)c.SameSite;
                        webCookie.IsSecure = c.IsSecure || webCookie.SameSite == CoreWebView2CookieSameSiteKind.None;

                        if (c.ExpiresUnixSeconds > 0 &&
                            !double.IsNaN(c.ExpiresUnixSeconds) &&
                            !double.IsInfinity(c.ExpiresUnixSeconds))
                        {
                            webCookie.Expires = c.ExpiresUnixSeconds;
                        }

                        core.CookieManager.AddOrUpdateCookie(webCookie);
                    }

                    // Intercept any outgoing /youtubei/v1/player request to harvest the real session PO token if generated.
                    core.AddWebResourceRequestedFilter(
                        "https://music.youtube.com/youtubei/v1/player*",
                        CoreWebView2WebResourceContext.All);

                    core.WebResourceRequested += (_, args) =>
                    {
                        try
                        {
                            if (args.Request.Content is { Size: > 0 } contentStream)
                            {
                                using var cloned = contentStream.CloneStream();
                                using var netStream = cloned.AsStreamForRead();
                                using var doc = JsonDocument.Parse(netStream);
                                if (doc.RootElement.TryGetProperty("serviceIntegrityDimensions", out var sid) &&
                                    sid.TryGetProperty("poToken", out var pt) &&
                                    pt.ValueKind == JsonValueKind.String)
                                {
                                    var tokenValue = pt.GetString();
                                    if (!string.IsNullOrWhiteSpace(tokenValue))
                                    {
                                        tokenTcs.TrySetResult(tokenValue);
                                    }
                                }
                            }
                        }
                        catch
                        {
                            // Ignore malformed or unreadable request body.
                        }
                    };

                    core.NavigationCompleted += async (_, args) =>
                    {
                        if (!args.IsSuccess)
                        {
                            return;
                        }

                        try
                        {
                            // Wait briefly for BotGuard / ytcfg initialization and inspect available integrity token.
                            await Task.Delay(1500, timeoutCts.Token);
                            const string probeScript = """
                                (() => {
                                  const cfg = window.ytcfg;
                                  if (!cfg || typeof cfg.get !== 'function') return null;
                                  const d = cfg.get('WEB_PLAYER_CONTEXT_CONFIGS');
                                  const raw = cfg.get('SERVICE_INTEGRITY_PO_TOKEN') || cfg.get('PO_TOKEN') || null;
                                  return raw ? String(raw) : null;
                                })()
                                """;
                            var raw = await core.ExecuteScriptAsync(probeScript);
                            if (!string.IsNullOrWhiteSpace(raw) && raw != "null")
                            {
                                // ExecuteScriptAsync returns a JSON literal; parse it without the
                                // reflection serializer (unavailable in trimmed builds).
                                using var resultDoc = JsonDocument.Parse(raw);
                                var parsed = resultDoc.RootElement.ValueKind == JsonValueKind.String
                                    ? resultDoc.RootElement.GetString()
                                    : null;
                                if (!string.IsNullOrWhiteSpace(parsed))
                                {
                                    tokenTcs.TrySetResult(parsed);
                                }
                            }
                        }
                        catch
                        {
                            // Timeout handles fallback cleanly.
                        }
                    };

                    // Navigate to a watch page (muted) so YouTube Music triggers BotGuard + /youtubei/v1/player with PO Token.
                    core.Navigate("https://music.youtube.com/watch?v=EQzqq0LNlto");
                    runTcs.TrySetResult();
                }
                catch
                {
                    tokenTcs.TrySetResult(null);
                    runTcs.TrySetResult();
                }
            });

            if (!enqueued)
            {
                // The UI thread is gone (window closing): nothing was created, nothing to tear down.
                return null;
            }

            await runTcs.Task.ConfigureAwait(false);
            var token = await tokenTcs.Task.ConfigureAwait(false);
            Boombox.Core.DiagLog.Write("PoToken", $"Headless WebView2 finished: token={(token is null ? "NULL" : $"len={token.Length}")}");

            // CRITICAL: Write back rotated cookies (e.g. __Secure-1PSIDTS / __Secure-3PSIDTS) before closing WebView2!
            IReadOnlyList<StoredCookie>? rotatedCookies = null;
            var teardownTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var teardownQueued = uiDispatcher.TryEnqueue(async () =>
            {
                try
                {
                    if (controller?.CoreWebView2 is { } core)
                    {
                        try
                        {
                            rotatedCookies = await EphemeralWebViewLoginService
                                .ExtractAllowedCookiesAsync(core.CookieManager);
                        }
                        catch
                        {
                            // Best-effort cookie write-back.
                        }

                        try { core.Stop(); } catch { }
                        try { core.CookieManager.DeleteAllCookies(); } catch { }
                    }

                    controller?.Close();
                    controller = null;

                    if (!messageHwnd.IsNull)
                    {
                        PInvoke.DestroyWindow(messageHwnd);
                        messageHwnd = default;
                    }
                }
                finally
                {
                    teardownTcs.TrySetResult();
                }
            });

            if (teardownQueued)
            {
                await teardownTcs.Task.ConfigureAwait(false);
            }
            else
            {
                // UI thread already shut down; the browser process exits with ours. Don't wait
                // for a teardown callback that will never run.
                Boombox.Core.DiagLog.Write("PoToken", "UI dispatcher unavailable for WebView2 teardown.");
            }

            // Ignored by the session manager if the user signed out (or switched accounts) meanwhile.
            if (rotatedCookies is { Count: > 0 })
            {
                await _sessionManager.MergeCookiesFromWebViewAsync(rotatedCookies, sessionGeneration, CancellationToken.None)
                    .ConfigureAwait(false);
            }

            if (env is not null && teardownQueued)
            {
                try
                {
                    await processExitedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    await EphemeralWebViewLoginService.WaitForPidExitBestEffortAsync(browserPid).ConfigureAwait(false);
                }
                finally
                {
                    env.BrowserProcessExited -= OnBrowserProcessExited;
                    env = null;
                }
            }

            if (string.IsNullOrWhiteSpace(token))
            {
                return null;
            }

            var now = DateTimeOffset.UtcNow;
            return new PoTokenResult(token, bindingKey, now, now.AddHours(6));
        }
        finally
        {
            await EphemeralWebViewLoginService.DeleteDirectoryWithRetryAsync(udfPath).ConfigureAwait(false);
        }
    }

    private static unsafe HWND CreateMessageOnlyHostWindow()
    {
        var hwndMessage = new HWND((void*)(nint)(-3));
        return PInvoke.CreateWindowEx(
            WINDOW_EX_STYLE.WS_EX_NOACTIVATE,
            "STATIC",
            "boombox-po-host",
            0,
            0,
            0,
            1,
            1,
            hwndMessage,
            default,
            default,
            null);
    }

    private static unsafe ulong GetHwndValue(HWND hwnd)
        => unchecked((ulong)(nint)hwnd.Value);
}
