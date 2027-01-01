# Media and image transforms

Asset types, content-addressed blobs, focal points, image presets, AVIF/WebP transforms, and blob storage.

> **At a glance**
>
> Assets are versioned content entries backed by immutable SHA-256 blobs, so uploads follow the same draft, changeset, and publish lifecycle as pages. New uploads stay private until their asset entry is published.
>
> - Use the four built-in [asset types](/docs/topics/media#asset-types) (`Image`, `Video`, `Audio`, `File`) or declare custom `[Asset]` records; raster images containing location coordinates are stripped before storage, and hosts without an image processor refuse raster image uploads.
> - Call `cms.UseNetVips()` and define `[ImagePreset]` attributes for unsigned [on-the-fly transforms](/docs/topics/media#image-presets-and-transforms) that never enlarge past the source size and apply focal points automatically on `Cover` crops.
> - Unsigned URLs only serve declared presets (in a preset's formats, which may include `png`) or configured width buckets (`avif`, `webp`, `jpeg`), while arbitrary crops, width-bucket `png`, `dpr=3`, and custom quality require a signed URL (`sig`).
> - Configure local disk, S3, or Azure in [blob storage](/docs/topics/media#blob-stores-and-cleanup); background jobs prune unreferenced blobs after 1 day and unused cached transforms after 30 days by default.

Assets in Aronia are full content entries with binary files stored as immutable, content-addressed **blobs**, each identified by its SHA-256 hash. They share the same draft, [changeset](/docs/topics/changesets), localization, reference-tracking, and publish lifecycle as pages and entries.

## Asset types

Aronia includes four built-in asset types in the `Aronia.Assets` namespace: `Image`, `Video`, `Audio`, and `File`. They are added to your schema manifest automatically whenever a content field references one (such as `Asset<Aronia.Assets.Image>` or `Asset<IImage>`). Each includes an invariant `Blob` field alongside localized metadata: `Image` has an invariant `Decorative` boolean plus localized `Alt` and `Caption`; `Video` and `Audio` have `Title` and `Caption`; `File` has `Title` and `Description`.

Mark a picture decorative when it is only decoration: the publish reminder skips it, and front ends render `alt=""` by default (an explicit `alt` in a template still wins). A decorative asset's asset stub has `decorative: true`, and its share image has no `alt`.

You can also declare custom asset types by applying `[Asset("key")]` and implementing `IImage`, `IVideo`, `IAudio`, or `IFile` when you need extra metadata such as photographer credits or licensing terms:

```csharp
[Asset("photo"), Localized]
public sealed partial record Photo : IImage
{
    [Invariant]
    public AssetBlob? Blob { get; init; }

    [Title, Display("Alt text")]
    public string? Alt { get; init; }

    [Invariant]
    public string? Credit { get; init; }
}
```

Uploading a replacement file creates a new version pointing to a new SHA-256 blob without mutating the old one. Newly uploaded files remain private until their asset entry is published. In preview sessions, the host appends a short-lived `preview` grant parameter so editors can preview unpublished uploads.

When an uploaded raster image (JPEG, PNG, WebP, AVIF, or GIF) contains coordinates anywhere in its metadata, Aronia rotates it upright using its EXIF orientation, strips its metadata, and re-encodes it before storing. HEIC uploads are refused with `usage`/`badUpload` because the shipped processor cannot read or check them.

The color profile, animation frames, and credits (artist, copyright, description, and IPTC in JPEG, plus XMP `dc:creator`, `dc:rights`, `dc:description`, and `photoshop:Credit`) stay; JPEG keeps EXIF, XMP, and IPTC, PNG, WebP, and AVIF keep EXIF and XMP only, and GIF keeps none. Images without coordinates are stored as uploaded, including any place names in their metadata.

> **Warning: Already-stored images keep their coordinates**
>
> The coordinate check runs when a file is uploaded. Images already stored (including those uploaded before 0.1.0-preview.20) keep what they have, so upload the image again to have its coordinates removed.

Raster images require an image processor on the host (`cms.UseNetVips()`). Without one, the host cannot check raster images and refuses them with `usage`/`notSupported`, while documents, video, and audio still work. An image file with an abnormal number of segments (more than 4,096 segments in a JPEG) is refused with `badUpload`. If the image processor cannot decode an upload, Aronia refuses it with `usage`/`badUpload`, returning the decoder error without temporary staging paths. The upload limits are listed in [Configuration](/docs/ref/configuration).

## Image presets and transforms

Enable on-the-fly image transforms on the host with `Aronia.Media.NetVips` (`cms.UseNetVips()`). Declare reusable **image presets** on your content model class:

```csharp
[ImagePreset("card", Width = 640, Height = 360, Fit = ImageFit.Cover, Formats = [ImageFormat.Avif, ImageFormat.Webp])]
[ImagePreset("wide", Width = 1600, Fit = ImageFit.Inside)]
public sealed partial class SiteModel : IContentModel;
```

A preset can set only `Width` or only `Height`. The other side then follows from the image's shape: with `Height = 360`, a 2400 × 1600 image renders at 540 × 360. A width bucket (`w`) scales the preset and keeps that shape.

With both sides set, `Fit` controls how the image fits the box. `Cover` crops it to the box, `Fill` stretches it, and `Contain` pads it. `Inside` scales the image to fit inside the box without padding, so the file can be narrower or shorter than the box: in a 640 × 640 preset, a 1200 × 800 image renders at 640 × 427. Unsigned presets (and the image helpers and `<Picture>`) never enlarge an image; a signed preset URL may enlarge, up to `Aronia:Media:MaxDimension`. The image helpers and `<Picture>` output the rendered file's actual dimensions.

Request presets inline via `select` (`hero:card:wide`) on the [Query API](/docs/ref/query-api), or pass them to Razor's `<Picture>` component (`Preset="card"`) and the JavaScript `<Image>` components. In JavaScript, `presetsOf(schema)` from `@aronia-cms/client` returns every preset by name once, so `const presets = presetsOf(schema)` and `<Image preset={presets.card} … />` are typed, with an unknown name a compile error. The Astro and React `Image` components take `pictureClass` and `pictureClassName` for the `<picture>`; `class` or `className` stays on the `<img>`. SVG and other files the host doesn't transform render as a plain `<img>` with no `<picture>`, so neither class has a `<picture>` to style.

For link previews, `shareImageOf(asset, preset?)` builds a page's share image in JPEG (or PNG when the preset allows PNG but not JPEG) with its alt text (unless the picture is decorative) and rendered size. It returns `null` for an SVG, a file the host doesn't transform, or a preset that allows neither JPEG nor PNG. Without a preset, it uses the largest valid width bucket up to 1200, capped by the source width.

Pass the result to a template's `head` as `image`; the head helpers write the Open Graph and Twitter card tags (see [Headless front ends](/docs/topics/headless)). In Razor, `<PageHead Image="@ShareImageOf(Entry.Hero, "card")" />` does the same (see [Razor sites](/docs/topics/razor)).

| Transform mode | What it allows |
| --- | --- |
| Unsigned | Any named `preset` (with an optional width bucket and one of the preset's formats), or a configured width bucket `w` (default 64, 128, 256, 384, 640, 750, 828, 1080, 1200, 1600, 1920, 2048, 2560, 3840) with `fmt=avif`, `webp`, or `jpeg` (AVIF within its CPU budget) and `dpr` 1–2. Never enlarges past the source dimensions. |
| Signed (`sig`) | Height bounded by `Aronia:Media:MaxDimension` (default 8192 pixels on a side, after `dpr`), crop fit (`cover`, `contain`, `fill`, `inside`), `fmt=png`, quality (`q`), `dpr=3`, custom focal points (`fp=x,y`), and may enlarge the source. |

To sign a transform that is outside the unsigned policy, see [Sign image URLs](/docs/how-to/signed-image-urls).

Editors can set a [focal point](/docs/editor-guide/media#alt-text-and-focal-points) (`x` and `y` from `0` to `1`) on an image's `Blob` in the admin UI. `cover` crops use it automatically so subjects stay centered across aspect ratios.

Encoding AVIF is CPU-intensive. When `Aronia:Media:MaxConcurrentAvifEncodes` is reached, Aronia serves WebP immediately with `Cache-Control: no-store` and `Aronia-Transform-Fallback: webp`. On a host that writes the transform cache, a background job generates the AVIF variant for later requests; a site-only host keeps renders in memory only and generates no background AVIF.

Inspect the active transform policy and limits at `GET /api/query/v1/media/policy`. For memory-constrained hosts, see [Run Aronia on a small server](/docs/how-to/small-server).

## Thumbnails of PDFs and videos

The admin shows an icon for files that aren't images. To show a PDF's first page and a frame of a video instead, add the optional package `Aronia.Media.Thumbnails` to the host, beside `UseNetVips()`:

```csharp
cms.UseNetVips().UseThumbnails();
```

The package runs two programs that you install on the server: `pdftoppm` for PDFs and `ffmpeg` for MP4, MOV, WebM, and AVI videos. In a Debian or Ubuntu image:

```dockerfile
RUN apt-get update && apt-get install -y --no-install-recommends ffmpeg poppler-utils
```

Install only one of them if you need only that kind. The host logs a warning at startup for a program it can't find, and those files keep their icon. So does a file the program can't read, such as an encrypted PDF.

Each program runs as its own process with a time limit, so a damaged file can't crash the host. Thumbnails are made when the admin first asks for them and cached with the image renders. Public asset URLs never make one. The settings are listed under [Configuration](/docs/ref/configuration).

To make thumbnails another way, register your own `IThumbnailer` instead of the package.

## Blob stores and cleanup

Set up local disk, S3, or Azure in [Store uploads in S3 or Azure Blob Storage](/docs/how-to/blob-storage). New projects store uploads on local disk with `cms.UseFileSystemBlobs(path)` by default.

Built-in background jobs delete unreferenced blobs after `Aronia:Media:BlobGracePeriod` (default 1 day) from when they were last uploaded. They also remove cached image transforms unused for `Aronia:Media:TransformCacheRetention` (default 30 days), measured from last use, not creation.

Source: https://getaronia.com/docs/topics/media
