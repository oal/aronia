using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Aronia.Media;

/// <summary>The preview token a Query API read went through: what preview asset URLs are bound to.</summary>
public sealed record PreviewTokenGrant(Guid TokenId, DateTimeOffset ExpiresAt);

/// <summary>What a valid <c>preview</c> parameter of an asset URL names: the blob it was made for and its focal point.</summary>
public sealed record PreviewAssetGrant(Guid TokenId, DateTimeOffset ExpiresAt, string Sha256, FocalPoint? Focal);

/// <summary>
/// Asset URLs bound to a preview token (docs/spec/07-frontend.md#images-in-a-preview): an asset that isn't published has
/// no public URL, and an <c>&lt;img&gt;</c> can't carry the token, so a read through a preview stack adds
/// <c>preview={token id}~{expiry}~{sha256}~{focal x}~{focal y}~{mac}</c> to every asset URL it makes. The MAC
/// (HMAC-SHA256 under a key derived from the media signing key, cut to 16 bytes, base64url) covers the asset, the blob,
/// its focal point, the token and the expiry, which is the token's. The asset endpoint serves that blob for such a URL
/// while the token is live (not expired, not revoked) and its preview still shows the blob as the asset's,
/// <c>private, no-store</c>; transforms take the same policy as published URLs. Nothing else (a published URL, another asset, a later blob) is unlocked by it.
/// </summary>
public static class PreviewAssets
{
    /// <summary>The query parameter.</summary>
    public const string Parameter = "preview";

    /// <summary>The key preview asset URLs are signed with: the media signing key, separated from the transform signatures' use.</summary>
    public static byte[] DeriveKey(byte[] mediaKey) => HMACSHA256.HashData(mediaKey, "aronia preview assets v1"u8);

    /// <summary>The parameter's value for an asset's blob under a preview token.</summary>
    public static string Sign(byte[] key, Guid assetId, string sha256, FocalPoint? focal, PreviewTokenGrant grant)
    {
        var expires = grant.ExpiresAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var (fx, fy) = FocalText(focal);
        var head = $"{grant.TokenId:N}~{expires}~{sha256}~{fx}~{fy}";
        return $"{head}~{Mac(key, assetId, head)}";
    }

    /// <summary>
    /// Reads and checks a parameter's value for an asset: the MAC and the expiry only (the caller checks that the token is
    /// still live and that its preview shows the blob). Null for anything that doesn't verify.
    /// </summary>
    public static PreviewAssetGrant? Verify(byte[] key, Guid assetId, string value, DateTimeOffset now)
    {
        var parts = value.Split('~');
        if (parts.Length != 6 || !Guid.TryParseExact(parts[0], "N", out var tokenId)
            || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || parts[2].Length != 64 || !parts[2].All(Uri.IsHexDigit))
        {
            return null;
        }
        var head = string.Join('~', parts, 0, 5);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(parts[5]), Encoding.ASCII.GetBytes(Mac(key, assetId, head))))
        {
            return null;
        }
        var expires = DateTimeOffset.FromUnixTimeSeconds(seconds);
        if (expires <= now)
        {
            return null;
        }
        FocalPoint? focal = null;
        if (parts[3].Length > 0 && double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
            && double.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
        {
            focal = new FocalPoint(x, y);
        }
        return new PreviewAssetGrant(tokenId, expires, parts[2], focal);
    }

    private static (string X, string Y) FocalText(FocalPoint? focal) => focal is { } f
        ? (Math.Round(f.X, 4).ToString(CultureInfo.InvariantCulture), Math.Round(f.Y, 4).ToString(CultureInfo.InvariantCulture))
        : ("", "");

    private static string Mac(byte[] key, Guid assetId, string head)
    {
        Span<byte> stack = stackalloc byte[256];
        var input = new MediaMac(key, stack);
        input.Append(assetId);
        input.AppendAscii('~');
        input.Append(head);
        return input.Finish();
    }
}

/// <summary>
/// The asset URLs of a read through a preview token: the host's own (<see cref="IAssetUrls"/>), each with the
/// <see cref="PreviewAssets.Parameter"/> that lets the asset endpoint serve the blob the stack shows. URLs an external
/// transformer makes (not the Query API's) are left as they are: it can't serve a blob that isn't published.
/// </summary>
public sealed class PreviewAssetUrls(IAssetUrls inner, byte[] key, PreviewTokenGrant grant) : IAssetUrls
{
    public string? File(Guid assetId, JsonObject? blob) => Bind(inner.File(assetId, blob), assetId, blob);

    public string? Preset(Guid assetId, JsonObject? blob, string preset) => Bind(inner.Preset(assetId, blob, preset), assetId, blob);

    private string? Bind(string? url, Guid assetId, JsonObject? blob)
    {
        if (url is null || !url.Contains(AssetUrls.QueryBasePath + "/assets/", StringComparison.Ordinal)
            || blob?["sha256"] is not JsonValue sha || sha.GetValue<string>() is not { Length: 64 } hash)
        {
            return url;
        }
        FocalPoint? focal = blob["focalPoint"] is JsonObject fp ? new FocalPoint((double?)fp["x"] ?? 0.5, (double?)fp["y"] ?? 0.5) : null;
        var value = PreviewAssets.Sign(key, assetId, hash, focal, grant);
        return $"{url}{(url.Contains('?', StringComparison.Ordinal) ? '&' : '?')}{PreviewAssets.Parameter}={value}";
    }
}
