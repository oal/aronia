// Asset pieces shared by the media library, the asset picker and the editor (docs/spec/13-admin.md#assets): thumbnails
// read through the Authoring API (uploads.file, a width bucket of the transform policy) as data URLs, which the page's
// CSP allows and which work for assets that aren't published (they have no public URL); and making an asset entry for
// an uploaded file in the tab's layer.
import { useQuery } from "@tanstack/react-query";
import { useEffect, useRef } from "react";
import type { AuthoringClient, AuthoringResult } from "@aronia-cms/client/authoring";
import { isAroniaError } from "@aronia-cms/client";
import { describeProblem, type ProblemView, type UploadResult } from "../api.js";
import { useApp } from "../app.js";
import { useI18n, type I18n } from "../i18n/i18n.js";
import { blobFieldOf, extensionOf, kindOf, kindsTaken } from "../model/assets.js";
import type { UploadTarget } from "../model/create.js";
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

/** A rendering of an uploaded image, or of a file the host makes a thumbnail of (a data URL), at a width, read through the Authoring API. */
export function useThumbnail(sha256: string | null, mediaType: string | null, width: ThumbWidth = 256) {
  const { api, config } = useApp();
  const shown = mediaType === null || (mediaType.startsWith("image/") && mediaType !== "image/svg+xml") || config.thumbnails.includes(mediaType);
  return useQuery({
    queryKey: ["thumbnail", sha256, width],
    enabled: sha256 !== null && shown,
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
 * allows), or the picture the host made of a document (from its top) or a video, marked with its kind; else an icon for its
 * kind with the file's extension.
 */
export function AssetThumb({ file, alt, width = 384, className }: { file: ThumbFile | null; alt: string; width?: ThumbWidth; className?: string }) {
  const { t } = useI18n();
  const thumb = useThumbnail(file?.sha256 ?? null, file?.mediaType ?? null, width);
  const ref = useRef<HTMLSpanElement>(null);
  const kind = kindOf(file?.mediaType);
  const fx = file?.focalPoint?.x ?? 0.5;
  const fy = file?.focalPoint?.y ?? (kind === "document" ? 0 : 0.5);
  useEffect(() => {
    ref.current?.style.setProperty("--fx", `${fx * 100}%`);
    ref.current?.style.setProperty("--fy", `${fy * 100}%`);
  }, [fx, fy]);
  return (
    <span ref={ref} className={`asset-thumb${className ? ` ${className}` : ""}`} data-kind={kind}>
      {thumb.data ? (
        <>
          <img src={thumb.data} alt={alt} />
          {file?.mediaType && kind !== "image" ? (
            <span className="asset-thumb-kind" aria-hidden="true">
              <Icon name={KIND_ICONS[kind] ?? "file"} />
            </span>
          ) : null}
        </>
      ) : (
        <span className="asset-thumb-empty" role={alt ? "img" : undefined} aria-label={alt || undefined}>
          {thumb.isFetching ? <span className="asset-thumb-loading" aria-hidden="true" /> : <Icon name={KIND_ICONS[kind] ?? "file"} />}
          {!thumb.isFetching ? <span className="asset-thumb-ext">{extensionOf(file?.name) ?? (file ? "" : t("editor.asset.noPreview"))}</span> : null}
        </span>
      )}
    </span>
  );
}

/** The kinds of files `types` take, in words, to stand in a sentence ("images and video"). */
export function kindsText(model: FormModel, types: readonly string[], i18n: Pick<I18n, "t" | "list">): string {
  return i18n.list(kindsTaken(model, types).map((kind) => i18n.t(`assets.kinds.${kind}`)));
}

/** Why an upload into one of `types` failed: a file of the wrong kind in the page's words, naming the kinds that fit. */
export function describeUpload(error: unknown, model: FormModel, types: readonly string[], i18n: Pick<I18n, "t" | "list" | "lang">): ProblemView {
  const view = describeProblem(error, i18n);
  if (!isAroniaError(error) || !error.fieldErrors.some((e) => e.code === "badUpload")) return view;
  const kinds = kindsText(model, types, i18n);
  return { ...view, ...(kinds ? { message: i18n.t("reason.badUpload.kinds", { kinds }) } : {}), hint: i18n.t("reason.badUpload.hint") };
}

export type CreatedEntry = AuthoringResult<"entries.create">;

/**
 * Makes the asset entry for an uploaded file (entries.create) where the tab's edits go: of the type, in the site and the
 * locale `uploadTarget` chose, its blob field naming the file.
 */
export async function createAssetEntry(
  api: AuthoringClient,
  model: FormModel,
  blob: UploadResult["blob"],
  options: { target: Pick<UploadTarget, "type" | "site" | "locale">; changeset: string | null },
): Promise<CreatedEntry> {
  const { type, site, locale } = options.target;
  return api.call("entries.create", {
    type,
    ...(site ? { site } : {}),
    locale,
    ...(options.changeset ? { changeset: options.changeset } : { target: "shared" }),
    fields: { [blobFieldOf(model.types.get(type))]: { sha256: blob.sha256, name: blob.name } },
  });
}
