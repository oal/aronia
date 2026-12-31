// The entry picker (docs/spec/13-admin.md#field-editors): a dialog that searches entries of the field's allowed types in
// the form's layer (entries.search with a query, else the latest edited through entries.find) and shows each one's
// title, type, status and locales. Create new makes an entry of an allowed type where the form's edits go
// (CreateEntry.tsx), fills it in with the editor's form (CreatedForm.tsx), and picks it when that form is done. An asset
// field has the media library instead (AssetPicker.tsx).
import { useQuery } from "@tanstack/react-query";
import { useEffect, useId, useRef, useState, type ReactNode } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { useAccessIn, useApp, useSite } from "../app.js";
import { SharedOnlyChip, sharedOnly, useAddToChangeset } from "../components/sharedDraft.js";
import { Loading, ProblemNotice } from "../components/Problem.js";
import { Button, EntryStatusBadge } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import type { ReferenceScope } from "../model/create.js";
import { typeLabel, type FormModel, type TypeDef } from "../model/form.js";
import { CreatedForm } from "./CreatedForm.js";
import { CreateStep, creatableTypes } from "./CreateEntry.js";
import type { Entry } from "./session.js";

type Found = AuthoringResult<"entries.find">["items"][number];

/** What the picker hands back: enough for a reference stub. */
export interface Picked {
  id: string;
  type: string;
  title: string | null;
  status: string;
  url?: string | null;
  /** Languages the new entry did not get, when adding one failed; it is still picked. */
  missingLanguages?: readonly string[] | undefined;
}

export function EntryPicker({
  isOpen,
  onOpenChange,
  targets,
  model,
  changeset,
  title,
  onPick,
  exclude = [],
  site,
  reference,
  mayCreate = true,
  start = "search",
  languages,
}: {
  isOpen: boolean;
  onOpenChange: (open: boolean) => void;
  /** The types the field allows (every type when empty). */
  targets: readonly string[];
  model: FormModel;
  changeset: string | null;
  title: string;
  onPick: (entry: Picked) => void;
  /** Entries already chosen (a reference list's), marked and not offered again. */
  exclude?: readonly string[];
  /** Only this site's entries. */
  site?: string | undefined;
  /** Where the reference sits, so Create new offers only types it may point at: the open entry's site (null for a shared entry) and whether the reference is required. */
  reference?: ReferenceScope | undefined;
  /** Whether Create new is offered; it needs the open form's scope, so a picker outside a form turns it off. */
  mayCreate?: boolean;
  /** Where it opens: at the search, or at Create new for a caller with a search of its own (the link picker). */
  start?: "search" | "create";
  /** For a [RequiresTargetLanguage] reference: every language the opened entry has, the edited one first. */
  languages?: readonly string[] | undefined;
}) {
  // Once Create new has made the entry, the dialog closes only through Done, which picks it. While creating is under
  // way it can't be closed either, or an entry would be left behind unpicked.
  const [created, setCreated] = useState(false);
  const [working, setWorking] = useState(false);
  useEffect(() => {
    if (!isOpen) {
      setCreated(false);
      setWorking(false);
    }
  }, [isOpen]);
  return (
    <ModalOverlay className="modal-overlay" isOpen={isOpen} onOpenChange={onOpenChange} isDismissable={!created && !working} isKeyboardDismissDisabled={created || working}>
      <Modal className="modal modal-wide">
        <Dialog className="dialog picker" data-testid="entry-picker">
          {({ close }) => (
            <PickerBody
              targets={targets}
              model={model}
              changeset={changeset}
              title={title}
              exclude={exclude}
              site={site}
              reference={reference}
              mayCreate={mayCreate}
              start={start}
              languages={languages}
              onBusy={setWorking}
              onClose={close}
              onCreated={() => {
                setWorking(false);
                setCreated(true);
              }}
              onPick={(entry) => {
                close();
                onPick(entry);
              }}
            />
          )}
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}

function useDebounced(value: string, ms: number): string {
  const [debounced, setDebounced] = useState(value);
  useEffect(() => {
    const timer = setTimeout(() => setDebounced(value), ms);
    return () => clearTimeout(timer);
  }, [value, ms]);
  return debounced;
}

function PickerBody({
  targets,
  model,
  changeset,
  title,
  exclude,
  site,
  reference,
  mayCreate,
  start,
  languages,
  onBusy,
  onClose,
  onCreated,
  onPick,
}: {
  targets: readonly string[];
  model: FormModel;
  changeset: string | null;
  title: string;
  exclude: readonly string[];
  site: string | undefined;
  reference: ReferenceScope | undefined;
  mayCreate: boolean;
  start: "search" | "create";
  languages: readonly string[] | undefined;
  onBusy: (busy: boolean) => void;
  onClose: () => void;
  onCreated: () => void;
  onPick: (entry: Picked) => void;
}) {
  const { t } = useI18n();
  const access = useAccessIn(changeset);
  const { sites, ready } = useSite();
  const [step, setStep] = useState<
    { kind: "search" } | { kind: "create" } | { kind: "form"; entry: Entry; type: TypeDef; changeset: string | null; missingLanguages: readonly string[] }
  >({ kind: start });
  const creatable = mayCreate ? creatableTypes(model, targets, access.data, reference, sites, ready) : [];
  const heading = (
    <Heading slot="title" className="dialog-title">
      {step.kind === "search" ? title : t("picker.create.heading")}
    </Heading>
  );
  if (step.kind === "create") {
    return (
      <>
        {heading}
        <CreateStep
          types={creatable}
          reference={reference}
          languages={languages}
          onBusy={onBusy}
          onBack={() => (start === "create" ? onClose() : setStep({ kind: "search" }))}
          onCreated={(entry, type, changeset, missingLanguages) => {
            onCreated();
            setStep({ kind: "form", entry, type, changeset, missingLanguages });
          }}
        />
      </>
    );
  }
  if (step.kind === "form") {
    return (
      <>
        {heading}
        <CreatedForm entry={step.entry} type={step.type} changeset={step.changeset} missingLanguages={step.missingLanguages} onDone={onPick} />
      </>
    );
  }
  return (
    <SearchStep
      heading={heading}
      targets={targets}
      model={model}
      changeset={changeset}
      exclude={exclude}
      site={site}
      onClose={onClose}
      onPick={onPick}
      {...(creatable.length > 0 ? { onCreate: () => setStep({ kind: "create" }) } : {})}
    />
  );
}

function SearchStep({
  heading,
  targets,
  model,
  changeset,
  exclude,
  site,
  onClose,
  onPick,
  onCreate,
}: {
  heading: ReactNode;
  targets: readonly string[];
  model: FormModel;
  changeset: string | null;
  exclude: readonly string[];
  site: string | undefined;
  onClose: () => void;
  onPick: (entry: Picked) => void;
  onCreate?: () => void;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const [text, setText] = useState("");
  const q = useDebounced(text.trim(), 250);
  const inputId = useId();
  const input = useRef<HTMLInputElement>(null);
  useEffect(() => input.current?.focus(), []);
  const types = targets.length > 0 ? [...targets] : null;
  const results = useQuery({
    queryKey: ["picker", types, changeset, q, site ?? null],
    queryFn: async (): Promise<Found[]> => {
      const layer = { ...(changeset ? { changeset } : {}), ...(site ? { site } : {}) };
      if (q.length > 0) {
        const found = await api.call("entries.search", { q, ...(types ? { type: types } : {}), ...layer, limit: 20 });
        return found.items.map((i) => i.entry);
      }
      const found = await api.call("entries.find", { ...(types ? { type: types } : {}), ...layer, sort: "-updatedAt", limit: 20 });
      return found.items;
    },
  });
  const items = results.data ?? [];
  // An entry that exists only as a shared draft is added to the changeset first (from its shared draft), then chosen: a
  // reference to it publishes with the changeset only when the changeset holds it.
  const adding = useAddToChangeset(changeset);
  const choose = (entry: Found, picked: Picked) => {
    if (!sharedOnly(entry, changeset)) {
      onPick(picked);
      return;
    }
    void adding.add(entry.id).then((ok) => {
      if (ok) onPick(picked);
    });
  };
  return (
    <>
      {heading}
      <div className="field">
        <label className="field-label" htmlFor={inputId}>
          {t("picker.search")}
        </label>
        <input
          ref={input}
          id={inputId}
          className="input"
          type="search"
          value={text}
          placeholder={types ? i18n.list(types.map((ty) => typeLabel(model, ty))) : t("picker.anyType")}
          onChange={(e) => setText(e.target.value)}
        />
      </div>
      <div className="picker-results" aria-live="polite" aria-busy={results.isFetching}>
        {results.isPending ? <Loading label={t("common.loading")} /> : null}
        {results.isError ? <ProblemNotice error={results.error} /> : null}
        {adding.error ? <ProblemNotice error={adding.error.error} /> : null}
        {results.isSuccess && items.length === 0 ? <p className="muted">{q ? t("picker.noMatches") : t("picker.none")}</p> : null}
        {items.length > 0 ? (
          <ul className="picker-list" aria-label={t("picker.results")}>
            {items.map((entry) => {
              const chosen = exclude.includes(entry.id);
              return (
                <li key={entry.id} className="picker-item">
                  <Button
                    variant="quiet"
                    className="picker-choice"
                    isDisabled={chosen || adding.pending !== null}
                    onPress={() => choose(entry, { id: entry.id, type: entry.type, title: entry.title, status: entry.status, url: entry.address ?? null })}
                  >
                    <span className="picker-title">{entry.title ?? t("entry.untitled")}</span>
                    <span className="picker-meta">
                      <span className="chip">{typeLabel(model, entry.type)}</span>
                      <EntryStatusBadge status={entry.status} />
                      {sharedOnly(entry, changeset) ? <SharedOnlyChip /> : null}
                      {sharedOnly(entry, changeset) ? <span className="muted picker-adds">{adding.pending === entry.id ? t("shared.adding") : t("shared.addThenChoose")}</span> : null}
                      {entry.locales.length > 0 ? <span className="muted">{entry.locales.join(", ")}</span> : null}
                      {chosen ? <span className="muted">{t("picker.chosen")}</span> : null}
                    </span>
                  </Button>
                </li>
              );
            })}
          </ul>
        ) : null}
      </div>
      <div className="dialog-actions">
        {onCreate ? (
          <Button icon="plus" onPress={onCreate} className="picker-create" data-testid="picker-create">
            {t("picker.create.open")}
          </Button>
        ) : null}
        <Button onPress={onClose}>{t("common.cancel")}</Button>
      </div>
    </>
  );
}
