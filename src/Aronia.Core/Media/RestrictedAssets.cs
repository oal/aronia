using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Aronia.Media;

/// <summary>
/// Signed URLs for restricted assets' files (M20-C, docs/spec/09-security.md#visibility-m20): an asset whose effective
/// visibility isn't <c>public</c> is served only on a URL carrying <c>access={expiry}~{mac}</c>. The expiry is the end of
/// the hour after the one the URL was made in, so a URL stays the same across reads within an hour, and a leaked one stops
/// working within two (a host whose clock is a few minutes behind the signer's accepts it too, <see cref="ClockSkew"/>). The MAC (HMAC-SHA256 under a key derived from the media signing key for this purpose only, cut to 16
/// bytes, base64url) covers the asset, its blob and the expiry, not the transform: the image helpers append their
/// parameters to the URL, and every transform and preset of the file is reachable with it under the transform policy.
/// </summary>
public static class RestrictedAssets
{
    /// <summary>The query parameter.</summary>
    public const string Parameter = "access";

    /// <summary>How long after the start of the hour a URL was made in it works: to the end of the next hour.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(2);

    /// <summary>The key restricted asset URLs are signed with: the media signing key, separated from its other uses.</summary>
    /// <remarks>
    /// Bound to the host's environment name (M20-D's verification): a database restored into another environment carries
    /// the media signing key, and a URL given there must not work here.
    /// </remarks>
    public static byte[] DeriveKey(byte[] mediaKey, string? environment = null) =>
        HMACSHA256.HashData(mediaKey, Encoding.UTF8.GetBytes(environment is { Length: > 0 } ? $"aronia restricted assets v1\n{environment}" : "aronia restricted assets v1"));

    /// <summary>
    /// How far another host's clock may be ahead of this one's: a URL made just after the hour turned there still verifies
    /// here (its expiry is one hour later than a URL made here now). It never lets a URL live past its expiry.
    /// </summary>
    public static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(5);

    /// <summary>The expiry of a URL made at <paramref name="now"/>: the end of the next hour (whole hours, UTC).</summary>
    public static DateTimeOffset ExpiryFor(DateTimeOffset now)
    {
        var ticks = now.UtcTicks;
        return new DateTimeOffset(ticks - ticks % TimeSpan.TicksPerHour, TimeSpan.Zero) + Lifetime;
    }

    /// <summary>The parameter's value for an asset's blob until <paramref name="expires"/>.</summary>
    public static string Sign(byte[] key, Guid assetId, string sha256, DateTimeOffset expires)
    {
        var seconds = expires.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        return $"{seconds}~{Mac(key, assetId, sha256, seconds)}";
    }

    /// <summary>
    /// Whether a parameter's value is good for an asset's current blob at <paramref name="now"/>: its MAC verifies, it hasn't
    /// expired, and it doesn't reach further than a URL made now could (a key that signed beyond that isn't this host's rule).
    /// </summary>
    public static bool Verify(byte[] key, Guid assetId, string sha256, string value, DateTimeOffset now)
    {
        var parts = value.Split('~');
        if (parts.Length != 2 || parts[0].Length is 0 or > 12 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
        {
            return false;
        }
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(parts[1]), Encoding.ASCII.GetBytes(Mac(key, assetId, sha256, parts[0]))))
        {
            return false;
        }
        var expires = DateTimeOffset.FromUnixTimeSeconds(seconds);
        return expires > now && expires <= ExpiryFor(now + ClockSkew);
    }

    private static string Mac(byte[] key, Guid assetId, string sha256, string seconds)
    {
        Span<byte> stack = stackalloc byte[256];
        var input = new MediaMac(key, stack);
        input.Append(assetId);
        input.AppendAscii('~');
        input.Append(sha256);
        input.AppendAscii('~');
        input.Append(seconds);
        return input.Finish();
    }
}

/// <summary>
/// Signs the URLs of restricted assets in one read's answer (made per read, so every URL in it has the same expiry). The
/// engine binds a URL only for an asset the reader sees whose effective visibility isn't public; a reader who can't see it
/// gets <c>null</c> as for any hidden reference. URLs an external transformer makes (not the Query API's) are left as they
/// are: it fetches the plain URL, which a restricted asset refuses, so it fails closed.
/// </summary>
public sealed class RestrictedAssetSigner(byte[] key, DateTimeOffset expires)
{
    /// <summary>When the URLs this signer makes stop working.</summary>
    public DateTimeOffset ExpiresAt => expires;

    /// <summary>The URL with the <see cref="RestrictedAssets.Parameter"/> that lets the asset endpoint serve the file, or as it was.</summary>
    public string? Bind(string? url, Guid assetId, JsonObject? blob)
    {
        if (url is null || !url.Contains(AssetUrls.QueryBasePath + "/assets/", StringComparison.Ordinal)
            || blob?["sha256"] is not JsonValue sha || sha.GetValue<string>() is not { Length: 64 } hash)
        {
            return url;
        }
        return $"{url}{(url.Contains('?', StringComparison.Ordinal) ? '&' : '?')}{RestrictedAssets.Parameter}={RestrictedAssets.Sign(key, assetId, hash, expires)}";
    }

    /// <summary>
    /// <see cref="Bind"/> for an asset whose effective visibility is <paramref name="visibility"/>: a public asset's URL stays
    /// plain (and cacheable by anyone).
    /// </summary>
    public string? Bind(string? url, Guid assetId, JsonObject? blob, string? visibility) =>
        visibility is null or Query.Reader.PublicVisibility ? url : Bind(url, assetId, blob);
}
