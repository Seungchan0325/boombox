using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Boombox.Auth;

public sealed class SapisidHashGenerator
{
    public const string DefaultOrigin = "https://music.youtube.com";

    public static string? ExtractUserSessionId(string? dataSyncId)
    {
        if (string.IsNullOrWhiteSpace(dataSyncId))
        {
            return null;
        }

        var separatorIndex = dataSyncId.IndexOf("||", StringComparison.Ordinal);
        var candidate = separatorIndex >= 0 ? dataSyncId[..separatorIndex] : dataSyncId;
        candidate = candidate.Trim();
        return candidate.Length > 0 ? candidate : null;
    }

    public string? BuildAuthorizationHeader(
        string? sapisid,
        string? sapisid1p,
        string? sapisid3p,
        string? dataSyncId = null,
        string origin = DefaultOrigin,
        long? unixTimestampSeconds = null)
    {
        var ts = unixTimestampSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var userSessionId = ExtractUserSessionId(dataSyncId);

        var primarySapisid = !string.IsNullOrEmpty(sapisid) ? sapisid : sapisid3p;
        var parts = new List<string>(3);

        if (!string.IsNullOrEmpty(primarySapisid))
        {
            parts.Add(FormatScheme("SAPISIDHASH", primarySapisid, origin, ts, userSessionId));
        }

        if (!string.IsNullOrEmpty(sapisid1p))
        {
            parts.Add(FormatScheme("SAPISID1PHASH", sapisid1p, origin, ts, userSessionId));
        }

        if (!string.IsNullOrEmpty(sapisid3p))
        {
            parts.Add(FormatScheme("SAPISID3PHASH", sapisid3p, origin, ts, userSessionId));
        }

        return parts.Count > 0 ? string.Join(' ', parts) : null;
    }

    private static string FormatScheme(
        string scheme,
        string cookieValue,
        string origin,
        long timestamp,
        string? userSessionId)
    {
        var tsText = timestamp.ToString(CultureInfo.InvariantCulture);
        var input = string.IsNullOrEmpty(userSessionId)
            ? $"{tsText} {cookieValue} {origin}"
            : $"{userSessionId} {tsText} {cookieValue} {origin}";

        var byteCount = Encoding.UTF8.GetByteCount(input);
        byte[]? rented = null;
        Span<byte> utf8Bytes = byteCount <= 512
            ? stackalloc byte[byteCount]
            : (rented = new byte[byteCount]);

        Span<byte> hashBytes = stackalloc byte[SHA1.HashSizeInBytes];
        try
        {
            Encoding.UTF8.GetBytes(input, utf8Bytes);
            SHA1.HashData(utf8Bytes, hashBytes);
            var hex = Convert.ToHexStringLower(hashBytes);
            return string.IsNullOrEmpty(userSessionId)
                ? $"{scheme} {tsText}_{hex}"
                : $"{scheme} {tsText}_{hex}_u";
        }
        finally
        {
            CryptographicOperations.ZeroMemory(utf8Bytes);
            CryptographicOperations.ZeroMemory(hashBytes);
            if (rented is not null)
            {
                CryptographicOperations.ZeroMemory(rented);
            }
        }
    }
}
