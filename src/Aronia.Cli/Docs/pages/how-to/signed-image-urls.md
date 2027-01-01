# Sign image URLs

Generate signed transform URLs for crops and formats outside the unsigned policy, and manage the signing key.

> **At a glance**
>
> Sign image URLs only for dynamic transforms that cannot be named ahead of time, such as content-driven crops or PNG exports without a preset that lists `png`. Always sign on the server so the media signing key never reaches the browser.
>
> - Declare an `[ImagePreset]` for fixed crops first, because [you may not need to sign anything](/docs/how-to/signed-image-urls#you-may-not-need-to-sign-anything) and built-in image helpers never sign URLs.
> - Check [what needs a signature](/docs/how-to/signed-image-urls#what-needs-a-signature): `h`, `fit`, `q`, `fp`, `dpr=3`, `fmt` outside a preset's formats, widths outside the configured buckets, and, without a preset, `fmt` or `dpr` alone (without a bucket `w`) return `403` without a valid `sig`, and only signed transforms can enlarge an image past its original size.
> - Build `sig` from the asset's current `url` (including `v`, excluding `sig`, `access`, and `preview`) in [C#](/docs/how-to/signed-image-urls#sign-in-c) or [JavaScript](/docs/how-to/signed-image-urls#sign-in-javascript).
> - Set `Aronia:Media:SigningKey` explicitly whenever an external front end signs URLs, and plan ahead before rotating [the signing key](/docs/how-to/signed-image-urls#the-signing-key) because there is no two-key grace period.

Image URLs accept transform parameters such as `?w=640&fmt=webp` to request a 640-pixel WebP image. A fixed set of transforms works without a signature so caches store fewer variants. Anything outside that set, such as an arbitrary height crop or a `fmt=png` output without a preset that lists `png`, requires a `sig` query parameter signed with the host's media signing key.

## You may not need to sign anything

Aronia's built-in image helpers do not sign URLs. Razor's `<Picture>`, the React and Astro `<Image>` components, and [`pictureOf`](/docs/ref/js/client#images) from `@aronia-cms/client` build URLs using only presets and width buckets, so their output needs no signature. `imageUrl` takes `width` and `format` as given. `imageSrcSet` uses the `widths` list you pass, or the default buckets, and takes `format` as given. Pass a width bucket and, with a preset, one of the preset's formats to produce an unsigned URL.

> **Tip: Use a preset for a fixed transform**
>
> If the transform you want is always the same, such as a 1200 × 630 crop for social cards, declare it as a preset on the model instead of signing it.

```csharp
[ImagePreset("social", Width = 1200, Height = 630, Fit = ImageFit.Cover)]
public sealed partial class SiteModel : IContentModel;
```

A preset defines its own height, fit, and formats, and anyone can request it by name (`?preset=social`) without a signing key. See [Media](/docs/topics/media) for presets and the components that use them. Sign URLs only when a transform varies dynamically and cannot be declared ahead of time. Common examples include a crop sized from content fields, a per-page focal point, or a PNG export without a preset that lists `png`.

## What needs a signature

| Unsigned | Signed only |
| --- | --- |
| `preset`, with an optional `w` from the width buckets and an optional `fmt` among the preset's formats | `h` (height) |
| `w` from the width buckets (`Aronia:Media:Widths`, `64` to `3840` by default), with an optional `fmt` of `avif`, `webp`, or `jpeg` | `w` outside the buckets |
| `dpr` of `1` or `2` | `dpr=3` |
|  | `fit` (`cover`, `contain`, `fill`, `inside`) |
|  | `q` (quality, `1` to `100`) |
|  | `fp` (a focal point `x,y`, both from `0` to `1`) |
|  | `fmt=png` without a preset, or with a preset that does not list `png` |
|  | `preset` with a `fmt` not among the preset's formats |

> **Note: Without a preset, fmt and dpr alone need a signature**
>
> Without a preset, an unsigned URL requires a bucket `w`. Passing `fmt` or `dpr` on its own requires a signature.

Unsigned transforms never enlarge an image past its original size, whereas signed transforms can. Neither renders more than [`Aronia:Media:MaxDimension`](/docs/ref/configuration#media-and-blob-storage) (`8192`) pixels on a side.

A transform outside the unsigned set without a valid signature returns `403` (`refused`, reason [`signatureRequired`](/docs/ref/problems)). Duplicate query parameters return `400` before asset or signature checks run. An invalid parameter such as `fit=stretch` returns `400` (`usage`, reason `badTransform`) once the asset, `v`, and `access` or `preview` checks pass. This applies to signed and unsigned URLs.

### Read the policy

`GET /api/query/v1/media/policy` returns what the host allows, without a token:

```json
{
  "widths": [64, 128, 256, 384, 640, 750, 828, 1080, 1200, 1600, 1920, 2048, 2560, 3840],
  "formats": ["avif", "webp", "jpeg"],
  "dpr": [1, 2],
  "enlarge": false,
  "defaultQuality": 80,
  "maxDimension": 8192,
  "presets": [
    { "name": "social", "width": 1200, "height": 630, "fit": "cover", "formats": ["webp", "jpeg"] }
  ],
  "signed": {
    "parameters": ["w", "h", "fit", "fmt", "q", "dpr", "fp", "preset"],
    "formats": ["avif", "webp", "jpeg", "png"],
    "fits": ["cover", "contain", "fill", "inside"],
    "quality": { "min": 1, "max": 100 },
    "dpr": [1, 2, 3],
    "enlarge": true,
    "algorithm": "sig: base64url of the first 16 bytes of HMAC-SHA256 over '{assetId}?{the other parameters sorted by name, as name=value joined by &}'."
  }
}
```

The top-level fields show what an unsigned URL can request. `signed` shows what a signed URL adds.

## How a signature is made

An image's `url` field from the Query API looks like this:

```text
/api/query/v1/assets/0b6f5f8e-3c1a-4d2e-9f47-1a2b3c4d5e6f/harbour.jpg?v=4f1c2a8e0b7d
```

`v` identifies the file's current version. To sign a transform:

1. Take `v` and all transform query parameters. Omit `sig`, `access`, and `preview`. The `access` and `preview` parameters authorize restricted or preview assets and are checked separately.
2. Sort the remaining parameters by name using ordinal string comparison, and format each as `name=value` joined by `&`. Do not percent-encode the values here. For example, write a focal point as `fp=0.5,0.3`.
3. Prefix the lowercase, hyphenated asset ID and `?`:

   ```text
   0b6f5f8e-3c1a-4d2e-9f47-1a2b3c4d5e6f?fit=cover&fmt=webp&h=500&v=4f1c2a8e0b7d&w=500
   ```
4. Compute the HMAC-SHA256 of the UTF-8 bytes of that string using the raw bytes of the base64 signing key, not the base64 text itself.
5. Take the first 16 bytes of the digest and encode them as unpadded base64url (22 characters).
6. Add the signature to the URL as `sig`, with all query parameter values percent-encoded as usual:

   ```text
   /api/query/v1/assets/0b6f5f8e-3c1a-4d2e-9f47-1a2b3c4d5e6f/harbour.jpg?v=4f1c2a8e0b7d&w=500&h=500&fit=cover&fmt=webp&sig=…
   ```

Parameter order in the final URL does not matter because the host sorts them before verifying.

> **Warning: A new file upload invalidates old signed URLs**
>
> Because `v` is part of the signature, uploading a new file changes the asset's `url` and invalidates old signed URLs. Build signed URLs from the asset's current `url` each time you render.

For a public asset on a host that writes the transform cache, a signed transform with `v` is served as immutable for one year and kept in that cache. A [site-only host](/docs/how-to/site-only-hosts) keeps these renders in memory instead. If writing to the cache store fails, the host serves the image without caching and renders it again on the next request. For AVIF encoding limits, see [Media and image transforms](/docs/topics/media#image-presets-and-transforms).

## Sign in C#

Inside an Aronia host, use the host's built-in key and signer. `AssetServer.SigningKeyAsync` returns the signing key from configuration or the database, and `ImageTransform.Sign` computes the signature. This service adds a signed transform to an asset's URL:

```csharp
using System.Text;
using Aronia;
using Aronia.Media;
using Microsoft.AspNetCore.WebUtilities;

public sealed class SignedImages(AssetServer assets)
{
    // Checked apart from the signature: kept in the URL, left out of what is signed.
    private static readonly string[] Unsigned = ["sig", RestrictedAssets.Parameter, PreviewAssets.Parameter];

    public async Task<string?> UrlAsync(IAssetReference? image, IReadOnlyDictionary<string, string> transform, CancellationToken cancellationToken = default)
    {
        if (image?.File?.Url is not { } url)
        {
            return null;
        }
        var query = url.IndexOf('?', StringComparison.Ordinal);
        var parameters = (query < 0 ? [] : QueryHelpers.ParseQuery(url[query..]))
            .ToDictionary(p => p.Key, p => p.Value.ToString(), StringComparer.Ordinal);
        foreach (var (name, value) in transform)
        {
            parameters[name] = value;
        }
        var signed = parameters.Where(p => !Unsigned.Contains(p.Key)).ToDictionary(StringComparer.Ordinal);
        parameters["sig"] = ImageTransform.Sign(await assets.SigningKeyAsync(cancellationToken), image.Id, signed);

        var result = new StringBuilder(query < 0 ? url : url[..query]);
        var separator = '?';
        foreach (var (name, value) in parameters)
        {
            result.Append(separator).Append(Uri.EscapeDataString(name)).Append('=').Append(Uri.EscapeDataString(value));
            separator = '&';
        }
        return result.ToString();
    }
}
```

Register it with `builder.Services.AddSingleton<SignedImages>()` and call it when rendering, such as from a Razor template with an `Asset<Image>` field:

```csharp
var src = await images.UrlAsync(Entry.Hero, new Dictionary<string, string> { ["w"] = "500", ["h"] = "500", ["fit"] = "cover", ["fmt"] = "webp" });
```

Outside the host, using the signing key from configuration, you can compute the signature directly:

```csharp
using System.Security.Cryptography;
using System.Text;

static string Sign(byte[] key, Guid assetId, IEnumerable<KeyValuePair<string, string>> parameters)
{
    var canonical = assetId.ToString("D") + "?" + string.Join('&', parameters
        .Where(p => p.Key is not ("sig" or "access" or "preview"))
        .OrderBy(p => p.Key, StringComparer.Ordinal)
        .Select(p => $"{p.Key}={p.Value}"));
    var mac = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(canonical));
    return Convert.ToBase64String(mac.AsSpan(0, 16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
```

## Sign in JavaScript

> **Warning: Sign URLs on the server, not in browser code**
>
> Always sign URLs on the server, because signing in browser code would expose the key.

In server-side Node code, store the same value as `Aronia:Media:SigningKey` in an environment variable, such as `ARONIA_MEDIA_SIGNING_KEY`:

```ts
import { createHmac } from "node:crypto";
import type { AssetStub } from "@aronia-cms/client";

const key = Buffer.from(process.env.ARONIA_MEDIA_SIGNING_KEY!, "base64");
// Checked apart from the signature: kept in the URL, left out of what is signed.
const unsigned = new Set(["sig", "access", "preview"]);

export function signedImageUrl(asset: AssetStub | null | undefined, transform: Record<string, string | number>): string | null {
  if (!asset?.url) return null;
  const url = new URL(asset.url, "http://relative.invalid");
  for (const [name, value] of Object.entries(transform)) url.searchParams.set(name, String(value));
  const canonical = [...url.searchParams]
    .filter(([name]) => !unsigned.has(name))
    .sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0))
    .map(([name, value]) => `${name}=${value}`)
    .join("&");
  const sig = createHmac("sha256", key).update(`${asset.id.toLowerCase()}?${canonical}`).digest().subarray(0, 16).toString("base64url");
  url.searchParams.set("sig", sig);
  return url.origin === "http://relative.invalid" ? url.pathname + url.search : url.href;
}
```

```ts
const src = signedImageUrl(page.fields.hero, { w: 500, h: 500, fit: "cover", fmt: "webp" });
```

`URLSearchParams` decodes values when reading and percent-encodes them when writing, so the signature is computed over raw values as the host expects. The asset's `url` is relative unless the host sets `Aronia:Media:BaseUrl`, and this function preserves whichever format it receives.

## The signing key

`Aronia:Media:SigningKey` is the base64-encoded key. Use at least 32 random bytes:

```sh
openssl rand -base64 32
```

If you do not set `Aronia:Media:SigningKey`, the host generates a 32-byte key once and stores it in the database so all host replicas share it automatically. That works when only the host signs URLs through `AssetServer`. External signers such as a JavaScript front end cannot read the database key, so set `Aronia:Media:SigningKey` explicitly and give the external signer the same value.

Set the same `Aronia:Media:SigningKey` value on every replica, and keep it in a secret store instead of `appsettings.json`. Each process reads the key once when first needed, so changes take effect when the replicas restart.

The key also signs preview asset URLs and restricted asset URLs. Rotating the key, or setting `Aronia:Media:SigningKey` for the first time on a host that previously used the database-stored key, has these effects:

- Existing signed transform URLs for signature-required transforms outside the unsigned policy return `403`. A `sig` on a within-policy transform is ignored, so those URLs keep working after rotation. Copies already in browser or CDN caches keep being served until they expire, which can be up to a year for URLs with `v`. Revalidate or republish pages containing signed URLs so they render with new signatures.
- Existing preview asset URLs stop working until you reopen the preview.
- Existing restricted asset URLs stop working before their expiration. Readers receive new URLs on their next read.

> **Warning: Rotating the key has no grace period**
>
> There is no grace period with two active keys, so change the key when you can re-render pages containing signed URLs.

Source: https://getaronia.com/docs/how-to/signed-image-urls
