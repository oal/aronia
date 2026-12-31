// A changeset's entries as its review lists them, with the ticks this person keeps in this browser: Reviewed, or Checked for a
// published one. A published one's come from changesets.compare. An open one's come from its diff, which also has the hash an
// approval is sent with: what is listed, what is ticked, what the Approve dialog names and what is approved are one reading,
// and changesets.get, read at another moment, can't disagree with it. Holds no rule.
import { useMemo } from "react";
import type { ChangesetRecord } from "../../app.js";
import { useSessionInfo } from "../../app.js";
import type { Tone } from "../../components/ui.js";
import { useI18n, type I18n } from "../../i18n/i18n.js";
import { typeLabel, type FormModel, type TypeDef } from "../../model/form.js";
import type { EntryDiff, LoadedDiff } from "../changeset/decision.js";
import { isTakenDown, publishedFingerprint, type ComparedEntry } from "../compare/published.js";
import { entryFingerprint, isReviewed, useReviewed } from "../compare/reviewed.js";

export type HeldEntry = ChangesetRecord["entries"][number];

/** An entry under review, from either source. */
export interface ReviewRow {
  id: string;
  type: string;
  title: string | null;
  created: boolean;
  /** The changeset takes (or took) its page down: there is none after. */
  down: boolean;
  /** What the changeset does to it, as the diff says; null for a published changeset's, and until its page of the diff is read. */
  diff: EntryDiff | null;
  /** As changesets.get has it, for what can be done with the entry; null for a published changeset's, and for one it doesn't list yet. */
  held: HeldEntry | null;
  /** As changesets.compare has it: a published changeset's. */
  compared: ComparedEntry | null;
  /** This person doesn't read its site: the core says it is changed, not what or its title. Never ticked. */
  unreadable: boolean;
  /** Its title, or that it has none, or that they can't see it. */
  name: string;
  /** Its type's label. */
  typeName: string;
  /** Only what stands out: new, taken down, moved, read by others, given another end time, changed again since. */
  badges: readonly { tone: Tone; label: string }[];
  /** What it is in the changeset now: its tick holds only while this stays the same. Null: it can't be ticked yet. */
  fingerprint: string | null;
}

function badgesOf(row: { created: boolean; down: boolean; moved: boolean; visibility: boolean; until: boolean; again: boolean }, t: I18n["t"]): ReviewRow["badges"] {
  const badges: { tone: Tone; label: string }[] = [];
  if (row.created) badges.push({ tone: "success", label: t("review.newEntry") });
  if (row.down) badges.push({ tone: "danger", label: t("compare.takenDown") });
  if (row.moved) badges.push({ tone: "neutral", label: t("compare.badge.moved") });
  if (row.visibility) badges.push({ tone: "neutral", label: t("change.visibility") });
  if (row.until) badges.push({ tone: "neutral", label: t("change.publishUntil") });
  if (row.again) badges.push({ tone: "warning", label: t("compare.badge.again") });
  return badges;
}

/** What a reader goes to first: the pages, then other entries, then the pictures and files they use. */
function rankOf(type: TypeDef | undefined): number {
  if (type === undefined) return 1;
  return type.kind === "page" || type.hasRoute ? 0 : type.assetKind !== null ? 2 : 1;
}

/** An entry of a changeset as its lists name it: by its title, or as one the person can't see. */
export function entryName(entry: { title: string | null; type: string; unreadable?: boolean }, model: FormModel, t: I18n["t"]): string {
  return entry.unreadable ? unreadableName(model.types.get(entry.type), t) : (entry.title ?? t("entry.untitled"));
}

/** What an entry this person can't read is called. */
export function unreadableName(type: TypeDef | undefined, t: I18n["t"]): string {
  return t(rankOf(type) === 0 ? "review.unreadable.page" : "review.unreadable.other");
}

/** The entries, pages first and what the person can't read last, and otherwise in the changeset's order (a published one's in entry id order). */
export function useReviewRows(changeset: ChangesetRecord, published: readonly ComparedEntry[] | null, diff: LoadedDiff | undefined, model: FormModel): ReviewRow[] {
  const { t } = useI18n();
  return useMemo((): ReviewRow[] => {
    const placeOf = (row: ReviewRow) => (row.unreadable ? 3 : rankOf(model.types.get(row.type)));
    const inOrder = (rows: ReviewRow[]) => rows.sort((a, b) => placeOf(a) - placeOf(b));
    const named = ({ title, type, unreadable = false }: { title: string | null; type: string; unreadable?: boolean }) => ({ title, unreadable, name: entryName({ title, type, unreadable }, model, t), type, typeName: typeLabel(model, type) });
    if (published !== null) {
      return inOrder(published.map((e) => {
        const created = e.kind === "created";
        const down = isTakenDown(e);
        return { id: e.entry, ...named(e), created, down, diff: null, held: null, compared: e, badges: badgesOf({ created, down, moved: e.kind === "moved", visibility: false, until: false, again: !!e.changedAgain }, t), fingerprint: e.unreadable ? null : publishedFingerprint(e) };
      }));
    }
    const has = (changes: readonly { kind: string }[], ...kinds: string[]) => changes.some((c) => kinds.includes(c.kind));
    const badges = (created: boolean, changes: readonly { kind: string }[]) =>
      badgesOf({ created, down: has(changes, "delete", "unpublish"), moved: has(changes, "move"), visibility: has(changes, "visibility"), until: has(changes, "publishUntil"), again: false }, t);
    const held = new Map(changeset.entries.map((e) => [e.id, e]));
    const read = (diff?.entries ?? []).map(
      (e): ReviewRow => ({ id: e.entry, ...named(e), created: e.created, down: has(e.changes, "delete", "unpublish"), diff: e, held: held.get(e.entry) ?? null, compared: null, badges: badges(e.created, e.changes), fingerprint: e.unreadable ? null : entryFingerprint(e) }),
    );
    if (diff?.complete) return inOrder(read);
    // Until every page of the diff is read, the entries still to come are named from changesets.get. They can't be ticked yet.
    const listed = new Set(read.map((r) => r.id));
    return inOrder([
      ...read,
      ...changeset.entries
        .filter((e) => !listed.has(e.id))
        .map((e): ReviewRow => ({ id: e.id, ...named(e), created: e.created, down: has(e.changes, "delete", "unpublish"), diff: null, held: e, compared: null, badges: badges(e.created, e.changes), fingerprint: null })),
    ]);
  }, [changeset.entries, published, diff, model, t]);
}

/** What this person has ticked of the entries as they are now, and a way to tick one. */
export function useTicks(changeset: string, rows: readonly ReviewRow[]) {
  const user = useSessionInfo()?.user.id ?? null;
  const { ticks, set } = useReviewed(user, changeset);
  const ticked = useMemo(() => new Set(rows.filter((r) => r.fingerprint !== null && isReviewed(ticks, r.id, r.fingerprint)).map((r) => r.id)), [rows, ticks]);
  const tick = (row: ReviewRow, value: boolean) => {
    if (row.fingerprint !== null) set(row.id, row.fingerprint, value);
  };
  return { ticked, tick };
}
