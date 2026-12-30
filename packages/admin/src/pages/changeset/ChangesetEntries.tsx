// A changeset's entries on its page (docs/spec/13-admin.md#changesets), one card each with what publishing it changes: its
// title (to the editor in the changeset), type, whether it is new or changes structure, the fields it changes per locale in a
// line and its conflicts (linked to the editor, where they are resolved), Compare and its pictures of pages (M24), the
// Reviewed tick the compare route keeps in this browser, Remove, and its field changes in full (changesets.diff, as its pages
// arrive). Add an entry (a picker over the shared view, then changesets.addEntry from the shared draft, or a move, or from
// what is published) and Remove one (changesets.removeEntry, after a dry run). The core decides: when it refuses because
// pages created in the changeset sit under the entry (draftedChildren), the dialog names them and offers to remove one of
// them first.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Link } from "@tanstack/react-router";
import { memo, useEffect, useId, useMemo, useRef, useState } from "react";
import { Dialog, Heading, Label, Modal, ModalOverlay, Radio, RadioGroup, Text } from "react-aria-components";
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { useApp } from "../../app.js";
import { builtInLabel } from "../../components/fieldLabels.js";
import type { Titles } from "../../components/FieldDiff.js";
import { Icon } from "../../components/icons.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { refreshAfterChange } from "../../components/refresh.js";
import { Badge, Button, CheckboxField, EmptyState, EntryStatusBadge, Notice } from "../../components/ui.js";
import { useI18n, type I18n } from "../../i18n/i18n.js";
import { changeKey } from "../../model/diff.js";
import { fieldLabel, typeLabel, type FormModel } from "../../model/form.js";
import { entryFingerprint, isReviewed, type Ticks } from "../compare/reviewed.js";
import type { EntryDiff, LoadedDiff } from "./decision.js";
import { EntryChanges } from "./EntryChanges.js";
import { PagePictures, PicturesNote, type ShownOn } from "./PagePictures.js";
import { useFormModel } from "./PublishProblems.js";

type View = AuthoringResult<"changesets.get">;
type Held = View["entries"][number];
type Found = AuthoringResult<"entries.find">["items"][number];

/** A field key's label for a type (the key itself when the model doesn't know it). */
function labelOf(model: FormModel, type: string, key: string, builtIn: (key: string) => string | null): string {
  const def = model.types.get(type)?.fields.find((f) => f.key === key);
  return def ? fieldLabel(model, { type }, def, builtIn) : key;
}

/** The first locale with a conflict, else the first changed locale: where the editor opens. */
function openLocale(entry: Held): string | null {
  return entry.parts.find((p) => p.conflicts.length > 0 && p.locale !== null)?.locale ?? entry.parts.find((p) => p.locale !== null)?.locale ?? null;
}

/**
 * An entry's changes in one line: the fields it changes and the languages they are in ("Heading and Summary in
 * English"); the review below shows each change in full.
 */
function summaryOf(entry: Held, model: FormModel, builtIn: (key: string) => string | null, i18n: I18n): string {
  const changed = entry.parts.filter((p) => p.changedFields.length > 0);
  if (changed.length === 0) return i18n.t("csEntries.noFields");
  const fields = [...new Set(changed.flatMap((p) => p.changedFields))].map((f) => labelOf(model, entry.type, f, builtIn));
  const languages = changed.flatMap((p) => (p.locale ? [i18n.languageName(p.locale, true)] : []));
  const fieldText = fields.length <= 3 ? i18n.list(fields) : i18n.t("csEntries.fieldCount", { count: fields.length });
  return languages.length > 0 ? i18n.t("csEntries.summary", { fields: fieldText, languages: i18n.list(languages) }) : fieldText;
}

export interface ChangesetEntriesProps {
  /** The changeset as changesets.get reads it: its entries, in its order. */
  view: View;
  /** Its diff, as far as its pages have arrived (null before the first). */
  diff: LoadedDiff | null;
  model: FormModel;
  titles: Titles;
  /** Compare on pages and the pictures (the site previews and the person may make preview tokens). */
  compare: boolean;
  /** For entries without a page of their own: a published page that shows each (changesets.compare's `shownOn`). */
  shownOn?: ReadonlyMap<string, ShownOn>;
  ticks: Ticks;
  onTick: (entry: string, fingerprint: string, ticked: boolean) => void;
  canAdd: boolean;
  canRemove: boolean;
}

export const ChangesetEntries = memo(function ChangesetEntries({ view, diff, model, titles, compare, shownOn, ticks, onTick, canAdd, canRemove }: ChangesetEntriesProps) {
  const { t } = useI18n();
  const [adding, setAdding] = useState(false);
  const [removing, setRemoving] = useState<Held | null>(null);
  const diffOf = useMemo(() => new Map((diff?.entries ?? []).map((e) => [e.entry, e])), [diff]);
  // An entry the diff lists that changesets.get didn't yet (it was read a moment apart): shown too, from the diff alone.
  const unlisted = useMemo(() => {
    const listed = new Set(view.entries.map((e) => e.id));
    return (diff?.entries ?? []).filter((e) => !listed.has(e.entry));
  }, [view.entries, diff]);
  const count = view.entries.length + unlisted.length;
  return (
    <section className="changes changeset-entries" aria-labelledby="cs-entries" data-testid="changeset-entries">
      <div className="section-head-row">
        <h2 id="cs-entries" className="section-title">
          {t("csEntries.title")}
        </h2>
        {count > 0 ? (
          <p className="section-count" data-testid="diff-count">
            {t("review.count", { count })}
          </p>
        ) : null}
        {canAdd ? (
          <Button size="sm" icon="plus" onPress={() => setAdding(true)} data-testid="add-entry">
            {t("csEntries.add")}
          </Button>
        ) : null}
      </div>
      <PicturesNote />
      {diff !== null && !diff.complete ? (
        <Notice tone="info" role="status" testId="diff-progress">
          <p>{t("review.progress", { loaded: diff.entries.length, total: diff.total })}</p>
        </Notice>
      ) : null}
      {count === 0 ? (
        <EmptyState icon="content" title={t("csEntries.empty")}>
          {canAdd ? t("csEntries.emptyText") : null}
        </EmptyState>
      ) : (
        <ul className="cs-entry-list" aria-labelledby="cs-entries">
          {view.entries.map((entry) => (
            <HeldEntry
              key={entry.id}
              held={entry}
              diff={diffOf.get(entry.id) ?? null}
              changeset={view.id}
              model={model}
              titles={titles}
              compare={compare}
              shownOn={shownOn?.get(entry.id) ?? null}
              complete={diff?.complete ?? false}
              ticks={ticks}
              onTick={onTick}
              onRemove={canRemove ? setRemoving : null}
            />
          ))}
          {unlisted.map((entry) => (
            <HeldEntry key={entry.entry} held={null} diff={entry} changeset={view.id} model={model} titles={titles} compare={compare} shownOn={shownOn?.get(entry.entry) ?? null} complete ticks={ticks} onTick={onTick} onRemove={null} />
          ))}
        </ul>
      )}
      <AddEntryDialog view={view} isOpen={adding} onClose={() => setAdding(false)} />
      <RemoveEntryDialog view={view} entry={removing} onClose={() => setRemoving(null)} onRemoveInstead={setRemoving} />
    </section>
  );
});

/**
 * One entry's card: what changesets.get says of it (`held`) and its changes as changesets.diff reads them (`diff`, null
 * while its page of the diff is on its way). Either may be missing for a moment, never both.
 */
const HeldEntry = memo(function HeldEntry({
  held,
  diff,
  changeset,
  model,
  titles,
  compare,
  shownOn,
  complete,
  ticks,
  onTick,
  onRemove,
}: {
  held: Held | null;
  diff: EntryDiff | null;
  changeset: string;
  model: FormModel;
  titles: Titles;
  compare: boolean;
  shownOn: ShownOn | null;
  /** Every page of the diff is in: an entry it doesn't list changes no field. */
  complete: boolean;
  ticks: Ticks;
  onTick: (entry: string, fingerprint: string, ticked: boolean) => void;
  onRemove: ((entry: Held) => void) | null;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const builtIn = builtInLabel(t);
  const heading = useId();
  const id = held?.id ?? diff!.entry;
  const type = held?.type ?? diff!.type;
  const created = held?.created ?? diff!.created;
  const title = held?.title ?? diff?.title ?? t("entry.untitled");
  const locale = held ? openLocale(held) : (diff?.parts.find((p) => p.locale !== null)?.locale ?? null);
  const conflicts = held ? held.parts.reduce((n, p) => n + p.conflicts.length, 0) : 0;
  const conflictLocale = held && conflicts > 0 ? (held.parts.find((p) => p.conflicts.length > 0)?.locale ?? null) : undefined;
  // A new entry's "Created" says what its New entry badge says already; a visibility change is a row of its own below.
  const changes = (held?.changes ?? diff?.changes ?? []).filter((c) => !(created && c.kind === "create") && !(diff?.visibility && c.kind === "visibility"));
  const fingerprint = held ? entryFingerprint(held) : null;
  const ticked = fingerprint !== null && isReviewed(ticks, id, fingerprint);
  const [unfolded, setUnfolded] = useState(false);
  const bodyId = useId();
  const folded = ticked && !unfolded;
  return (
    <li className="cs-entry" data-entry={id}>
      <section className="card entry" aria-labelledby={heading}>
        <header className="entry-header">
          <h3 className="entry-title" id={heading}>
            <Link to="/entries/$id" params={{ id }} search={{ changeset, ...(locale ? { locale } : {}) }}>
              {title}
            </Link>
          </h3>
          <span className="chip">{typeLabel(model, type)}</span>
          {created ? (
            <Badge tone="success" className="badge-added">
              {t("review.newEntry")}
            </Badge>
          ) : null}
          {changes.map((c, i) => {
            const key = changeKey(c.kind);
            return (
              <span key={i} className={`badge badge-${c.kind}`}>
                {key ? t(key) : c.kind}
                {c.locale ? ` (${i18n.languageName(c.locale)})` : ""}
              </span>
            );
          })}
          <span className="entry-actions">
            {compare ? (
              <Link to="/changesets/$id/compare" params={{ id: changeset }} search={{ entry: id }} className="entry-compare" aria-label={t("compare.entry", { title })} data-testid="entry-compare">
                <Icon name="swap" />
                {t("compare.short")}
              </Link>
            ) : null}
            {fingerprint !== null ? (
              <span className="entry-tick">
                <CheckboxField
                  isSelected={ticked}
                  onChange={(next) => {
                    onTick(id, fingerprint, next);
                    setUnfolded(false);
                  }}
                >
                  <span aria-hidden="true">{t("compare.reviewed")}</span>
                  <span className="visually-hidden">{t("compare.reviewedEntry", { title })}</span>
                </CheckboxField>
              </span>
            ) : null}
            {ticked ? (
              <Button size="sm" variant="quiet" className="cs-entry-fold" aria-expanded={unfolded} {...(unfolded ? { "aria-controls": bodyId } : {})} onPress={() => setUnfolded((v) => !v)} data-testid="entry-fold">
                {unfolded ? t("csEntries.hideChanges") : t("csEntries.showChanges")}
              </Button>
            ) : null}
            {onRemove && held ? (
              <Button size="sm" variant="quiet" className="cs-entry-remove" onPress={() => onRemove(held)} aria-label={t("csEntries.removeNamed", { title })}>
                {t("csEntries.remove")}
              </Button>
            ) : null}
          </span>
        </header>
        {/* What needs attention (a conflict link) stays visible when the card folds. */}
        {held ? (
          <p className="cs-entry-summary">
            {summaryOf(held, model, builtIn, i18n)}
            {conflictLocale !== undefined ? (
              <>
                {" · "}
                <Link to="/entries/$id" params={{ id }} search={{ changeset, ...(conflictLocale ? { locale: conflictLocale } : {}) }} className="text-link cs-entry-conflict" data-testid="entry-conflict">
                  {t("csEntries.conflicts", { count: conflicts })}
                </Link>
              </>
            ) : null}
          </p>
        ) : null}
        {folded ? null : (
          <div id={bodyId} className="cs-entry-body">
            {compare ? (
              <PagePictures
                changeset={changeset}
                entry={id}
                title={title}
                published={false}
                created={created}
                takenDown={(held?.changes ?? diff?.changes ?? []).some((c) => c.kind === "delete" || c.kind === "unpublish")}
                shownOn={shownOn}
              />
            ) : null}
            {diff ? <EntryChanges entry={diff} changeset={changeset} model={model} titles={titles} level={4} structural={false} /> : <p className="muted">{t(complete ? "review.noFieldChanges" : "review.entryLoading")}</p>}
          </div>
        )}
      </section>
    </li>
  );
});

/** A page the core named as under an entry it won't remove: its title and where the changeset lists it, if it does. */
export interface NamedChild {
  id: string;
  title: string | null;
  held: Held | null;
}

/**
 * The pages the core named as drafted under an entry it won't remove (`draftedChildren`), as the changeset holds them:
 * each is created in it, so it is in its list (an id it doesn't list stays an untitled page that can't be removed here).
 */
export function draftedChildren(error: unknown, view: View): NamedChild[] {
  if (!isAroniaError(error) || error.reason !== "draftedChildren") return [];
  const ids = error.extensions["children"];
  if (!Array.isArray(ids)) return [];
  return ids.flatMap((id): NamedChild[] => {
    if (typeof id !== "string") return [];
    const held = view.entries.find((e) => e.id === id) ?? null;
    return [{ id, title: held?.title ?? null, held }];
  });
}

/**
 * Remove an entry from the changeset, after its dry run: what removing it does, the core's refusal if any (for
 * `draftedChildren`, the pages under it, each with Remove … first, which turns the dialog to that page and moves focus
 * to its title, since the button pressed goes with the old content).
 */
export function RemoveEntryDialog({ view, entry, onClose, onRemoveInstead }: { view: View; entry: Held | null; onClose: () => void; onRemoveInstead: (entry: Held) => void }) {
  const { t } = useI18n();
  const { api } = useApp();
  const client = useQueryClient();
  const [checked, setChecked] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const title = useRef<HTMLHeadingElement>(null);
  const turned = useRef(false);
  useEffect(() => {
    if (entry === null) return;
    if (turned.current) {
      turned.current = false;
      title.current?.focus();
    }
    let live = true;
    setChecked(false);
    setError(null);
    api
      .call("changesets.removeEntry", { changeset: view.id, entry: entry.id }, { dryRun: true })
      .then(() => {
        if (live) setChecked(true);
      })
      .catch((err: unknown) => {
        if (live) setError(err);
      });
    return () => {
      live = false;
    };
  }, [entry?.id]);
  const remove = () => {
    if (entry === null) return;
    setBusy(true);
    setError(null);
    api
      .call("changesets.removeEntry", { changeset: view.id, entry: entry.id })
      .then(async () => {
        await refreshAfterChange(client, view.id);
        onClose();
      })
      .catch((err: unknown) => setError(err))
      .finally(() => setBusy(false));
  };
  const children = draftedChildren(error, view);
  const removeFirst = (held: Held) => {
    turned.current = true;
    onRemoveInstead(held);
  };
  return (
    <ModalOverlay className="modal-overlay" isOpen={entry !== null} onOpenChange={(o) => (o ? undefined : onClose())} isDismissable={!busy}>
      <Modal className="modal">
        <Dialog role="alertdialog" className="dialog" data-testid="remove-entry">
          {entry === null ? null : (
            <>
              <Heading slot="title" className="dialog-title" ref={title} tabIndex={-1}>
                {t("csEntries.removeTitle", { title: entry.title ?? t("entry.untitled") })}
              </Heading>
              <div className="dialog-body">
                <p>{entry.created ? t("csEntries.removeCreated") : t("csEntries.removeText")}</p>
                {!checked && !error ? <Loading label={t("content.action.checking")} /> : null}
                {error ? (
                  <ProblemNotice error={error}>
                    {children.length > 0 ? (
                      <ul className="cs-entry-children" data-testid="remove-entry-children">
                        {children.map((child) => {
                          const name = child.title ?? t("entry.untitled");
                          const held = child.held;
                          return (
                            <li key={child.id}>
                              <Link to="/entries/$id" params={{ id: child.id }} search={{ changeset: view.id }} className="text-link">
                                {name}
                              </Link>
                              {held ? (
                                <Button size="sm" variant="quiet" onPress={() => removeFirst(held)}>
                                  {t("csEntries.removeFirst", { title: name })}
                                </Button>
                              ) : null}
                            </li>
                          );
                        })}
                      </ul>
                    ) : null}
                  </ProblemNotice>
                ) : null}
              </div>
              <div className="dialog-actions">
                <Button onPress={onClose}>{t("common.cancel")}</Button>
                <Button variant="danger" onPress={remove} isDisabled={busy || !checked} data-testid="remove-entry-confirm">
                  {t("csEntries.remove")}
                </Button>
              </div>
            </>
          )}
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}

type From = "shared" | "move" | "published";

function useDebounced(value: string, ms: number): string {
  const [debounced, setDebounced] = useState(value);
  useEffect(() => {
    const timer = setTimeout(() => setDebounced(value), ms);
    return () => clearTimeout(timer);
  }, [value, ms]);
  return debounced;
}

/** The ways an entry can come in, by its status: never published has only its shared draft; unchanged only what is published. */
export function sourcesFor(status: string): From[] {
  if (status === "unpublished") return ["shared", "move"];
  if (status === "changed") return ["shared", "move", "published"];
  return ["published"];
}

function AddEntryDialog({ view, isOpen, onClose }: { view: View; isOpen: boolean; onClose: () => void }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const client = useQueryClient();
  const model = useFormModel();
  const [text, setText] = useState("");
  const [chosen, setChosen] = useState<Found | null>(null);
  const [from, setFrom] = useState<From>("shared");
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const q = useDebounced(text.trim(), 250);
  const inputId = useId();
  const input = useRef<HTMLInputElement>(null);
  useEffect(() => {
    if (!isOpen) return;
    setText("");
    setChosen(null);
    setError(null);
  }, [isOpen]);
  // What the shared draft has: the entries to bring in are found where people edit them.
  const results = useQuery({
    queryKey: ["entries", "add-to-changeset", q],
    enabled: isOpen,
    queryFn: async (): Promise<Found[]> => {
      if (q.length > 0) return (await api.call("entries.search", { q, limit: 20 })).items.map((i) => i.entry);
      return (await api.call("entries.find", { sort: "-updatedAt", limit: 20 })).items;
    },
  });
  const held = new Set(view.entries.map((e) => e.id));
  const choose = (entry: Found) => {
    setChosen(entry);
    setFrom(sourcesFor(entry.status)[0] ?? "shared");
    setError(null);
  };
  const add = () => {
    if (!chosen) return;
    setBusy(true);
    setError(null);
    const how = from === "move" ? { move: true } : { from };
    api
      .call("changesets.addEntry", { changeset: view.id, entry: chosen.id, ...how })
      .then(async () => {
        await refreshAfterChange(client, view.id);
        onClose();
      })
      .catch((err: unknown) => setError(err))
      .finally(() => setBusy(false));
  };
  const sources = chosen ? sourcesFor(chosen.status) : [];
  const SOURCE_TEXT = {
    shared: { label: t("csEntries.from.shared"), text: t("csEntries.from.sharedText") },
    move: { label: t("csEntries.from.move"), text: t("csEntries.from.moveText") },
    published: { label: t("csEntries.from.published"), text: t("csEntries.from.publishedText") },
  } as const;
  return (
    <ModalOverlay className="modal-overlay" isOpen={isOpen} onOpenChange={(o) => (o ? undefined : onClose())} isDismissable={!busy}>
      <Modal className="modal modal-wide">
        <Dialog className="dialog picker" data-testid="add-entry-dialog">
          <Heading slot="title" className="dialog-title">
            {chosen ? t("csEntries.addHow", { title: chosen.title ?? chosen.asset?.name ?? t("entry.untitled") }) : t("csEntries.addTitle")}
          </Heading>
          {chosen === null ? (
            <>
              <div className="field">
                <label className="field-label" htmlFor={inputId}>
                  {t("picker.search")}
                </label>
                <input ref={input} id={inputId} className="input" type="search" value={text} autoFocus onChange={(e) => setText(e.target.value)} data-testid="add-entry-search" />
              </div>
              <div className="picker-results" aria-live="polite" aria-busy={results.isFetching}>
                {results.isPending ? <Loading label={t("common.loading")} /> : null}
                {results.isError ? <ProblemNotice error={results.error} /> : null}
                {results.isSuccess && results.data.length === 0 ? <p className="muted">{q ? t("picker.noMatches") : t("picker.none")}</p> : null}
                {results.data && results.data.length > 0 ? (
                  <ul className="picker-list" aria-label={t("picker.results")}>
                    {results.data.map((entry) => {
                      const inIt = held.has(entry.id);
                      return (
                        <li key={entry.id} className="picker-item">
                          <Button variant="quiet" className="picker-choice" isDisabled={inIt} onPress={() => choose(entry)}>
                            <span className="picker-title">{entry.title ?? entry.asset?.name ?? t("entry.untitled")}</span>
                            <span className="picker-meta">
                              <span className="chip">{typeLabel(model, entry.type)}</span>
                              <EntryStatusBadge status={entry.status} />
                              {inIt ? <span className="muted">{t("csEntries.alreadyIn")}</span> : null}
                            </span>
                          </Button>
                        </li>
                      );
                    })}
                  </ul>
                ) : null}
              </div>
              <div className="dialog-actions">
                <Button onPress={onClose}>{t("common.cancel")}</Button>
              </div>
            </>
          ) : (
            <>
              <div className="dialog-body">
                {sources.length > 1 ? (
                  <RadioGroup className="radio-group" value={from} onChange={(v) => setFrom(v === "move" ? "move" : v === "published" ? "published" : "shared")}>
                    <Label className="field-label">{t("csEntries.from")}</Label>
                    {sources.map((s) => (
                      <Radio key={s} value={s} className="radio-card" data-testid={`add-from-${s}`}>
                        <span className="radio-dot" aria-hidden="true" />
                        <span className="radio-text">
                          <span className="radio-label">{SOURCE_TEXT[s].label}</span>
                          <Text slot="description" className="radio-description">
                            {SOURCE_TEXT[s].text}
                          </Text>
                        </span>
                      </Radio>
                    ))}
                  </RadioGroup>
                ) : (
                  <p>{SOURCE_TEXT[sources[0] ?? "published"].text}</p>
                )}
                {error ? <ProblemNotice error={error} /> : null}
              </div>
              <div className="dialog-actions">
                <Button onPress={() => setChosen(null)}>{t("csEntries.back")}</Button>
                <Button variant="primary" icon="plus" onPress={add} isDisabled={busy} data-testid="add-entry-confirm">
                  {t("csEntries.addConfirm")}
                </Button>
              </div>
            </>
          )}
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}
