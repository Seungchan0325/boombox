using System.Net;
using System.Text.Json;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;

namespace Boombox.Auth;

public sealed class CompositePremiumVerifier : IPremiumEntitlementVerifier
{
    private static readonly TimeSpan OfflineGracePeriod = TimeSpan.FromDays(7);
    private static readonly TimeSpan OnlineCacheTtl = TimeSpan.FromHours(12);

    private readonly AuthSessionManager _sessionManager;
    private readonly IInnerTubeClient _innerTube;

    public CompositePremiumVerifier(AuthSessionManager sessionManager, IInnerTubeClient innerTube)
    {
        _sessionManager = sessionManager;
        _innerTube = innerTube;
    }

    public async Task<PremiumVerificationResult> VerifyAsync(
        bool forceNetworkCheck = false,
        CancellationToken cancellationToken = default)
    {
        if (!_sessionManager.HasSession)
        {
            return new PremiumVerificationResult(PremiumStatus.SessionExpired, DateTimeOffset.UtcNow, "No active session.");
        }

        var now = DateTimeOffset.UtcNow;
        var cached = _sessionManager.LastPremiumVerification;
        if (!forceNetworkCheck &&
            cached is { Status: PremiumStatus.Active } &&
            now - cached.VerifiedAtUtc <= OnlineCacheTtl)
        {
            return cached;
        }

        try
        {
            // Signal 1: account/account_menu (account name + membership / upgrade menu absence)
            var menuJson = await _innerTube.PostRawAsync("account/account_menu", "{}", cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            var menuAnalysis = AnalyzeAccountMenu(menuJson);
            if (menuAnalysis.IsLoggedOut)
            {
                return new PremiumVerificationResult(PremiumStatus.SessionExpired, now, "Account menu indicates signed-out state.");
            }

            if (!string.IsNullOrEmpty(menuAnalysis.AccountName) || !string.IsNullOrEmpty(menuAnalysis.AvatarUrl))
            {
                await _sessionManager.UpdateBootstrapMetadataAsync(
                    meta => meta with
                    {
                        AccountName = menuAnalysis.AccountName ?? meta.AccountName,
                        AccountAvatarUrl = menuAnalysis.AvatarUrl ?? meta.AccountAvatarUrl
                    },
                    persist: true, // Also shown when the next start skips this check or is offline.
                    cancellationToken).ConfigureAwait(false);
            }

            // Signal 2: FEmusic_home / guide upgrade entry absence + Premium logo/badge hints
            var homeJson = await _innerTube.PostRawAsync(
                "browse",
                """{"browseId":"FEmusic_home"}""",
                cancellationToken: cancellationToken).ConfigureAwait(false);

            var hasUpgradePromo = homeJson.Contains("FEmusic_unlimited", StringComparison.OrdinalIgnoreCase)
                || menuAnalysis.HasUpgradePrompt;

            var hasPremiumSignal = menuAnalysis.HasPremiumBadge
                || homeJson.Contains("MUSIC_PREMIUM", StringComparison.OrdinalIgnoreCase)
                || homeJson.Contains("YOUTUBE_MUSIC_PREMIUM", StringComparison.OrdinalIgnoreCase)
                || (!hasUpgradePromo && !string.IsNullOrEmpty(menuAnalysis.AccountName));

            var result = hasPremiumSignal && !hasUpgradePromo
                ? new PremiumVerificationResult(PremiumStatus.Active, now, "Verified via account_menu and FEmusic_home.")
                : new PremiumVerificationResult(PremiumStatus.NotSubscribed, now, "YouTube Premium membership not detected.");

            await _sessionManager.UpdatePremiumVerificationAsync(result, cancellationToken).ConfigureAwait(false);
            return result;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            // The server rejected the session: that's an expired session, not "offline".
            return new PremiumVerificationResult(PremiumStatus.SessionExpired, now, "The server rejected the saved session.");
        }
        catch (Exception ex) when (IsOfflineFailure(ex, cancellationToken) && IsWithinGracePeriod(cached, now))
        {
            return new PremiumVerificationResult(
                PremiumStatus.GracePeriodOffline,
                cached!.VerifiedAtUtc,
                "Offline grace period active.");
        }
    }

    private static bool IsWithinGracePeriod(PremiumVerificationResult? cached, DateTimeOffset now)
        => cached is { Status: PremiumStatus.Active or PremiumStatus.GracePeriodOffline } &&
           now - cached.VerifiedAtUtc <= OfflineGracePeriod;

    /// <summary>
    /// No connectivity (no HTTP status), a server-side 5xx, or an HttpClient timeout. A timeout
    /// surfaces as TaskCanceledException; only the caller's own cancellation is excluded.
    /// </summary>
    private static bool IsOfflineFailure(Exception ex, CancellationToken cancellationToken)
        => ex switch
        {
            HttpRequestException http => http.StatusCode is null || (int)http.StatusCode >= 500,
            TaskCanceledException => !cancellationToken.IsCancellationRequested,
            _ => false
        };

    private static AccountMenuAnalysis AnalyzeAccountMenu(string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var text = rawJson;

            var isLoggedOut = text.Contains("\"loggedOut\":true", StringComparison.OrdinalIgnoreCase);
            var hasUpgrade = text.Contains("SPunlimited", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Get Music Premium", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Music Premium 가입", StringComparison.OrdinalIgnoreCase);
            var hasPremium = text.Contains("Paid memberships", StringComparison.OrdinalIgnoreCase)
                || text.Contains("구매 항목 및 멤버십", StringComparison.OrdinalIgnoreCase)
                || text.Contains("MUSIC_PREMIUM", StringComparison.OrdinalIgnoreCase);

            string? accountName = null;
            string? avatarUrl = null;
            FindAccountHeader(doc.RootElement, ref accountName, ref avatarUrl);

            return new AccountMenuAnalysis(isLoggedOut, hasPremium, hasUpgrade, accountName, avatarUrl);
        }
        catch
        {
            return new AccountMenuAnalysis(false, false, false, null, null);
        }
    }

    private static void FindAccountHeader(JsonElement element, ref string? accountName, ref string? avatarUrl)
    {
        if (accountName is not null && avatarUrl is not null)
        {
            return;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("activeAccountHeaderRenderer", out var header) &&
                header.ValueKind == JsonValueKind.Object)
            {
                if (header.TryGetProperty("accountName", out var nameObj))
                {
                    accountName = ReadSimpleOrRunsText(nameObj);
                }

                if (header.TryGetProperty("accountPhoto", out var photo) &&
                    photo.TryGetProperty("thumbnails", out var thumbs) &&
                    thumbs.ValueKind == JsonValueKind.Array &&
                    thumbs.GetArrayLength() > 0 &&
                    thumbs[0].TryGetProperty("url", out var urlProp))
                {
                    avatarUrl = urlProp.GetString();
                    if (avatarUrl?.StartsWith("//", StringComparison.Ordinal) == true)
                    {
                        avatarUrl = "https:" + avatarUrl;
                    }
                }

                return;
            }

            foreach (var prop in element.EnumerateObject())
            {
                FindAccountHeader(prop.Value, ref accountName, ref avatarUrl);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                FindAccountHeader(item, ref accountName, ref avatarUrl);
            }
        }
    }

    private static string? ReadSimpleOrRunsText(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (obj.TryGetProperty("simpleText", out var simple) && simple.ValueKind == JsonValueKind.String)
        {
            return simple.GetString();
        }

        if (obj.TryGetProperty("runs", out var runs) && runs.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<string>();
            foreach (var run in runs.EnumerateArray())
            {
                if (run.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                {
                    parts.Add(t.GetString()!);
                }
            }

            return parts.Count > 0 ? string.Concat(parts) : null;
        }

        return null;
    }

    private readonly record struct AccountMenuAnalysis(
        bool IsLoggedOut,
        bool HasPremiumBadge,
        bool HasUpgradePrompt,
        string? AccountName,
        string? AvatarUrl);
}
