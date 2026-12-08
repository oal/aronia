using System.Text.Json.Nodes;

namespace Aronia.Media;

/// <summary>
/// Asset URLs (docs/spec/07-frontend.md#images): <c>{BaseUrl}/api/query/v1/assets/{id}/{name}?v={sha256[..12]}</c> for
/// the file, and the same with <c>&amp;preset={name}</c> for a preset. <c>v</c> changes when the file does, so the URLs
/// are cached for a year (<c>immutable</c>). An external transformer replaces this through DI.
/// </summary>
public interface IAssetUrls
{
    /// <summary>The URL of an asset's file, or null when its blob value has no SHA-256.</summary>
    string? File(Guid assetId, JsonObject? blob);

    /// <summary>The URL of a preset of an asset's image, or null when the file isn't an image transforms can render.</summary>
    string? Preset(Guid assetId, JsonObject? blob, string preset);
}

public sealed class AssetUrls(MediaOptions options) : IAssetUrls
{
    /// <summary>The Query API's path, where assets are served.</summary>
    public const string QueryBasePath = "/api/query/v1";

    public string? File(Guid assetId, JsonObject? blob)
    {
        if (blob?["sha256"] is not JsonValue sha || sha.GetValue<string>() is not { Length: 64 } hash)
        {
            return null;
        }
        var name = MediaTypes.SafeName((string?)blob["name"], (string?)blob["mediaType"] ?? "application/octet-stream");
        return $"{(options.BaseUrl ?? "").TrimEnd('/')}{QueryBasePath}/assets/{assetId:D}/{Uri.EscapeDataString(name)}?v={hash[..12]}";
    }

    public string? Preset(Guid assetId, JsonObject? blob, string preset) =>
        blob is not null && (string?)blob["mediaType"] is { } mediaType && MediaTypes.IsTransformable(mediaType) && File(assetId, blob) is { } url
            ? $"{url}&preset={Uri.EscapeDataString(preset)}"
            : null;
}
