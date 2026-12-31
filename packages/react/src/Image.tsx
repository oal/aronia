import type { ImgHTMLAttributes, ReactNode } from "react";
import { pictureOf, type AssetStub, type ImageFormat, type NamedPreset } from "@aronia-cms/client";
import { stegaClean } from "@aronia-cms/preview";

export interface ImageProps extends Omit<ImgHTMLAttributes<HTMLImageElement>, "src" | "srcSet" | "width" | "height" | "alt" | "sizes"> {
  /** The asset stub (or null, which renders nothing). */
  asset: AssetStub | null | undefined;
  /** The `sizes` attribute: how wide the image is shown, so the browser picks a width from the `srcset`. Default `100vw`. */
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
  /** Class name for the `<picture>` around the sources and `<img>`; not applied when the file renders as a plain `<img>` (an SVG). */
  pictureClassName?: string;
}

/**
 * An image from an asset stub (docs/spec/07-frontend.md#images): a `<picture>` with a WebP source and a JPEG fallback,
 * width-bucketed `srcset`s within the unsigned transform policy (never larger than the file), the intrinsic size so
 * nothing shifts, the focal point as `object-position`, lazy loading, and `alt` from the asset. Nothing is signed
 * here: presets and width buckets need no signature. SVG and other files render as a plain `<img>` of the file, which has
 * no `<picture>` element for `pictureClassName` to style (`className` goes on the `<img>` either way).
 */
export function Image({ asset, sizes, preset, widths, formats, alt, priority, pictureClassName, style, loading, ...rest }: ImageProps): ReactNode {
  const picture = pictureOf(asset, {
    ...(sizes !== undefined ? { sizes } : {}),
    ...(preset ? { preset } : {}),
    ...(widths ? { widths } : {}),
    ...(formats ? { formats } : {}),
    ...(alt !== undefined ? { alt } : {}),
    ...(priority ? { priority } : {}),
    ...(loading === "lazy" || loading === "eager" ? { loading } : {}),
  });
  if (!picture) return null;
  const { img } = picture;
  const common = {
    ...rest,
    // Alternative text without stega marks (docs/spec/07-frontend.md#stega).
    alt: stegaClean(img.alt),
    ...(img.width !== undefined ? { width: img.width } : {}),
    ...(img.height !== undefined ? { height: img.height } : {}),
    loading: img.loading,
    decoding: img.decoding,
    ...(img.fetchpriority ? { fetchPriority: img.fetchpriority } : {}),
    style: { objectPosition: img.objectPosition, ...style },
  };
  if (!picture.transformable) {
    return <img {...common} src={img.src} />;
  }
  return (
    <picture className={pictureClassName}>
      {picture.sources.map((source) => (
        <source key={source.type} type={source.type} srcSet={source.srcset} sizes={source.sizes} />
      ))}
      <img {...common} src={img.src} srcSet={img.srcset} sizes={img.sizes} />
    </picture>
  );
}
