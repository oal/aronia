// An entry's changes in a changeset (docs/spec/13-admin.md#changesets): its structural changes, a visibility change, an end-time
// change, and its field changes per variant, as its review shows them on the stage and in the panel. Holds no rule: what changed is changesets.diff's.
import { DiffChanges, DiffReads, FieldChanges, type Titles } from "../../components/FieldDiff.js";
import { Notice } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { changeKey, groupChanges } from "../../model/diff.js";
import type { FormModel } from "../../model/form.js";
import { namesLabel, whoLabel } from "../../model/visibility.js";
import type { EntryDiff } from "./decision.js";

/** A variant's heading in an entry's changes, a level below whatever names the entry. */
function PartHead({ level, children }: { level: 3 | 4; children: string }) {
  return level === 3 ? <h3 className="part-head">{children}</h3> : <h4 className="part-head">{children}</h4>;
}

/**
 * An entry's changes in a changeset: its structural changes (unless the caller shows them in its own heading, `structural`
 * false), a visibility change, an end-time change, and its field changes per variant, each under a heading at `level` (a level below whatever
 * names the entry: the text's heading on the stage, or the entry's title in the panel).
 */
export function EntryChanges({
  entry,
  changeset,
  model,
  titles,
  level = 3,
  structural = true,
  currentChange = null,
  since,
}: {
  entry: EntryDiff;
  /** The changeset the values are read in; null for the shared drafts. */
  changeset: string | null;
  model: FormModel;
  titles: Titles;
  level?: 3 | 4;
  structural?: boolean;
  /** The change the review is on (its DOM node carries `data-change-current`). */
  currentChange?: string | null;
  /** The changes new since an earlier review, which are marked. */
  since?: ReadonlySet<string>;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  // Only the variants it changes: a part with no field changes and no conflict says nothing.
  const parts = entry.parts.map((part, index) => ({ part, index })).filter(({ part }) => part.changes.length > 0 || part.conflicts.length > 0);
  const kinds = structuralChanges(entry);
  return (
    <div className="entry-changes">
      {structural && kinds.length > 0 ? (
        <ul className="structural">
          {kinds.map((c, i) => {
            const key = changeKey(c.kind);
            const changeKeyName = `s${i}`;
            return (
              <li key={i} data-change-key={changeKeyName} data-change-current={currentChange === changeKeyName ? "true" : undefined}>
                <span className={`badge badge-${c.kind}`}>{key ? t(key) : c.kind}</span>
                {c.locale ? <span className="muted"> ({i18n.languageName(c.locale)})</span> : null}
              </li>
            );
          })}
        </ul>
      ) : null}
      {entry.visibility ? (
        <div data-change-key="vis" data-change-current={currentChange === "vis" ? "true" : undefined}>
          <VisibilityChange change={entry.visibility} model={model} />
        </div>
      ) : null}
      {entry.publishUntil ? (
        <div data-change-key="until" data-change-current={currentChange === "until" ? "true" : undefined}>
          <PublishUntilChange change={entry.publishUntil} />
        </div>
      ) : null}
      {parts.length === 0 && kinds.length === 0 && !entry.visibility && !entry.publishUntil ? <p className="muted">{t("review.noFieldChanges")}</p> : null}
      {parts.map(({ part, index }) => (
        <div className="part" key={part.locale ?? index}>
          <PartHead level={level}>{part.locale ? t("review.part.locale", { locale: i18n.languageName(part.locale) }) : t("review.part.invariant")}</PartHead>
          {part.conflicts.length > 0 ? (
            <Notice tone="warning" role="alert">
              <p>{t("review.conflicts", { count: part.conflicts.length })}</p>
            </Notice>
          ) : null}
          <DiffChanges.Provider value={{ part: index, current: currentChange, created: entry.created, ...(since ? { since } : {}) }}>
            <DiffReads.Provider value={{ changeset, locale: part.locale ?? null }}>
              {groupChanges(part.changes).map((group) => (
                <FieldChanges key={group.field} group={group} type={entry.type} model={model} titles={titles} />
              ))}
            </DiffReads.Provider>
          </DiffChanges.Provider>
        </div>
      ))}
    </div>
  );
}

/**
 * The structural changes worth a badge of their own: a new entry's "Created" says what its New entry badge says already,
 * a visibility change is a row of its own, with what it does to the pages it covers, and so is an end-time change, with its times.
 */
export function structuralChanges(entry: Pick<EntryDiff, "created" | "changes" | "visibility" | "publishUntil">): EntryDiff["changes"] {
  return entry.changes.filter((c) => !(entry.created && c.kind === "create") && !(entry.visibility && c.kind === "visibility") && !(entry.publishUntil && c.kind === "publishUntil"));
}

/**
 * What a changeset does to who reads an entry's pages, against what readers have now: its visibility change from what to
 * what, or a move under a parent that reads differently (the entry's own visibility stays), and how many pages it opens
 * up (highlighted) or closes.
 */
function VisibilityChange({ change, model }: { change: NonNullable<EntryDiff["visibility"]>; model: FormModel }) {
  const i18n = useI18n();
  const { t } = i18n;
  const who = whoLabel(change.pages[0]?.after ?? [], model, i18n);
  const byMove = change.before.length === change.after.length && change.before.every((name, i) => name === change.after[i]);
  return (
    <div className={`review-visibility${change.widens ? " review-visibility-widens" : ""}`} data-testid="review-visibility" data-widens={change.widens ? "" : undefined}>
      <p>
        <span className="badge badge-visibility">{t("change.visibility")}</span>{" "}
        {byMove
          ? t("visibility.review.byMove")
          : t("visibility.review.change", { before: namesLabel(change.before, model, i18n), after: namesLabel(change.after, model, i18n) })}
      </p>
      {change.count > 0 ? (
        change.widens ? (
          <Notice tone="warning">
            <p>
              {t("visibility.review.widens", { count: change.count, who })}
            </p>
          </Notice>
        ) : (
          <p className="muted">{t("visibility.review.narrows", { count: change.count, who })}</p>
        )
      ) : null}
    </div>
  );
}


/** When a changeset takes the entry, or a language of it, off the site, against when that happens now. */
function PublishUntilChange({ change }: { change: NonNullable<EntryDiff["publishUntil"]> }) {
  const i18n = useI18n();
  const { t } = i18n;
  const at = (time: string | null) => (time === null ? t("publishUntil.none") : i18n.dateTime(time));
  return (
    <div className="review-visibility" data-testid="review-publish-until">
      {change.parts.map((part) => (
        <p key={part.locale ?? ""}>
          <span className="badge badge-publishUntil">{t("change.publishUntil")}</span>
          {part.locale ? <span className="muted"> ({i18n.languageName(part.locale)})</span> : null} {t("publishUntil.change", { before: at(part.before), after: at(part.after) })}
        </p>
      ))}
    </div>
  );
}
