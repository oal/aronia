// A changeset's entries: an entry's changes in a line, Add an entry (a picker over the shared view, then changesets.addEntry
// from the shared draft, or a move, or from what is published) and Remove one (changesets.removeEntry, after a dry run):
// its edits go to the shared draft, or away when the person chooses that (EditsGo.tsx). The core decides: when it refuses because
// of pages created in the changeset, under the entry (draftedChildren) or that it needs (createdInChangeset), the dialog names
// them and offers to remove one of them first.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Link } from "@tanstack/react-router";
import { useEffect, useId, useRef, useState } from "react";
import { Dialog, Heading, Label, Modal, ModalOverlay, Radio, RadioGroup, Text } from "react-aria-components";
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { captureDryRun, confirmed, dryRunOutdated } from "../../confirmation.js";
import { useApp } from "../../app.js";
import { builtInLabel } from "../../components/fieldLabels.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { refreshAfterChange } from "../../components/refresh.js";
import { Button, EntryStatusBadge, Notice } from "../../components/ui.js";
import { useI18n, type I18n } from "../../i18n/i18n.js";
import { fieldLabel, typeLabel, type FormModel } from "../../model/form.js";
import { matchedWarningTexts } from "../../editor/matchedWarnings.js";
import { EditsGoChoice, NotAsItIsNotice, notAsItIs, WiderReadersText, widerReaders, type EditsGo } from "./EditsGo.js";
import { useFormModel } from "./PublishProblems.js";

type View = AuthoringResult<"changesets.get">;
export type Held = View["entries"][number];
type Found = AuthoringResult<"entries.find">["items"][number];

/** A field key's label for a type (the key itself when the model doesn't know it). */
export function labelOf(model: FormModel, type: string, key: string, builtIn: (key: string) => string | null): string {
  const def = model.types.get(type)?.fields.find((f) => f.key === key);
  return def ? fieldLabel(model, { type }, def, builtIn) : key;
}

/** The first locale with a conflict, else the first changed locale: where the editor opens. */
export function openLocale(entry: Held): string | null {
  return entry.parts.find((p) => p.conflicts.length > 0 && p.locale !== null)?.locale ?? entry.parts.find((p) => p.locale !== null)?.locale ?? null;
}

/**
 * An entry's changes in one line: the fields it changes and the languages they are in ("Heading and Summary in
 * English"); the review shows each change in full.
 */
export function summaryOf(entry: { type: string; parts: readonly { locale: string | null; changedFields: readonly string[] }[] }, model: FormModel, builtIn: (key: string) => string | null, i18n: I18n): string {
  const changed = entry.parts.filter((p) => p.changedFields.length > 0);
  if (changed.length === 0) return i18n.t("csEntries.noFields");
  const fields = [...new Set(changed.flatMap((p) => p.changedFields))].map((f) => labelOf(model, entry.type, f, builtIn));
  const languages = changed.flatMap((p) => (p.locale ? [i18n.languageName(p.locale, true)] : []));
  const fieldText = fields.length <= 3 ? i18n.list(fields) : i18n.t("csEntries.fieldCount", { count: fields.length });
  return languages.length > 0 ? i18n.t("csEntries.summary", { fields: fieldText, languages: i18n.list(languages) }) : fieldText;
}

/** An entry the core named as why it won't remove another: its title and where the changeset lists it, if it does. */
export interface NamedChild {
  id: string;
  title: string | null;
  held: Held | null;
}

/**
 * The entries the core named as why it won't remove one, as the changeset holds them: the pages drafted under it
 * (`draftedChildren`), or what it needs (`createdInChangeset`). Each is created in the changeset, so it is in its list (an id it doesn't list stays an untitled page that can't be removed here).
 */
export function namedInRefusal(error: unknown, view: View): NamedChild[] {
  if (!isAroniaError(error)) return [];
  const ids = error.reason === "draftedChildren" ? error.extensions["children"] : error.reason === "createdInChangeset" ? error.extensions["entries"] : null;
  if (!Array.isArray(ids)) return [];
  return ids.flatMap((id): NamedChild[] => {
    if (typeof id !== "string") return [];
    const held = view.entries.find((e) => e.id === id) ?? null;
    return [{ id, title: held?.title ?? null, held }];
  });
}

/**
 * Remove an entry from the changeset, after its dry run: what removing it does, the core's refusal if any (with
 * the entries it names, each with Remove … first, which turns the dialog to that page and moves focus
 * to its title, since the button pressed goes with the old content).
 */
export function RemoveEntryDialog({ view, entry, onClose, onRemoveInstead }: { view: View; entry: Held | null; onClose: () => void; onRemoveInstead: (entry: Held) => void }) {
  const { t } = useI18n();
  const { api } = useApp();
  const client = useQueryClient();
  const model = useFormModel();
  const [edits, setEdits] = useState<EditsGo>("keep");
  const [checked, setChecked] = useState<{ result: AuthoringResult<"changesets.removeEntry">; token: string | null } | null>(null);
  // Counts the checks: one more when what the last one showed is out of date.
  const [round, setRound] = useState(0);
  const [error, setError] = useState<unknown>(null);
  const [warnings, setWarnings] = useState<readonly string[] | null>(null);
  const [busy, setBusy] = useState(false);
  const title = useRef<HTMLHeadingElement>(null);
  const turned = useRef(false);
  const input = (held: Held) => {
    const read = held.parts.map((p) => p.revision);
    return { changeset: view.id, entry: held.id, ...(edits === "keep" ? { move: true, ...(read.length > 0 ? { baseRevision: Math.max(...read) } : {}) } : {}) };
  };
  // Another entry starts with its edits kept.
  useEffect(() => setEdits("keep"), [entry?.id]);
  useEffect(() => {
    if (entry === null) return;
    if (turned.current) {
      turned.current = false;
      title.current?.focus();
    }
    let live = true;
    setChecked(null);
    setError(null);
    captureDryRun((options) => api.call("changesets.removeEntry", input(entry), options))
      .then((dry) => {
        if (live) setChecked(dry);
      })
      .catch((err: unknown) => {
        if (live) setError(err);
      });
    return () => {
      live = false;
    };
  }, [entry?.id, edits, round]);
  const remove = () => {
    if (entry === null) return;
    setBusy(true);
    setError(null);
    api
      .call("changesets.removeEntry", input(entry), confirmed(checked?.token))
      .then(async () => {
        await refreshAfterChange(client, view.id);
        onClose();
      })
      .catch((err: unknown) => (dryRunOutdated(err) ? setRound((n) => n + 1) : setError(err)))
      .finally(() => setBusy(false));
  };
  const children = namedInRefusal(error, view);
  const wider = widerReaders(checked?.result.warnings);
  const said = notAsItIs(checked?.result.warnings);
  const leased = (checked?.result.warnings ?? []).filter((w) => w.code === "leasedBy");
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
                <EditsGoChoice entry={entry} value={edits} onChange={setEdits} isDisabled={busy} />
                <NotAsItIsNotice leftOut={said.leftOut} fields={said.fields.map((key) => labelOf(model, entry.type, key, builtInLabel(t)))} />
                {wider !== null ? (
                  <Notice tone="warning" testId="remove-entry-widens">
                    <WiderReadersText readers={wider} model={model} />
                  </Notice>
                ) : null}
                {leased.length > 0 ? (
                  <Notice tone="warning" testId="remove-entry-leased">
                    <p>{t("csEntries.removeLeased")}</p>
                  </Notice>
                ) : null}
                {checked === null && !error ? <Loading label={t("content.action.checking")} /> : null}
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
                <Button variant={edits === "discard" ? "danger" : "primary"} onPress={remove} isDisabled={busy || checked === null} data-testid="remove-entry-confirm">
                  {t(edits === "discard" ? "csEntries.removeDiscard" : "csEntries.remove")}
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

export function AddEntryDialog({ view, isOpen, onClose }: { view: View; isOpen: boolean; onClose: () => void }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const client = useQueryClient();
  const model = useFormModel();
  const [text, setText] = useState("");
  const [chosen, setChosen] = useState<Found | null>(null);
  const [from, setFrom] = useState<From>("shared");
  const [error, setError] = useState<unknown>(null);
  const [warnings, setWarnings] = useState<readonly string[] | null>(null);
  const [busy, setBusy] = useState(false);
  const q = useDebounced(text.trim(), 250);
  const inputId = useId();
  const input = useRef<HTMLInputElement>(null);
  useEffect(() => {
    if (!isOpen) return;
    setText("");
    setChosen(null);
    setError(null);
    setWarnings(null);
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
      .then(async (result) => {
        const said = matchedWarningTexts(result.warnings, i18n);
        await refreshAfterChange(client, view.id);
        if (said.length > 0) setWarnings(said);
        else onClose();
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
            {warnings !== null ? t("changeset.warning.title") : chosen ? t("csEntries.addHow", { title: chosen.title ?? chosen.asset?.name ?? t("entry.untitled") }) : t("csEntries.addTitle")}
          </Heading>
          {warnings !== null ? (
            <>
              <div className="dialog-body" data-testid="add-entry-warnings">
                <Notice tone="warning" testId="add-entry-warnings-notice">
                  {warnings.map((text) => (
                    <p key={text}>{text}</p>
                  ))}
                </Notice>
              </div>
              <div className="dialog-actions">
                <Button variant="primary" onPress={onClose} data-testid="add-entry-warnings-close">
                  {t("common.close")}
                </Button>
              </div>
            </>
          ) : chosen === null ? (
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
