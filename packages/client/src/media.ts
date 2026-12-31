// Image URLs from asset stubs, within the transform policy (docs/spec/07-frontend.md#images, 10 Platform, media):
// unsigned URLs are a preset or a width bucket, with fmt avif, webp or jpeg (a preset's own formats) and dpr up to 2, and
// the server never renders
// them larger than the source. Anything else is signed on the server; nothing here signs.

/** The default width buckets (`Aronia:Media:Widths`, `GET /api/query/v1/media/policy`'s `widths`). */
export const DEFAULT_WIDTHS: readonly number[] = [64, 128, 256, 384, 640, 750, 828, 1080, 1200, 1600, 1920, 2048, 2560, 3840];

/**
 * The formats an unsigned transform may ask for. AVIF (M10-A) renders within the host's AVIF budget: when it is full the
 * same URL answers WebP for a while (uncached) while the AVIF is generated.
 */
export type ImageFormat = "avif" | "webp" | "jpeg";

/** A preset as the generated `schema.presets` lists it (or `GET /media/policy`). */
export interface PresetInfo {
  readonly width: number | null;
  readonly height: number | null;
  readonly fit?: string;
  readonly formats?: readonly string[];
}

/** What an image URL needs from an asset stub (or an asset's `blob` field read from the Query API). */
export interface ImageSource {
  url?: string | null;
  mediaType?: string | null;
  width?: number | null;
  height?: number | null;
  /** Only decoration: rendered with `alt=""`, and a share image has no `alt`. */
  decorative?: boolean;
}

export interface ImageUrlOptions {
  /** A width bucket. With a preset, the preset scaled to this width. */
  width?: number;
  /** The output format (a preset's own formats; avif, webp or jpeg otherwise). */
  format?: ImageFormat;
  /** Device pixel ratio, 1 or 2. */
  dpr?: 1 | 2;
  /** A named preset from the model. */
  preset?: string;
}

/** Media types the host transforms (SVG, video and other files are served as they are). */
export function isTransformable(mediaType: string | null | undefined): boolean {
  return mediaType === "image/jpeg" || mediaType === "image/png" || mediaType === "image/gif" || mediaType === "image/webp" || mediaType === "image/avif";
}

/**
 * The URL of a transform of the image: the stub's `url` (which already names its file version with `v`) with the
 * transform's parameters. `null` when the asset has no file; the file itself when it isn't an image the host
 * transforms.
 */
export function imageUrl(asset: ImageSource | null | undefined, options: ImageUrlOptions = {}): string | null {
  const url = asset?.url;
  if (!url) return null;
  if (!isTransformable(asset?.mediaType)) return url;
  const params: [string, string][] = [];
  if (options.preset !== undefined) params.push(["preset", options.preset]);
  if (options.width !== undefined) params.push(["w", String(options.width)]);
  if (options.format !== undefined) params.push(["fmt", options.format]);
  if (options.dpr !== undefined && options.dpr !== 1) params.push(["dpr", String(options.dpr)]);
  if (params.length === 0) return url;
  return withTransform(url, params);
}

/** Appends a transform's parameters to an asset URL. */
function withTransform(url: string, params: readonly [string, string][]): string {
  if (params.length === 0) return url;
  const query = params.map(([k, v]) => `${k}=${encodeURIComponent(v)}`).join("&");
  return url + (url.includes("?") ? "&" : "?") + query;
}

/**
 * The width buckets a `srcset` offers for an image: up to the image's own width (the server never enlarges an unsigned
 * transform, so a larger bucket would only repeat the largest file), and with a preset up to its width, without those that
 * would repeat a file. With an `inside` preset whose height decides, or an image too small for the preset, a bucket's file
 * is narrower than the bucket; `imageSrcSet` names the file's width.
 */
export function srcSetWidths(asset: ImageSource, options: { widths?: readonly number[]; preset?: PresetInfo } = {}): number[] {
  return candidates(asset, options).map((c) => c.bucket);
}

/** The buckets of a `srcset`, each with the width its file has: `ImagePlan.Candidates` on the host. */
function candidates(asset: ImageSource, options: { widths?: readonly number[]; preset?: PresetInfo }): { bucket: number; width: number }[] {
  const { width, height } = asset;
  const { preset } = options;
  // DEFAULT_WIDTHS is already sorted; only a caller's list needs a sorted copy.
  const buckets: readonly number[] = options.widths ? [...options.widths].sort((a, b) => a - b) : DEFAULT_WIDTHS;
  // In a box with both sides the bucket for the whole size can be any up to the box: an image too small for it shrinks every render.
  const limit = !width || !height ? Math.min(width ?? Number.POSITIVE_INFINITY, preset?.width ?? Number.POSITIVE_INFINITY) : preset?.width && preset.height ? preset.width : planOf(width, height, preset).width;
  const within = buckets.filter((b) => b <= limit);
  const found: { bucket: number; width: number }[] = [];
  for (const bucket of within.length > 0 ? within : buckets.slice(0, 1)) {
    // The preset scaled to the bucket; one with a single side keeps the image's shape.
    const box = { width: bucket, height: preset?.width && preset.height ? pixels((preset.height * bucket) / preset.width) : null, ...(preset?.fit ? { fit: preset.fit } : {}) };
    const rendered = width && height ? planOf(width, height, box).width : bucket;
    if (found.length === 0 || rendered > found[found.length - 1]!.width) found.push({ bucket, width: rendered });
  }
  return found;
}

/** A `srcset` of width buckets for one format (`url 640w, …`, each with its file's width), from candidates already worked out. */
function srcSetFrom(
  asset: ImageSource,
  found: readonly { bucket: number; width: number }[],
  format: ImageFormat | undefined,
  preset: string | undefined,
): string {
  return found
    .map(({ bucket, width }) => {
      const url = imageUrl(asset, {
        width: bucket,
        ...(format ? { format } : {}),
        ...(preset !== undefined ? { preset } : {}),
      });
      return `${url} ${width}w`;
    })
    .join(", ");
}

/** A `srcset` of width buckets for one format (`url 640w, …`, each with its file's width), or `null` when the asset isn't a transformable image. */
export function imageSrcSet(
  asset: ImageSource | null | undefined,
  options: { widths?: readonly number[]; format?: ImageFormat; preset?: string; presetInfo?: PresetInfo } = {},
): string | null {
  if (!asset?.url || !isTransformable(asset.mediaType)) return null;
  const widthOptions = options.presetInfo ? { ...(options.widths ? { widths: options.widths } : {}), preset: options.presetInfo } : options.widths ? { widths: options.widths } : {};
  return srcSetFrom(asset, candidates(asset, widthOptions), options.format, options.preset);
}

/** Whole pixels, at least one, a half to the even one: how the host rounds a render's size. */
function pixels(value: number): number {
  const rounded = Math.round(value);
  return Math.max(1, rounded - value === 0.5 && rounded % 2 !== 0 ? rounded - 1 : rounded);
}

/** The size of the file the host renders for a box: `ImagePlan` in Aronia.Core, step by step, so the rounding is the same. */
function planOf(width: number, height: number, box: PresetInfo | undefined): { width: number; height: number } {
  const w = box?.width || null;
  const h = box?.height || null;
  if (w === null && h === null) return { width, height };
  // At the box's size: what the image is resized to, and the frame it is cropped or padded into.
  let resize: readonly [number, number];
  let frame: readonly [number, number];
  const scaled = (scale: number) => [pixels(width * scale), pixels(height * scale)] as const;
  if (w === null || h === null) {
    resize = frame = scaled(w !== null ? w / width : h! / height);
  } else if (box?.fit === "fill") {
    resize = frame = [w, h];
  } else if (box?.fit === "inside") {
    resize = frame = scaled(Math.min(w / width, h / height));
  } else if (box?.fit === "contain") {
    resize = scaled(Math.min(w / width, h / height));
    frame = [w, h];
  } else {
    const [rw, rh] = scaled(Math.max(w / width, h / height));
    resize = [Math.max(w, rw), Math.max(h, rh)];
    frame = [w, h];
  }
  // Unsigned transforms never enlarge: the whole plan shrinks by one factor until the resized image fits the source.
  const factor = Math.min(1, width / resize[0], height / resize[1]);
  const shrunk = [pixels(frame[0] * factor), pixels(frame[1] * factor)] as const;
  // A crop's frame stays inside the resized image.
  const crop = frame[0] <= resize[0] && frame[1] <= resize[1];
  return crop
    ? { width: Math.min(shrunk[0], width, pixels(resize[0] * factor)), height: Math.min(shrunk[1], height, pixels(resize[1] * factor)) }
    : { width: shrunk[0], height: shrunk[1] };
}

/**
 * The rendered size of an image: in a preset, the size of the file the host makes by the preset's `fit` (never larger than
 * the image; a side the preset doesn't set follows from the image's shape), or the image's own size.
 */
export function imageSize(asset: ImageSource, preset?: PresetInfo): { width: number | null; height: number | null } {
  const width = asset.width ?? null;
  const height = asset.height ?? null;
  if (!preset || (preset.width == null && preset.height == null)) return { width, height };
  if (!width || !height) return { width: preset.width ?? null, height: preset.height ?? null };
  return planOf(width, height, preset);
}

/** `object-position` for a focal point (fractions from the top left), so a CSS crop keeps the subject in view. */
export function focalPosition(focalPoint: { x: number; y: number } | null | undefined): string | undefined {
  if (!focalPoint) return undefined;
  const pct = (v: number) => `${Math.round(Math.min(1, Math.max(0, v)) * 10000) / 100}%`;
  return `${pct(focalPoint.x)} ${pct(focalPoint.y)}`;
}

/** A preset with its name, as `Image` and the URL helpers take it. */
export type NamedPreset<N extends string = string> = PresetInfo & { readonly name: N };

/** Looks a preset up in the generated `schema` constant: `presetOf(schema, "card")`. Unknown names are compile errors. */
export function presetOf<S extends { readonly presets: { readonly [name: string]: PresetInfo } }, N extends keyof S["presets"] & string>(schema: S, name: N): NamedPreset<N> {
  const preset = schema.presets[name];
  if (!preset) throw new TypeError(`There is no preset '${name}'.`);
  return { ...preset, name };
}

/** Every preset of the generated `schema` constant by name: `presetsOf(schema).card`. Unknown names are compile errors. */
export type PresetsOf<S extends { readonly presets: { readonly [name: string]: PresetInfo } }> = {
  readonly [N in keyof S["presets"] & string]: NamedPreset<N>;
};

/**
 * Every preset of the generated `schema` constant by name, once: `const presets = presetsOf(schema)`, then
 * `<Image preset={presets.card} />`. An unknown name is a compile error.
 */
export function presetsOf<S extends { readonly presets: { readonly [name: string]: PresetInfo } }>(schema: S): PresetsOf<S> {
  const presets: Record<string, NamedPreset> = {};
  for (const [name, preset] of Object.entries(schema.presets)) presets[name] = { ...preset, name };
  return presets as PresetsOf<S>;
}

/**
 * A page's share image for the head (`pageHead`'s and `seoHead`'s `image`). A relative URL is made absolute on the
 * site's origin; an absolute one (as with `Aronia:Media:BaseUrl`) is kept.
 */
export interface ShareImage {
  readonly url: string;
  readonly alt?: string;
  readonly width?: number;
  readonly height?: number;
}

/**
 * A page's share image (Open Graph's `og:image`) from an asset stub and an optional preset: a URL in JPEG or PNG, since
 * not every reader of those tags takes AVIF or WebP, with the rendered size and the asset's alternative text. Any
 * other file (an SVG, a video) gives null. A preset that can't render JPEG or PNG gives null too: pass one that can,
 * or none. Spread over `TemplateHead`'s `image`.
 *
 * Its URL is the stub's (`/api/query/v1/assets/…`), or absolute on `Aronia:Media:BaseUrl` when set. For readers of the
 * tags to fetch `og:image`, that address must be reachable by the public, or a proxy must send `/api/query/v1/assets`
 * to the CMS.
 */
export function shareImageOf(asset: (ImageSource & { alt?: string | null }) | null | undefined, preset?: NamedPreset): ShareImage | null {
  const url = asset?.url;
  if (!url || !isTransformable(asset?.mediaType)) return null;
  let box: PresetInfo;
  const params: [string, string][] = [];
  if (preset) {
    const formats = preset.formats && preset.formats.length > 0 ? preset.formats : ["webp", "jpeg"];
    const format = formats.includes("jpeg") ? "jpeg" : formats.includes("png") ? "png" : null;
    if (format === null) return null;
    box = preset;
    params.push(["preset", preset.name], ["fmt", format]);
  } else {
    // An unsigned transform without a preset needs a width bucket: take the largest one up to a share card's width,
    // or the file's own when it is smaller (the server never enlarges, and `imageSize` shrinks the size to match).
    const limit = asset.width != null && asset.width > 0 ? Math.min(asset.width, 1200) : 1200;
    const chosen = srcSetWidths({ ...asset, width: limit });
    const width = chosen[chosen.length - 1]!;
    box = { width, height: null };
    params.push(["w", String(width)], ["fmt", "jpeg"]);
  }
  const { width, height } = imageSize(asset, box);
  return {
    url: withTransform(url, params),
    ...(asset.alt && !asset.decorative ? { alt: asset.alt } : {}),
    ...(width !== null ? { width } : {}),
    ...(height !== null ? { height } : {}),
  };
}

/** What a `<picture>` (or a plain `<img>`) is built from: see `pictureOf`. */
export interface PictureOptions {
  /** The `sizes` attribute. Default `100vw`. */
  sizes?: string;
  /** A named preset (`presetOf(schema, "card")`): its crop and formats, scaled through the width buckets. */
  preset?: NamedPreset;
  /** The width buckets (`GET /media/policy`'s `widths`). Default the host's defaults. */
  widths?: readonly number[];
  /** The formats, best first; the last is the `<img>` fallback. Default AVIF, WebP, then JPEG (those of a preset's own formats with one). */
  formats?: readonly ImageFormat[];
  /** Alternative text. Default the asset's (localized) `alt`, or empty when it has none or is marked decorative. */
  alt?: string;
  /** Load eagerly with high priority (the largest image above the fold). */
  priority?: boolean;
  /** `loading` when not `priority`. Default `lazy`. */
  loading?: "lazy" | "eager";
}

/** The `<img>` of a picture, its attributes as HTML names them (lower case). */
export interface PictureImg {
  src: string;
  srcset?: string;
  sizes?: string;
  alt: string;
  width?: number;
  height?: number;
  loading: "lazy" | "eager";
  decoding: "async";
  fetchpriority?: "high";
  /** The focal point as `object-position`. */
  objectPosition?: string;
}

/**
 * A responsive image, framework-free (docs/spec/07-frontend.md#images): the `<source>`s, best format first, and the
 * `<img>` fallback, with width-bucketed `srcset`s within the unsigned transform policy (never larger than the file), the
 * rendered size (a preset's box shrunk to the file), the focal point and the loading hints. A file the host doesn't
 * transform (SVG and the like) isn't `transformable`: a plain `<img>` of the file, no `<picture>`. Null when the asset has
 * no file. The framework components (`@aronia-cms/react`'s and `@aronia-cms/astro`'s `Image`) render it.
 */
export function pictureOf(asset: (ImageSource & { alt?: string | null; focalPoint?: { x: number; y: number } | null }) | null | undefined, options: PictureOptions = {}): {
  transformable: boolean;
  sources: { type: string; srcset: string | undefined; sizes: string }[];
  img: PictureImg;
} | null {
  if (!asset?.url) return null;
  const { preset, widths } = options;
  const sizes = options.sizes ?? "100vw";
  const { width, height } = imageSize(asset, preset);
  const objectPosition = focalPosition(asset.focalPoint);
  const common = {
    alt: options.alt ?? (asset.decorative ? "" : (asset.alt ?? "")),
    ...(width !== null ? { width } : {}),
    ...(height !== null ? { height } : {}),
    loading: options.priority ? ("eager" as const) : (options.loading ?? ("lazy" as const)),
    decoding: "async" as const,
    ...(options.priority ? { fetchpriority: "high" as const } : {}),
    ...(objectPosition !== undefined ? { objectPosition } : {}),
  };
  if (!isTransformable(asset.mediaType)) {
    return { transformable: false, sources: [], img: { ...common, src: asset.url } };
  }
  const allowed = preset?.formats?.filter((f): f is ImageFormat => f === "avif" || f === "webp" || f === "jpeg");
  const chosen = (options.formats ?? ["avif", "webp", "jpeg"]).filter((f) => !allowed || allowed.includes(f));
  const order: ImageFormat[] = chosen.length > 0 ? chosen : allowed && allowed.length > 0 ? allowed : ["webp"];
  const fallback = order[order.length - 1]!;
  // The candidates depend on the image, preset and widths only: build them once for every format in this picture.
  const found = candidates(asset, { ...(widths ? { widths } : {}), ...(preset ? { preset } : {}) });
  let fallbackWidth: number | undefined;
  for (let i = found.length - 1; i >= 0; i--) {
    if (found[i]!.bucket <= 1080) {
      fallbackWidth = found[i]!.bucket;
      break;
    }
  }
  fallbackWidth ??= found[0]?.bucket;
  const src = imageUrl(asset, { format: fallback, ...(fallbackWidth !== undefined ? { width: fallbackWidth } : {}), ...(preset ? { preset: preset.name } : {}) })!;
  const fallbackSet = srcSetFrom(asset, found, fallback, preset?.name);
  return {
    transformable: true,
    sources: order.slice(0, -1).map((format) => ({ type: `image/${format}`, srcset: srcSetFrom(asset, found, format, preset?.name), sizes })),
    img: { ...common, src, srcset: fallbackSet, sizes },
  };
}
