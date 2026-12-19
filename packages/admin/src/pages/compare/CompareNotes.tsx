// What the compare route says about the selected entry of a published changeset (M24-B2, docs/spec/13-admin.md#comparing-on-the-pages-m24),
// above the frames: that it was published again since (by whom, when; After still shows what this changeset published), that the
// version it replaced isn't in this database (Before shows it as published now), and that it moved (both sides at today's address,
// naming the old one). Each from changesets.compare; holds no rule.
import { Notice } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { actorName } from "../../model/review.js";
import type { ComparedEntry } from "./published.js";

export interface CompareNotesProps {
  entry: Pick<ComparedEntry, "changedAgain" | "beforeMissing">;
  /** The address the changeset moved the page from, and the one it has today; null when it didn't move it. */
  moved: { from: string; to: string } | null;
}

export function CompareNotes({ entry, moved }: CompareNotesProps) {
  const i18n = useI18n();
  const { t } = i18n;
  const again = entry.changedAgain ?? null;
  if (again === null && !entry.beforeMissing && moved === null) return null;
  return (
    <div className="compare-notes" data-testid="compare-notes">
      {again ? (
        <Notice tone="warning" testId="compare-note-again">
          <p>{t("compare.note.again", { who: actorName(again.by, i18n), when: i18n.dateTime(again.at) })}</p>
        </Notice>
      ) : null}
      {entry.beforeMissing ? (
        <Notice tone="info" testId="compare-note-missing">
          <p>{t("compare.note.missing")}</p>
        </Notice>
      ) : null}
      {moved ? (
        <Notice tone="info" testId="compare-note-moved">
          <p>{t("compare.note.moved", { from: moved.from, to: moved.to })}</p>
        </Notice>
      ) : null}
    </div>
  );
}
