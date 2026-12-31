// What the panel's Today tab says about the changesets it read (docs/spec/13-admin.md#today): where each one goes, so that
// none is listed twice, and how several lists read a page at a time become one, newest first. It holds no rule: what a
// person may review is the core's answer (`awaitingMyReview`).
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import type { Approvers } from "../components/Approvers.js";
import type { ActorLike } from "./review.js";

export type Changeset = AuthoringResult<"changesets.list">["items"][number];
export type Entry = AuthoringResult<"entries.find">["items"][number];

/** What only changesets.get says of a changeset: who asked for its review, and who sent it back with which comment. */
export interface Detail {
  requested: { by: ActorLike; at: string } | null;
  returned: { by: ActorLike; at: string; comment: string | null } | null;
  /** The entry its work goes on in. */
  first: { id: string; locale: string | null } | null;
  entries: number;
  /** Who can approve it, where the core says. */
  approvers: Approvers | null;
}

/** `undefined` while it is being read, "unknown" when it couldn't be. */
export type DetailOf = (id: string) => Detail | "unknown" | undefined;

export type EditorRow = { item: Changeset; as: "asked" | "approved"; detail: Detail | null };

export interface Sorted {
  /** Reviews this person can give, other people's and agents' requests. */
  waiting: Changeset[];
  /** This person's work that an editor sent back, with what they said. */
  returned: { item: Changeset; detail: Detail & { returned: NonNullable<Detail["returned"]> } }[];
  /** What this person's work waits for. */
  withEditor: EditorRow[];
  /** This person's own open changesets, nobody asked to look yet. */
  writing: Changeset[];
  /** Some changesets can't be placed until more is read about them. */
  deciding: boolean;
  /** Every changeset placed above, or about to be. */
  placed: ReadonlySet<string>;
}

/** Whether the person asked for the review themselves. What an agent asked for them is theirs to look at. */
export function askedBy(detail: Detail, isMe: (actor: ActorLike) => boolean): boolean {
  return detail.requested !== null && isMe(detail.requested.by);
}

/**
 * The language an entry's row opens and speaks of: the one it is summarised in where that has something unpublished, else
 * the first that does (entries.find finds an edit in any of them).
 */
export function editedIn(entry: Entry): { locale: string | null; status: Entry["status"] } {
  if (entry.status !== "published") return { locale: entry.locale, status: entry.status };
  return entry.statuses?.find((s) => s.status !== "published") ?? { locale: entry.locale, status: entry.status };
}

/**
 * Whether the person's unpublished entry is something they write. A file that was only uploaded isn't: it goes live with what
 * uses it, or was replaced. One somebody began to describe is, and so is one on the site with edits.
 */
export function isWriting(entry: Entry): boolean {
  return !entry.asset || entry.asset.described || entry.status !== "unpublished";
}

/** Whether changesets.get has to be asked before the changeset can be placed. */
export function needsDetail(item: Changeset): boolean {
  return item.state === "in_review" || (item.state === "open" && Boolean(item.reviewRequestedAt));
}

export function sortChangesets(reviews: readonly Changeset[], mine: readonly Changeset[], detailOf: DetailOf, isMe: (actor: ActorLike) => boolean): Sorted {
  const sorted: Sorted = { waiting: [], returned: [], withEditor: [], writing: [], deciding: false, placed: new Set() };
  const placed = new Set<string>();
  const known = (item: Changeset) => {
    const detail = detailOf(item.id);
    if (detail === undefined) sorted.deciding = true;
    return detail;
  };
  for (const item of reviews) {
    if (placed.has(item.id)) continue;
    placed.add(item.id);
    const detail = known(item);
    if (detail === undefined) continue;
    if (detail !== "unknown" && askedBy(detail, isMe)) sorted.withEditor.push({ item, as: "asked", detail });
    else sorted.waiting.push(item);
  }
  for (const item of mine) {
    if (placed.has(item.id)) continue;
    if (item.state === "approved") {
      placed.add(item.id);
      sorted.withEditor.push({ item, as: "approved", detail: null });
      continue;
    }
    if (item.state !== "open" && item.state !== "in_review") continue;
    const detail = needsDetail(item) ? known(item) : "unknown";
    if (detail === undefined) {
      placed.add(item.id);
      continue;
    }
    if (item.state === "in_review") sorted.withEditor.push({ item, as: "asked", detail: detail === "unknown" ? null : detail });
    // Sent back, and not asked about again since.
    else if (detail !== "unknown" && detail.returned) sorted.returned.push({ item, detail: { ...detail, returned: detail.returned } });
    // An agent's changeset is in progress, not something the person was writing.
    else if (item.kind === "agent") continue;
    else sorted.writing.push(item);
    placed.add(item.id);
  }
  sorted.withEditor.sort((a, b) => b.item.updatedAt.localeCompare(a.item.updatedAt));
  sorted.returned.sort((a, b) => b.detail.returned.at.localeCompare(a.detail.returned.at));
  sorted.placed = placed;
  return sorted;
}

/** One list as far as it is read: what it keeps, newest first, the time it is read down to, and whether it goes on. */
export interface Stream<T> {
  items: readonly T[];
  /** The time of the last item read, kept or not (null: nothing read). */
  downTo: string | null;
  more: boolean;
}

/**
 * Several lists as one, newest first, down to where every list that goes on has been read: what is older could still have
 * something newer above it. `behind` names the lists that hold the rest back.
 */
export function mergeNewest<T>(streams: readonly Stream<T>[], timeOf: (item: T) => string, keyOf: (item: T) => string): { items: T[]; behind: number[] } {
  const horizon = streams.reduce<string | null>((latest, s) => (s.more && s.downTo !== null && (latest === null || s.downTo > latest) ? s.downTo : latest), null);
  const seen = new Set<string>();
  const items = streams
    .flatMap((s) => s.items)
    .filter((item) => (horizon === null || timeOf(item) >= horizon) && !seen.has(keyOf(item)) && seen.add(keyOf(item)))
    .sort((a, b) => timeOf(b).localeCompare(timeOf(a)));
  return { items, behind: streams.flatMap((s, i) => (s.more && s.downTo === horizon ? [i] : [])) };
}
