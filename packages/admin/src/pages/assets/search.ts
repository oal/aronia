// The media library's address (`/admin/assets?media=image&status=draft&q=lake&view=list`): its filters, search and
// view, so a filtered library can be linked to and survives a reload. Read here, outside the library's own chunk.
import type { AuthoringInput } from "@aronia-cms/client/authoring";
import { MEDIA_KINDS, mediaPattern, type MediaKind } from "../../model/assets.js";

export const ASSET_STATUSES = ["draft", "published", "changed"] as const;
export type AssetStatus = (typeof ASSET_STATUSES)[number];

export interface AssetSearch {
  view?: "list" | undefined;
  type?: string | undefined;
  media?: MediaKind | undefined;
  status?: AssetStatus | undefined;
  mine?: boolean | undefined;
  deleted?: boolean | undefined;
  q?: string | undefined;
}

const truthy = (value: unknown) => value === true || value === "1" || value === 1 || value === "true";

export function readAssetSearch(search: Record<string, unknown>): AssetSearch {
  const out: AssetSearch = {};
  if (search["view"] === "list") out.view = "list";
  const type = search["type"];
  if (typeof type === "string" && /^[A-Za-z][A-Za-z0-9_]{0,63}$/.test(type)) out.type = type;
  const media = search["media"];
  if (typeof media === "string" && (MEDIA_KINDS as readonly string[]).includes(media)) out.media = media as MediaKind;
  const status = search["status"];
  if (typeof status === "string" && (ASSET_STATUSES as readonly string[]).includes(status)) out.status = status as AssetStatus;
  if (truthy(search["mine"])) out.mine = true;
  if (truthy(search["deleted"])) out.deleted = true;
  const q = search["q"];
  if (typeof q === "string" && q.trim().length > 0) out.q = q.slice(0, 200);
  return out;
}

/** entries.find's input for the library: the asset types (or one), in the tab's layer, newest edit first. */
export function assetFindInput(types: readonly string[], changeset: string | null, search: AssetSearch): AuthoringInput<"entries.find"> {
  return {
    type: search.type && types.includes(search.type) ? [search.type] : [...types],
    sort: "-updatedAt",
    ...(search.media ? { mediaType: mediaPattern(search.media) } : {}),
    ...(search.deleted ? { deleted: true } : search.status ? { status: search.status } : {}),
    ...(search.mine ? { editedBy: "me" } : {}),
    ...(search.q ? { q: search.q.trim() } : {}),
    ...(changeset ? { changeset } : {}),
  };
}
