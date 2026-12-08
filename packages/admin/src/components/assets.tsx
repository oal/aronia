// Asset pieces shared by the media library, the asset picker and the editor (docs/spec/13-admin.md#assets): thumbnails
// read through the Authoring API (uploads.file, a width bucket of the transform policy) as data URLs, which the page's
// CSP allows and which work for assets that aren't published (they have no public URL); and making an asset entry for
// an uploaded file in the tab's layer.
import { useQuery } from "@tanstack/react-query";
import { useEffect, useRef } from "react";
import type { AuthoringClient, AuthoringResult } from "@aronia-cms/client/authoring";
import type { UploadResult } from "../api.js";
import { useApp } from "../app.js";
import { useI18n } from "../i18n/i18n.js";
import { blobFieldOf, extensionOf, kindOf, typeForFile } from "../model/assets.js";
import type { FormModel } from "../model/form.js";
import { Icon, type IconName } from "./icons.js";

function readAsDataUrl(blob: Blob): Promise<string> {
  return new Promise((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => resolve(typeof reader.result === "string" ? reader.result : "");
    reader.onerror = () => reject(reader.error ?? new Error("The file could not be read."));
    reader.readAsDataURL(blob);
  });
}

/** The thumbnail widths asked for: buckets of the default transform policy (an unsigned transform). */
export type ThumbWidth = 256 | 384 | 1080;

/** A rendering of an uploaded image (a data URL) at a width, read through the Authoring API. */
export function useThumbnail(sha256: string | null, mediaType: string | null, width: ThumbWidth = 256) {
  const { api } = useApp();
  const image = mediaType === null || (mediaType.startsWith("image/") && mediaType !== "image/svg+xml");
  return useQuery({
    queryKey: ["thumbnail", sha256, width],
    enabled: sha256 !== null && image,
    staleTime: Number.POSITIVE_INFINITY,
    retry: false,
    queryFn: async () => readAsDataUrl(await api.call("uploads.file", { sha256: sha256!, w: width })),
  });
}

const KIND_ICONS: { readonly [kind: string]: IconName } = { image: "image", video: "video", audio: "audio", document: "file" };

/** What a thumbnail shows: a file and, for an image, where its focal point is. */
export interface ThumbFile {
  sha256: string;
  mediaType: string | null;
  name: string | null;
  focalPoint?: { x?: number; y?: number } | null | undefined;
}

/**
 * An asset's thumbnail: the image cropped around its focal point (CSS variables set through the DOM, which the CSP
 * allows), else an icon for its kind with the file's extension.
 */
export function AssetThumb({ file, alt, width = 384, className }: { file: ThumbFile | null; alt: string; width?: ThumbWidth; className?: string }) {
  const { t } = useI18n();
  const thumb = useThumbnail(file?.sha256 ?? null, file?.mediaType ?? null, width);
  const ref = useRef<HTMLSpanElement>(null);
  const fx = file?.focalPoint?.x ?? 0.5;
  const fy = file?.focalPoint?.y ?? 0.5;
  useEffect(() => {
    ref.current?.style.setProperty("--fx", `${fx * 100}%`);
    ref.current?.style.setProperty("--fy", `${fy * 100}%`);
  }, [fx, fy]);
  const kind = kindOf(file?.mediaType);
  return (
    <span ref={ref} className={`asset-thumb${className ? ` ${className}` : ""}`} data-kind={kind}>
      {thumb.data ? (
        <img src={thumb.data} alt={alt} />
      ) : (
        <span className="asset-thumb-empty" role={alt ? "img" : undefined} aria-label={alt || undefined}>
          {thumb.isFetching ? <span className="asset-thumb-loading" aria-hidden="true" /> : <Icon name={KIND_ICONS[kind] ?? "file"} />}
          {!thumb.isFetching ? <span className="asset-thumb-ext">{extensionOf(file?.name) ?? (file ? "" : t("editor.asset.noPreview"))}</span> : null}
        </span>
      )}
    </span>
  );
}

export type CreatedEntry = AuthoringResult<"entries.create">;

/**
 * Makes the asset entry for an uploaded file (entries.create) where the tab's edits go: the type among `candidates`
 * that fits the file, its blob field naming the file, in `locale` when the type is localized.
 */
export async function createAssetEntry(
  api: AuthoringClient,
  model: FormModel,
  blob: UploadResult["blob"],
  options: { candidates: readonly string[]; site?: string | null; locale: string | null; changeset: string | null; noType: string },
): Promise<{ entry: CreatedEntry; type: string }> {
  const type = typeForFile(model, options.candidates, blob.mediaType);
  if (!type) throw new Error(options.noType);
  const def = model.types.get(type);
  const entry = await api.call("entries.create", {
    type,
    ...(options.site ? { site: options.site } : {}),
    locale: def?.localized ? options.locale : null,
    ...(options.changeset ? { changeset: options.changeset } : { target: "shared" }),
    fields: { [blobFieldOf(def)]: { sha256: blob.sha256, name: blob.name } },
  });
  return { entry, type };
}
