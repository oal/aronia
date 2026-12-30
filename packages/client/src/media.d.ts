/** The default width buckets (`Aronia:Media:Widths`, `GET /api/query/v1/media/policy`'s `widths`). */
export declare const DEFAULT_WIDTHS: readonly number[];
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
export declare function isTransformable(mediaType: string | null | undefined): boolean;
/**
 * The URL of a transform of the image: the stub's `url` (which already names its file version with `v`) with the
 * transform's parameters. `null` when the asset has no file; the file itself when it isn't an image the host
 * transforms.
 */
export declare function imageUrl(asset: ImageSource | null | undefined, options?: ImageUrlOptions): string | null;
/**
 * The width buckets a `srcset` offers for an image: up to the image's own width (the server never enlarges an unsigned
 * transform, so a larger bucket would only repeat the largest file), and with a preset up to its width, without those that
 * would repeat a file. With an `inside` preset whose height decides, or an image too small for the preset, a bucket's file
 * is narrower than the bucket; `imageSrcSet` names the file's width.
 */
export declare function srcSetWidths(asset: ImageSource, options?: {
    widths?: readonly number[];
    preset?: PresetInfo;
}): number[];
/** A `srcset` of width buckets for one format (`url 640w, …`, each with its file's width), or `null` when the asset isn't a transformable image. */
export declare function imageSrcSet(asset: ImageSource | null | undefined, options?: {
    widths?: readonly number[];
    format?: ImageFormat;
    preset?: string;
    presetInfo?: PresetInfo;
}): string | null;
/**
 * The rendered size of an image: in a preset, the size of the file the host makes by the preset's `fit` (never larger than
 * the image; a side the preset doesn't set follows from the image's shape), or the image's own size.
 */
export declare function imageSize(asset: ImageSource, preset?: PresetInfo): {
    width: number | null;
    height: number | null;
};
/** `object-position` for a focal point (fractions from the top left), so a CSS crop keeps the subject in view. */
export declare function focalPosition(focalPoint: {
    x: number;
    y: number;
} | null | undefined): string | undefined;
/** A preset with its name, as `Image` and the URL helpers take it. */
export type NamedPreset<N extends string = string> = PresetInfo & {
    readonly name: N;
};
/** Looks a preset up in the generated `schema` constant: `presetOf(schema, "card")`. Unknown names are compile errors. */
export declare function presetOf<S extends {
    readonly presets: {
        readonly [name: string]: PresetInfo;
    };
}, N extends keyof S["presets"] & string>(schema: S, name: N): NamedPreset<N>;
/** Every preset of the generated `schema` constant by name: `presetsOf(schema).card`. Unknown names are compile errors. */
export type PresetsOf<S extends {
    readonly presets: {
        readonly [name: string]: PresetInfo;
    };
}> = {
    readonly [N in keyof S["presets"] & string]: NamedPreset<N>;
};
/**
 * Every preset of the generated `schema` constant by name, once: `const presets = presetsOf(schema)`, then
 * `<Image preset={presets.card} />`. An unknown name is a compile error.
 */
export declare function presetsOf<S extends {
    readonly presets: {
        readonly [name: string]: PresetInfo;
    };
}>(schema: S): PresetsOf<S>;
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
export declare function shareImageOf(asset: (ImageSource & {
    alt?: string | null;
}) | null | undefined, preset?: NamedPreset): ShareImage | null;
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
    /** Alternative text. Default the asset's (localized) `alt`, or empty (decorative) when it has none. */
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
export declare function pictureOf(asset: (ImageSource & {
    alt?: string | null;
    focalPoint?: {
        x: number;
        y: number;
    } | null;
}) | null | undefined, options?: PictureOptions): {
    transformable: boolean;
    sources: {
        type: string;
        srcset: string | undefined;
        sizes: string;
    }[];
    img: PictureImg;
} | null;
