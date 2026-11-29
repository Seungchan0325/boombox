using System.Globalization;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;

namespace Boombox.Auth;

public sealed class AuthSessionManager : IAuthSessionProvider
{
    private static readonly HashSet<string> CriticalRotationCookies = new(StringComparer.Ordinal)
    {
        "__Secure-1PSIDTS",
        "__Secure-3PSIDTS",
        "SIDCC",
        "__Secure-1PSIDCC",
        "__Secure-3PSIDCC",
        "LOGIN_INFO",
        "SAPISID",
        "__Secure-1PAPISID",
        "__Secure-3PAPISID"
    };

    private readonly DpapiSessionStore _store;
    private readonly SapisidHashGenerator _hashGenerator;
    private static readonly TimeSpan InvalidationBurstWindow = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan InvalidationLoopWindow = TimeSpan.FromMinutes(2);

    private readonly SemaphoreSlim _lock = new(1, 1);

    // Serializes session.dat writes and deletes so a save that was prepared before a sign-out
    // can't land after the delete and resurrect the old session.
    private readonly SemaphoreSlim _persistLock = new(1, 1);
    private readonly Dictionary<CookieKey, StoredCookie> _cookies = new();

    // Immutable references: read lock-free (the UI thread reads these), written under _lock.
    private volatile AuthBootstrapMetadata? _metadata;
    private volatile PremiumVerificationResult? _lastPremiumVerification;
    private CancellationTokenSource? _debouncedSaveCts;

    // Incremented on sign-in and sign-out. Background work captures it up front; cookie
    // write-back from work that started under another generation is dropped.
    private int _sessionGeneration;

    // Set when the server rejected the session (HTTP 401). The cached "Premium active" result
    // must not short-circuit the next verification, even after session.dat is reloaded.
    private volatile bool _premiumRecheckRequired;
    private readonly Lock _invalidationGate = new();
    private DateTimeOffset _lastInvalidationUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _previousInvalidationUtc = DateTimeOffset.MinValue;

    public AuthSessionManager(DpapiSessionStore store, SapisidHashGenerator hashGenerator)
    {
        _store = store;
        _hashGenerator = hashGenerator;
    }

    public bool HasSession
    {
        get
        {
            _lock.Wait();
            try
            {
                return HasEssentialCookiesLocked();
            }
            finally
            {
                _lock.Release();
            }
        }
    }

    public AuthBootstrapMetadata? Metadata => _metadata;

    public PremiumVerificationResult? LastPremiumVerification => _lastPremiumVerification;

    /// <summary>Current session generation; see <see cref="MergeCookiesFromWebViewAsync"/>.</summary>
    public int SessionGeneration => Volatile.Read(ref _sessionGeneration);

    /// <summary>
    /// True when the server rejected the session twice within a short window, i.e. re-verifying
    /// and re-entering the shell would just hit 401 again. The caller should ask for a new sign-in.
    /// </summary>
    public bool IsInvalidationLoopSuspected
    {
        get
        {
            lock (_invalidationGate)
            {
                return _lastInvalidationUtc - _previousInvalidationUtc <= InvalidationLoopWindow;
            }
        }
    }

    public event EventHandler? SessionInvalidated;

    public async Task<bool> TryRestoreSessionAsync(CancellationToken cancellationToken = default)
    {
        var persisted = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (persisted is null)
        {
            return false;
        }

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _cookies.Clear();
            var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach (var cookie in persisted.Cookies)
            {
                if (IsExpired(cookie, nowUnix))
                {
                    continue;
                }

                _cookies[CookieKey.From(cookie)] = cookie;
            }

            _metadata = persisted.Metadata;

            // After a 401 the persisted "Active" result is stale; force a network check.
            _lastPremiumVerification = _premiumRecheckRequired ? null : persisted.LastPremiumVerification;
            return HasEssentialCookiesLocked();
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task SaveNewSessionAsync(
        IReadOnlyList<StoredCookie> cookies,
        AuthBootstrapMetadata metadata,
        PremiumVerificationResult? premiumResult = null,
        CancellationToken cancellationToken = default)
    {
        PersistedAuthSession snapshot;
        int generation;
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _cookies.Clear();
            foreach (var cookie in cookies)
            {
                _cookies[CookieKey.From(cookie)] = cookie;
            }

            _metadata = metadata;
            _lastPremiumVerification = premiumResult;
            generation = Interlocked.Increment(ref _sessionGeneration);
            ResetInvalidationTracking();
            snapshot = CreateSnapshotLocked();
        }
        finally
        {
            _lock.Release();
        }

        await PersistIfCurrentAsync(snapshot, generation, cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateBootstrapMetadataAsync(
        Func<AuthBootstrapMetadata, AuthBootstrapMetadata> updater,
        bool persist = false,
        CancellationToken cancellationToken = default)
    {
        PersistedAuthSession? snapshot = null;
        var generation = 0;
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = _metadata ?? new AuthBootstrapMetadata(null, null, null, null);
            var updated = updater(current);
            if (updated == current)
            {
                return;
            }

            _metadata = updated;
            if (persist && HasEssentialCookiesLocked())
            {
                snapshot = CreateSnapshotLocked();
                generation = _sessionGeneration;
            }
        }
        finally
        {
            _lock.Release();
        }

        if (snapshot is not null)
        {
            await PersistIfCurrentAsync(snapshot, generation, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task UpdatePremiumVerificationAsync(
        PremiumVerificationResult verification,
        CancellationToken cancellationToken = default)
    {
        PersistedAuthSession? snapshot = null;
        var generation = 0;
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _lastPremiumVerification = verification;
            _premiumRecheckRequired = false;
            if (HasEssentialCookiesLocked())
            {
                snapshot = CreateSnapshotLocked();
                generation = _sessionGeneration;
            }
        }
        finally
        {
            _lock.Release();
        }

        if (snapshot is not null)
        {
            await PersistIfCurrentAsync(snapshot, generation, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<StoredCookie>> GetCookiesSnapshotAsync(CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return _cookies.Values.Where(c => !IsExpired(c, nowUnix)).ToList();
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Merges cookies rotated inside a WebView2 run back into the session. Ignored when the user
    /// signed out (no session) or signed in again since <paramref name="expectedGeneration"/>, so
    /// a background run that finishes after sign-out can't write the old account back to disk.
    /// </summary>
    public async Task MergeCookiesFromWebViewAsync(
        IReadOnlyList<StoredCookie> incomingCookies,
        int expectedGeneration,
        CancellationToken cancellationToken = default)
    {
        if (incomingCookies.Count == 0)
        {
            return;
        }

        PersistedAuthSession? snapshot = null;
        int generation;
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            generation = _sessionGeneration;
            if (generation != expectedGeneration || !HasEssentialCookiesLocked())
            {
                return;
            }

            var changed = false;
            var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach (var incoming in incomingCookies)
            {
                if (string.IsNullOrEmpty(incoming.Name))
                {
                    continue;
                }

                var key = CookieKey.From(incoming);
                if (IsExpired(incoming, nowUnix))
                {
                    if (_cookies.Remove(key))
                    {
                        changed = true;
                    }

                    continue;
                }

                if (!_cookies.TryGetValue(key, out var existing) || existing.Value != incoming.Value)
                {
                    _cookies[key] = incoming;
                    changed = true;
                }
            }

            if (changed && HasEssentialCookiesLocked())
            {
                snapshot = CreateSnapshotLocked();
            }
        }
        finally
        {
            _lock.Release();
        }

        if (snapshot is not null)
        {
            await PersistIfCurrentAsync(snapshot, generation, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<string?> BuildCookieHeaderAsync(Uri requestUri, CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cookies.Count == 0)
            {
                return null;
            }

            // Session cookies are only ever sent over HTTPS.
            if (!requestUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var isHttps = true;
            var host = requestUri.Host;
            var path = string.IsNullOrEmpty(requestUri.AbsolutePath) ? "/" : requestUri.AbsolutePath;

            // Prefer more specific path/domain cookies when duplicate cookie names exist.
            var selected = new Dictionary<string, (StoredCookie Cookie, int Score)>(StringComparer.Ordinal);
            foreach (var cookie in _cookies.Values)
            {
                if (IsExpired(cookie, nowUnix))
                {
                    continue;
                }

                if (cookie.IsSecure && !isHttps)
                {
                    continue;
                }

                if (!DomainMatches(host, cookie.Domain) || !PathMatches(path, cookie.Path))
                {
                    continue;
                }

                var score = cookie.Domain.TrimStart('.').Length * 100 + cookie.Path.Length;
                if (!selected.TryGetValue(cookie.Name, out var existing) || score >= existing.Score)
                {
                    selected[cookie.Name] = (cookie, score);
                }
            }

            if (selected.Count == 0)
            {
                return null;
            }

            return string.Join("; ", selected.Values.Select(static x => $"{x.Cookie.Name}={x.Cookie.Value}"));
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<string?> BuildAuthorizationHeaderAsync(Uri origin, CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var host = origin.Host;
            var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            string? FindCookieValue(string name)
            {
                StoredCookie? best = null;
                foreach (var c in _cookies.Values)
                {
                    if (!c.Name.Equals(name, StringComparison.Ordinal) || IsExpired(c, nowUnix))
                    {
                        continue;
                    }

                    if (!DomainMatches(host, c.Domain))
                    {
                        continue;
                    }

                    if (best is null || c.Domain.Length > best.Domain.Length)
                    {
                        best = c;
                    }
                }

                return best?.Value;
            }

            var sapisid = FindCookieValue("SAPISID");
            var sapisid1p = FindCookieValue("__Secure-1PAPISID");
            var sapisid3p = FindCookieValue("__Secure-3PAPISID");
            var originText = origin.GetLeftPart(UriPartial.Authority);

            return _hashGenerator.BuildAuthorizationHeader(
                sapisid,
                sapisid1p,
                sapisid3p,
                _metadata?.DataSyncId,
                originText);
        }
        finally
        {
            _lock.Release();
        }
    }

    public Task MergeResponseCookiesAsync(
        Uri requestUri,
        IEnumerable<string> setCookieHeaders,
        CancellationToken cancellationToken = default)
        => MergeResponseCookiesAsync(requestUri, setCookieHeaders, expectedGeneration: null, cancellationToken);

    /// <summary>
    /// Merges Set-Cookie headers from an API response. Dropped when there is no session or the
    /// session changed since <paramref name="expectedGeneration"/> (captured when the request started).
    /// </summary>
    public async Task MergeResponseCookiesAsync(
        Uri requestUri,
        IEnumerable<string> setCookieHeaders,
        int? expectedGeneration,
        CancellationToken cancellationToken = default)
    {
        var parsedList = new List<StoredCookie>();
        foreach (var header in setCookieHeaders)
        {
            if (TryParseSetCookie(requestUri, header, out var parsed))
            {
                parsedList.Add(parsed);
            }
        }

        if (parsedList.Count == 0)
        {
            return;
        }

        var changed = false;
        var criticalChanged = false;
        PersistedAuthSession? immediateSnapshot = null;
        int generation;

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            generation = _sessionGeneration;
            if ((expectedGeneration is { } expected && expected != generation) || !HasEssentialCookiesLocked())
            {
                return;
            }

            var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach (var incoming in parsedList)
            {
                var key = CookieKey.From(incoming);
                if (IsExpired(incoming, nowUnix) || string.Equals(incoming.Value, "EXPIRED", StringComparison.Ordinal))
                {
                    if (_cookies.Remove(key))
                    {
                        changed = true;
                        if (CriticalRotationCookies.Contains(incoming.Name))
                        {
                            criticalChanged = true;
                        }
                    }

                    continue;
                }

                if (!_cookies.TryGetValue(key, out var existing) || existing.Value != incoming.Value)
                {
                    _cookies[key] = incoming;
                    changed = true;
                    if (CriticalRotationCookies.Contains(incoming.Name))
                    {
                        criticalChanged = true;
                    }
                }
            }

            if (criticalChanged && HasEssentialCookiesLocked())
            {
                immediateSnapshot = CreateSnapshotLocked();
            }
        }
        finally
        {
            _lock.Release();
        }

        if (immediateSnapshot is not null)
        {
            await PersistIfCurrentAsync(immediateSnapshot, generation, cancellationToken).ConfigureAwait(false);
        }
        else if (changed)
        {
            ScheduleDebouncedPersist();
        }
    }

    /// <summary>
    /// Called when the server rejects the session (HTTP 401). Drops the cached Premium result so
    /// the next verification goes to the network, and raises <see cref="SessionInvalidated"/>
    /// once per burst of failing requests.
    /// </summary>
    public void NotifySessionInvalidated()
    {
        _premiumRecheckRequired = true;
        _lastPremiumVerification = null;

        var now = DateTimeOffset.UtcNow;
        lock (_invalidationGate)
        {
            if (now - _lastInvalidationUtc < InvalidationBurstWindow)
            {
                // Parallel requests failing together count as one invalidation.
                return;
            }

            _previousInvalidationUtc = _lastInvalidationUtc;
            _lastInvalidationUtc = now;
        }

        SessionInvalidated?.Invoke(this, EventArgs.Empty);
    }

    public async Task SignOutAsync(CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _debouncedSaveCts?.Cancel();
            _cookies.Clear();
            _metadata = null;
            _lastPremiumVerification = null;
            Interlocked.Increment(ref _sessionGeneration);
            ResetInvalidationTracking();
        }
        finally
        {
            _lock.Release();
        }

        await _persistLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _store.DeleteAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _persistLock.Release();
        }

        SessionInvalidated?.Invoke(this, EventArgs.Empty);
    }

    private void ResetInvalidationTracking()
    {
        _premiumRecheckRequired = false;
        lock (_invalidationGate)
        {
            _lastInvalidationUtc = DateTimeOffset.MinValue;
            _previousInvalidationUtc = DateTimeOffset.MinValue;
        }
    }

    private async Task PersistIfCurrentAsync(PersistedAuthSession snapshot, int generation, CancellationToken cancellationToken)
    {
        await _persistLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // A sign-out (or new sign-in) since the snapshot was taken makes it stale.
            if (generation != Volatile.Read(ref _sessionGeneration))
            {
                return;
            }

            await _store.SaveAsync(snapshot, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _persistLock.Release();
        }
    }

    private void ScheduleDebouncedPersist()
    {
        var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _debouncedSaveCts, cts);
        prev?.Cancel();

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), cts.Token).ConfigureAwait(false);
                PersistedAuthSession? snapshot = null;
                var generation = 0;
                await _lock.WaitAsync(cts.Token).ConfigureAwait(false);
                try
                {
                    if (HasEssentialCookiesLocked())
                    {
                        snapshot = CreateSnapshotLocked();
                        generation = _sessionGeneration;
                    }
                }
                finally
                {
                    _lock.Release();
                }

                if (snapshot is not null)
                {
                    await PersistIfCurrentAsync(snapshot, generation, cts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Superseded by newer cookie write.
            }
            catch
            {
                // Non-fatal persistence delay; critical cookies persist immediately.
            }
            finally
            {
                Interlocked.CompareExchange(ref _debouncedSaveCts, null, cts);
                cts.Dispose();
            }
        });
    }

    private bool HasEssentialCookiesLocked()
    {
        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var hasSapisid = false;
        var hasSid = false;
        var hasLoginInfo = false;

        foreach (var c in _cookies.Values)
        {
            if (IsExpired(c, nowUnix) || string.IsNullOrEmpty(c.Value))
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
            else if (c.Name == "LOGIN_INFO")
            {
                hasLoginInfo = true;
            }
        }

        return hasSapisid && hasSid && hasLoginInfo;
    }

    private PersistedAuthSession CreateSnapshotLocked()
        => new(
            Cookies: _cookies.Values.ToList(),
            Metadata: _metadata ?? new AuthBootstrapMetadata(null, null, null, null),
            LastPremiumVerification: _lastPremiumVerification,
            SavedAtUtc: DateTimeOffset.UtcNow);

    private static bool IsExpired(StoredCookie cookie, long nowUnixSeconds)
        => cookie.ExpiresUnixSeconds > 0 && cookie.ExpiresUnixSeconds <= nowUnixSeconds;

    private static bool DomainMatches(string requestHost, string cookieDomain)
    {
        if (string.IsNullOrEmpty(cookieDomain))
        {
            return false;
        }

        var normalized = cookieDomain.TrimStart('.');
        if (requestHost.Equals(normalized, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return requestHost.EndsWith("." + normalized, StringComparison.OrdinalIgnoreCase);
    }

    private static bool PathMatches(string requestPath, string cookiePath)
    {
        if (string.IsNullOrEmpty(cookiePath) || cookiePath == "/")
        {
            return true;
        }

        // RFC 6265 5.1.4: "/acc" matches "/acc" and "/acc/x" but not "/account_menu".
        if (!requestPath.StartsWith(cookiePath, StringComparison.Ordinal))
        {
            return false;
        }

        return requestPath.Length == cookiePath.Length
            || cookiePath.EndsWith('/')
            || requestPath[cookiePath.Length] == '/';
    }

    internal static bool TryParseSetCookie(Uri requestUri, string setCookieHeader, out StoredCookie cookie)
    {
        cookie = default!;
        if (string.IsNullOrWhiteSpace(setCookieHeader))
        {
            return false;
        }

        var segments = setCookieHeader.Split(';');
        if (segments.Length == 0)
        {
            return false;
        }

        var nameValue = segments[0];
        var eqIdx = nameValue.IndexOf('=');
        if (eqIdx <= 0)
        {
            return false;
        }

        var name = nameValue[..eqIdx].Trim();
        var value = nameValue[(eqIdx + 1)..].Trim();
        if (name.Length == 0)
        {
            return false;
        }

        var domain = requestUri.Host;
        var path = "/";
        double expiresUnix = -1.0;
        var isSecure = false;
        var isHttpOnly = false;
        var sameSite = 1; // Lax default

        for (var i = 1; i < segments.Length; i++)
        {
            var attr = segments[i].Trim();
            if (attr.Length == 0)
            {
                continue;
            }

            var attrEq = attr.IndexOf('=');
            var attrName = (attrEq >= 0 ? attr[..attrEq] : attr).Trim();
            var attrVal = attrEq >= 0 ? attr[(attrEq + 1)..].Trim() : string.Empty;

            if (attrName.Equals("Domain", StringComparison.OrdinalIgnoreCase) && attrVal.Length > 0)
            {
                // RFC 6265 5.3: the response host must domain-match the Domain attribute, and a
                // bare TLD is never accepted. Otherwise e.g. a *.googlevideo.com response could
                // set cookies for .youtube.com.
                var normalized = attrVal.Trim().TrimStart('.').ToLowerInvariant();
                if (normalized.Length == 0 || !normalized.Contains('.') || !DomainMatches(requestUri.Host, normalized))
                {
                    return false;
                }

                // Same form WebView2 uses (".youtube.com"), so both sources update one entry.
                domain = "." + normalized;
            }
            else if (attrName.Equals("Path", StringComparison.OrdinalIgnoreCase) && attrVal.Length > 0)
            {
                path = attrVal;
            }
            else if (attrName.Equals("Max-Age", StringComparison.OrdinalIgnoreCase) &&
                     long.TryParse(attrVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxAge))
            {
                expiresUnix = maxAge <= 0
                    ? 1.0
                    : DateTimeOffset.UtcNow.AddSeconds(maxAge).ToUnixTimeSeconds();
            }
            else if (attrName.Equals("Expires", StringComparison.OrdinalIgnoreCase) &&
                     expiresUnix < 0 &&
                     DateTimeOffset.TryParse(attrVal, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expDto))
            {
                expiresUnix = expDto.ToUnixTimeSeconds();
            }
            else if (attrName.Equals("Secure", StringComparison.OrdinalIgnoreCase))
            {
                isSecure = true;
            }
            else if (attrName.Equals("HttpOnly", StringComparison.OrdinalIgnoreCase))
            {
                isHttpOnly = true;
            }
            else if (attrName.Equals("SameSite", StringComparison.OrdinalIgnoreCase))
            {
                sameSite = attrVal.ToLowerInvariant() switch
                {
                    "none" => 0,
                    "strict" => 2,
                    _ => 1
                };
            }
        }

        cookie = new StoredCookie(name, value, domain, path, expiresUnix, isSecure, isHttpOnly, sameSite);
        return true;
    }

    private readonly record struct CookieKey(string Name, string Domain, string Path)
    {
        public static CookieKey From(StoredCookie cookie)
            => new(cookie.Name, cookie.Domain.ToLowerInvariant(), string.IsNullOrEmpty(cookie.Path) ? "/" : cookie.Path);
    }
}
