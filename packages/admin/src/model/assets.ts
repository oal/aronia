// What the admin needs to know about assets (docs/spec/13-admin.md#assets): the manifest's asset types, which one a file
// goes into by its media type (the kind the core sniffed: image, video, audio, else a file), the media filters, and how a
// size reads. No rules: the core decides what a type takes and refuses what doesn't fit.
import type { FormModel, TypeDef } from "./form.js";

/** The library's media filter: what the file is, by its media type's top-level type. */
export const MEDIA_KINDS = ["image", "video", "audio", "document"] as const;
export type MediaKind = (typeof MEDIA_KINDS)[number];

/** entries.find's `mediaType` for a media filter (documents are `application/*`: PDFs, office files, archives). */
export function mediaPattern(kind: MediaKind): string {
  return kind === "document" ? "application/*" : `${kind}/*`;
}

/** What a file is, from its media type. */
export function kindOf(mediaType: string | null | undefined): MediaKind {
  const top = mediaType?.split("/")[0] ?? "";
  return top === "image" || top === "video" || top === "audio" ? top : "document";
}

/** The model's asset types, in the manifest's order. */
export function assetTypes(model: FormModel): TypeDef[] {
  return [...model.types.values()].filter((type) => type.assetKind !== null);
}

/** What asset types take: pictures, video, audio, or any file (a type of kind `file`). */
export const ASSET_KINDS = ["image", "video", "audio", "file"] as const;
export type AssetKind = (typeof ASSET_KINDS)[number];

/** The kinds `types` (type keys) take, each once, in ASSET_KINDS' order. */
export function kindsTaken(model: FormModel, types: readonly string[]): AssetKind[] {
  const kinds = new Set(types.map((key) => model.types.get(key)?.assetKind));
  return ASSET_KINDS.filter((kind) => kinds.has(kind));
}

/** The media filters that can find something among `types`: every one where a type takes any file. */
export function mediaKindsOf(model: FormModel, types: readonly string[]): readonly MediaKind[] {
  const kinds = kindsTaken(model, types);
  return kinds.includes("file") ? MEDIA_KINDS : MEDIA_KINDS.filter((kind) => (kinds as readonly string[]).includes(kind));
}

/** A file input's `accept` for `types`; nothing where any file goes. */
export function acceptOf(model: FormModel, types: readonly string[]): { accept?: string } {
  const kinds = kindsTaken(model, types);
  return kinds.length === 0 || kinds.includes("file") ? {} : { accept: kinds.map((kind) => `${kind}/*`).join(",") };
}

/**
 * The asset type a new file goes into, among `candidates` (type keys): the one whose kind matches the file's media
 * type, else a `file` type, else the first. Undefined when there is none.
 */
export function typeForFile(model: FormModel, candidates: readonly string[], mediaType: string): string | undefined {
  const kind = mediaType.split("/")[0] ?? "";
  const kindOfType = (key: string) => model.types.get(key)?.assetKind ?? null;
  return candidates.find((key) => kindOfType(key) === kind) ?? candidates.find((key) => kindOfType(key) === "file") ?? candidates[0];
}

/** The `blob` field of an asset type (the file); `blob` by convention. */
export function blobFieldOf(type: TypeDef | undefined): string {
  return type?.fields.find((field) => field.kind === "blob")?.key ?? "blob";
}

/** A file size in bytes as people read it (B, KB, MB, GB), with the UI language's numbers. */
export function sizeText(bytes: number, number: (n: number) => string): string {
  if (bytes < 1024) return `${number(bytes)} B`;
  if (bytes < 1024 * 1024) return `${number(Math.round(bytes / 102.4) / 10)} KB`;
  if (bytes < 1024 * 1024 * 1024) return `${number(Math.round(bytes / (1024 * 102.4)) / 10)} MB`;
  return `${number(Math.round(bytes / (1024 * 1024 * 102.4)) / 10)} GB`;
}

/** A file name's extension in capitals (`PDF`), or null. */
export function extensionOf(name: string | null | undefined): string | null {
  const dot = name?.lastIndexOf(".") ?? -1;
  return name && dot > 0 && dot < name.length - 1 ? name.slice(dot + 1).toUpperCase() : null;
}

const FORMATS: { readonly [mediaType: string]: string } = {
  "image/jpeg": "JPEG",
  "image/svg+xml": "SVG",
  "image/x-icon": "ICO",
  "image/vnd.microsoft.icon": "ICO",
  "audio/mpeg": "MP3",
  "audio/mp4": "M4A",
  "video/quicktime": "MOV",
  "text/plain": "TXT",
  "application/msword": "Word",
  "application/vnd.openxmlformats-officedocument.wordprocessingml.document": "Word",
  "application/vnd.ms-excel": "Excel",
  "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet": "Excel",
  "application/vnd.ms-powerpoint": "PowerPoint",
  "application/vnd.openxmlformats-officedocument.presentationml.presentation": "PowerPoint",
};

/** A file's format as people name it (JPEG, PDF, Word): by its media type, else by its name; null when neither says. */
export function fileFormat(mediaType: string | null | undefined, name?: string | null): string | null {
  const known = mediaType ? FORMATS[mediaType] : undefined;
  if (known) return known;
  const [top, sub] = mediaType?.split("/") ?? [];
  // `image/png` says it itself; `application/octet-stream` and the vendors' own names don't.
  if (sub && /^[a-z0-9]{2,5}$/.test(sub) && top !== "text") return sub.toUpperCase();
  return extensionOf(name) ?? (sub && /^[a-z0-9]{2,5}$/.test(sub) ? sub.toUpperCase() : null);
}

/** A focal point within the image, each coordinate from 0 (left, top) to 1 (right, bottom). */
export interface FocalPoint {
  x: number;
  y: number;
}

/** Clamps a focal point into the image and rounds it to a thousandth (what the form writes). */
export function clampFocal(point: FocalPoint): FocalPoint {
  const one = (v: number) => Math.round(Math.min(1, Math.max(0, v)) * 1000) / 1000;
  return { x: one(point.x), y: one(point.y) };
}
