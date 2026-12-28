using System.Net;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.InnerTube.Parsers;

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
            // Signal 1: account/account_menu (the account, and no link to buy Premium)
            var menuJson = await _innerTube.PostRawAsync("account/account_menu", "{}", cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            // An ended session doesn't get here: the client reports it as 401.
            var menuAnalysis = AccountMenuAnalysis.Parse(menuJson);
            if (!menuAnalysis.HasAccount)
            {
                return new PremiumVerificationResult(PremiumStatus.Unknown, now, "The account menu has no account.");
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

            // Signal 2: FEmusic_home has no upgrade entry
            var homeJson = await _innerTube.PostRawAsync(
                "browse",
                """{"browseId":"FEmusic_home"}""",
                cancellationToken: cancellationToken).ConfigureAwait(false);

            var hasUpgradePromo = menuAnalysis.HasUpgradeLink
                || homeJson.Contains("\"FEmusic_unlimited\"", StringComparison.Ordinal);

            var result = hasUpgradePromo
                ? new PremiumVerificationResult(PremiumStatus.NotSubscribed, now, "YouTube Premium membership not detected.")
                : new PremiumVerificationResult(PremiumStatus.Active, now, "Verified via account_menu and FEmusic_home.");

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
}
