// Where a never published entry is (docs/spec/13-admin.md#where-edits-go). Another layer than the one that has it answers with
// an empty stand-in, or, for one made in a changeset, says that there is no such entry. Neither is a draft to write in, so
// this is asked as an entry opens, whenever its form reads it again, and before the form writes.
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringClient, AuthoringResult } from "@aronia-cms/client/authoring";
import { sameId } from "./review.js";

type DraftItem = AuthoringResult<"drafts.list">["items"][number];

/** The shared draft (null), or a changeset's id. */
export type Layer = string | null;

/** Whether what was read may be such a stand-in: the entry was never published. */
export function neverPublished({ sys }: Pick<AuthoringResult<"entries.get">, "sys">): boolean {
  return sys.version === null && sys.publishedAt === null && sys.firstPublishedAt === null;
}

/**
 * The layer that has a never published entry in this language, by its drafts: `here` where that has something of it or
 * nothing has. Else a changeset, one that was sent first, and then the shared draft. (A shared draft that changes
 * nothing is what is left as the entry moves into a changeset.)
 */
export function layerWith(drafts: readonly DraftItem[], locale: string | null, here: Layer): Layer {
  const holding = (items: readonly DraftItem[]) => items.filter((d) => d.changeset !== null || d.changedFields.length > 0).map((d) => d.changeset);
  const own = holding(drafts.filter((d) => d.locale === locale));
  const found = own.length > 0 ? own : holding(drafts);
  if (found.length === 0 || found.some((c) => sameId(c?.id ?? null, here))) return here;
  const changesets = found.filter((c) => c !== null);
  return (changesets.find((c) => c.state !== "open") ?? changesets[0])?.id ?? null;
}

/** Whether an entry isn't there in the layer it was asked for in. */
export function noEntry(error: unknown): boolean {
  return isAroniaError(error, "not_found") && error.reason === "entry";
}

/**
 * Which layer has the entry that was read in `at.changeset` (`read` null: it isn't there). Fails where that can't be asked
 * now; where the host doesn't say, it is taken to be where it was read.
 */
export async function whereIs(api: AuthoringClient, at: { entry: string; locale: string | null; changeset: Layer }, read: Pick<AuthoringResult<"entries.get">, "sys"> | null): Promise<Layer> {
  if (read !== null && !neverPublished(read)) return at.changeset;
  try {
    // One made in a changeset has no drafts anywhere else, and its events say where it was made.
    if (read === null) return (await api.call("entries.events", { entry: at.entry, limit: 25 })).items.find((e) => (e.changeset ?? null) !== null)?.changeset ?? at.changeset;
    return layerWith((await api.call("drafts.list", { entry: at.entry })).items, at.locale, at.changeset);
  } catch (error) {
    if (isTransient(error)) throw error;
    return at.changeset;
  }
}

/** Failures worth trying again as they are (the connection, the host being unavailable or failing). */
export function isTransient(error: unknown): boolean {
  if (!isAroniaError(error)) return true;
  return error.status === 0 || error.code === "unavailable" || error.code === "internal" || error.code === "rate_limited";
}
