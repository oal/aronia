using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Aronia.Media;

/// <summary>
/// Signed URLs for uploaded files: a media element can't send a bearer token, so <c>uploads.link</c> answers a
/// short-lived address carrying <c>access={expiry}~{mac}</c> for one blob. The expiry is the end of the hour after the one
/// the URL was made in, so a leaked URL stops working within two hours (a host whose clock is a few minutes behind the
/// signer's accepts it too, <see cref="ClockSkew"/>). The MAC (HMAC-SHA256 under a key derived from the media signing key
/// for this purpose only, cut to 16 bytes, base64url) covers the blob's SHA-256 and the expiry. Signing out doesn't end
/// a URL that was already given.
/// </summary>
public static class UploadLinks
{
    /// <summary>The query parameter.</summary>
    public const string Parameter = "access";

    /// <summary>The key upload links are signed with: the media signing key, separated from its other uses.</summary>
    /// <remarks>
    /// Bound to the host's environment name (M20-D's verification): a database restored into another environment carries
    /// the media signing key, and a URL given there must not work here.
    /// </remarks>
    public static byte[] DeriveKey(byte[] mediaKey, string? environment = null) =>
        HMACSHA256.HashData(mediaKey, Encoding.UTF8.GetBytes(environment is { Length: > 0 } ? $"aronia upload links v1\n{environment}" : "aronia upload links v1"));

    /// <summary>The parameter's value for a blob until <paramref name="expires"/>.</summary>
    public static string Sign(byte[] key, string sha256, DateTimeOffset expires)
    {
        var seconds = expires.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        return $"{seconds}~{Mac(key, sha256, seconds)}";
    }

    /// <summary>
    /// Whether a parameter's value is good for a blob at <paramref name="now"/>: its MAC verifies, it hasn't expired, and
    /// it doesn't reach further than a URL made now could (a key that signed beyond that isn't this host's rule).
    /// </summary>
    public static bool Verify(byte[] key, string sha256, string value, DateTimeOffset now)
    {
        var parts = value.Split('~');
        if (parts.Length != 2 || parts[0].Length is 0 or > 12 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
        {
            return false;
        }
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(parts[1]), Encoding.ASCII.GetBytes(Mac(key, sha256, parts[0]))))
        {
            return false;
        }
        var expires = DateTimeOffset.FromUnixTimeSeconds(seconds);
        return expires > now && expires <= RestrictedAssets.ExpiryFor(now + RestrictedAssets.ClockSkew);
    }

    private static string Mac(byte[] key, string sha256, string seconds)
    {
        Span<byte> stack = stackalloc byte[256];
        var input = new MediaMac(key, stack);
        input.Append(sha256);
        input.AppendAscii('~');
        input.Append(seconds);
        return input.Finish();
    }
}
