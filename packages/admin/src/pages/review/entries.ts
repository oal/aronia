// A changeset's entries as its review lists them, from changesets.get (an open one) or changesets.compare (a published one),
// with the ticks this person keeps in this browser: Reviewed, or Checked for a published one. Holds no rule.
import { useMemo } from "react";
import type { ChangesetRecord } from "../../app.js";
import { useSessionInfo } from "../../app.js";
import type { Tone } from "../../components/ui.js";
import { useI18n, type I18n } from "../../i18n/i18n.js";
import { typeLabel, type FormModel } from "../../model/form.js";
import type { LoadedDiff } from "../changeset/decision.js";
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
  /** As changesets.get has it; null for a published changeset's, and for one only the diff lists yet. */
  held: HeldEntry | null;
  /** As changesets.compare has it: a published changeset's. */
  compared: ComparedEntry | null;
  /** Its title, or that it has none. */
  name: string;
  /** Its type's label. */
  typeName: string;
  /** Only what stands out: new, taken down, moved, read by others, changed again since. */
  badges: readonly { tone: Tone; label: string }[];
  /** What it is in the changeset now: its tick holds only while this stays the same. Null: it can't be ticked yet. */
  fingerprint: string | null;
}

function badgesOf(row: { created: boolean; down: boolean; moved: boolean; visibility: boolean; again: boolean }, t: I18n["t"]): ReviewRow["badges"] {
  const badges: { tone: Tone; label: string }[] = [];
  if (row.created) badges.push({ tone: "success", label: t("review.newEntry") });
  if (row.down) badges.push({ tone: "danger", label: t("compare.takenDown") });
  if (row.moved) badges.push({ tone: "neutral", label: t("compare.badge.moved") });
  if (row.visibility) badges.push({ tone: "neutral", label: t("change.visibility") });
  if (row.again) badges.push({ tone: "warning", label: t("compare.badge.again") });
  return badges;
}

/** The entries, in the changeset's order (a published one's in entry id order). */
export function useReviewRows(changeset: ChangesetRecord, published: readonly ComparedEntry[] | null, diff: LoadedDiff | undefined, model: FormModel): ReviewRow[] {
  const { t } = useI18n();
  return useMemo((): ReviewRow[] => {
    const named = (title: string | null, type: string) => ({ title, name: title ?? t("entry.untitled"), type, typeName: typeLabel(model, type) });
    if (published !== null) {
      return published.map((e) => {
        const created = e.kind === "created";
        const down = isTakenDown(e);
        return { id: e.entry, ...named(e.title, e.type), created, down, held: null, compared: e, badges: badgesOf({ created, down, moved: e.kind === "moved", visibility: false, again: !!e.changedAgain }, t), fingerprint: publishedFingerprint(e) };
      });
    }
    const has = (changes: readonly { kind: string }[], ...kinds: string[]) => changes.some((c) => kinds.includes(c.kind));
    const badges = (created: boolean, changes: readonly { kind: string }[]) =>
      badgesOf({ created, down: has(changes, "delete", "unpublish"), moved: has(changes, "move"), visibility: has(changes, "visibility"), again: false }, t);
    const listed = new Set(changeset.entries.map((e) => e.id));
    return [
      ...changeset.entries.map((e): ReviewRow => ({ id: e.id, ...named(e.title, e.type), created: e.created, down: has(e.changes, "delete", "unpublish"), held: e, compared: null, badges: badges(e.created, e.changes), fingerprint: entryFingerprint(e) })),
      // The two reads are a moment apart: an entry only the diff has yet is shown from it alone.
      ...(diff?.entries ?? [])
        .filter((e) => !listed.has(e.entry))
        .map((e): ReviewRow => ({ id: e.entry, ...named(e.title, e.type), created: e.created, down: has(e.changes, "delete", "unpublish"), held: null, compared: null, badges: badges(e.created, e.changes), fingerprint: null })),
    ];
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
