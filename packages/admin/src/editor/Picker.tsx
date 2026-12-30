// The entry picker (docs/spec/13-admin.md#field-editors): a dialog that searches entries of the field's allowed types in
// the form's layer (entries.search with a query, else the latest edited through entries.find) and shows each one's
// title, type, status and locales. Create new makes an entry of an allowed type where the form's edits go
// (CreateEntry.tsx), fills it in with the editor's form (CreatedForm.tsx), and picks it when that form is done. Over
// asset types (M14-B) the results are a grid of thumbnails, and Upload makes an asset of each file chosen where the
// form's edits go (the first one made is picked; refusals show per file).
import { useQuery } from "@tanstack/react-query";
import { useEffect, useId, useRef, useState, type ReactNode } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { mayRun, useAccess, useApp, useSite } from "../app.js";
import { AssetThumb } from "../components/assets.js";
import { UploadList, useUploadQueue } from "../pages/assets/uploads.js";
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
  assets,
  site,
  reference,
  mayCreate = true,
  start = "search",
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
  /** An asset field's picker: thumbnails, and uploads made where the form writes (its site and locale). */
  assets?: { site: string | null; locale: string | null } | undefined;
  /** Only this site's entries. */
  site?: string | undefined;
  /** Where the reference sits, so Create new offers only types it may point at: the open entry's site (null for a shared entry) and whether the reference is required. */
  reference?: ReferenceScope | undefined;
  /** Whether Create new is offered; it needs the open form's scope, so a picker outside a form turns it off. */
  mayCreate?: boolean;
  /** Where it opens: at the search, or at Create new for a caller with a search of its own (the link picker). */
  start?: "search" | "create";
}) {
  // Once Create new has made the entry, the dialog closes only through Done, which picks it.
  const [created, setCreated] = useState(false);
  useEffect(() => {
    if (!isOpen) setCreated(false);
  }, [isOpen]);
  return (
    <ModalOverlay className="modal-overlay" isOpen={isOpen} onOpenChange={onOpenChange} isDismissable={!created} isKeyboardDismissDisabled={created}>
      <Modal className="modal modal-wide">
        <Dialog className="dialog picker" data-testid="entry-picker">
          {({ close }) => (
            <PickerBody
              targets={targets}
              model={model}
              changeset={changeset}
              title={title}
              exclude={exclude}
              assets={assets}
              site={site}
              reference={reference}
              mayCreate={mayCreate}
              start={start}
              onClose={close}
              onCreated={() => setCreated(true)}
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
  assets,
  site,
  reference,
  mayCreate,
  start,
  onClose,
  onCreated,
  onPick,
}: {
  targets: readonly string[];
  model: FormModel;
  changeset: string | null;
  title: string;
  exclude: readonly string[];
  assets: { site: string | null; locale: string | null } | undefined;
  site: string | undefined;
  reference: ReferenceScope | undefined;
  mayCreate: boolean;
  start: "search" | "create";
  onClose: () => void;
  onCreated: () => void;
  onPick: (entry: Picked) => void;
}) {
  const { t } = useI18n();
  const access = useAccess();
  const { sites, ready } = useSite();
  const [step, setStep] = useState<{ kind: "search" } | { kind: "create" } | { kind: "form"; entry: Entry; type: TypeDef; changeset: string | null }>({ kind: start });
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
          onBack={() => (start === "create" ? onClose() : setStep({ kind: "search" }))}
          onCreated={(entry, type, changeset) => {
            onCreated();
            setStep({ kind: "form", entry, type, changeset });
          }}
        />
      </>
    );
  }
  if (step.kind === "form") {
    return (
      <>
        {heading}
        <CreatedForm entry={step.entry} type={step.type} changeset={step.changeset} onDone={onPick} />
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
      assets={assets}
      site={site}
      required={reference?.required ?? false}
      onClose={onClose}
      onPick={onPick}
      {...(creatable.length > 0 && !assets ? { onCreate: () => setStep({ kind: "create" }) } : {})}
    />
  );
}

function SearchStep({
  heading,
  targets,
  model,
  changeset,
  exclude,
  assets,
  site,
  required,
  onClose,
  onPick,
  onCreate,
}: {
  heading: ReactNode;
  targets: readonly string[];
  model: FormModel;
  changeset: string | null;
  exclude: readonly string[];
  assets: { site: string | null; locale: string | null } | undefined;
  site: string | undefined;
  /** Whether the reference it picks for is required: an upload on a shared entry then stays shared. */
  required: boolean;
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
  const access = useAccess();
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
  const fileInput = useRef<HTMLInputElement>(null);
  // One file uploaded alone is picked once its asset is made (the picker closes); several stay listed with Choose, so a
  // refusal among them stays in view.
  const added = useRef(0);
  const queue = useUploadQueue({
    model,
    candidates: targets,
    place: { from: "reference", site: assets?.site ?? null, locale: assets?.locale ?? null, required },
    changeset,
    onCreated: (entry) => {
      void results.refetch();
      if (added.current === 1) onPick({ id: entry.id, type: entry.type, title: entry.title, status: "unpublished", url: null });
    },
  });
  const canUpload = assets !== undefined && mayRun(access.data, "uploads.create") && mayRun(access.data, "entries.create");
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
        {items.length > 0 && assets ? (
          <ul className="picker-grid" aria-label={t("picker.results")} data-testid="picker-grid">
            {items.map((entry) => {
              const chosen = exclude.includes(entry.id);
              const name = entry.title ?? entry.asset?.name ?? t("entry.untitled");
              return (
                <li key={entry.id} className="picker-tile">
                  <Button
                    variant="quiet"
                    className="picker-tile-choice"
                    isDisabled={chosen || adding.pending !== null}
                    onPress={() => choose(entry, { id: entry.id, type: entry.type, title: entry.title ?? entry.asset?.name ?? null, status: entry.status, url: entry.address ?? null })}
                  >
                    <AssetThumb file={entry.asset ?? null} alt="" width={256} />
                    <span className="picker-tile-title">{name}</span>
                    <span className="picker-tile-meta">
                      <EntryStatusBadge status={entry.status} />
                      {sharedOnly(entry, changeset) ? <SharedOnlyChip /> : null}
                      {sharedOnly(entry, changeset) ? <span className="muted picker-adds">{adding.pending === entry.id ? t("shared.adding") : t("shared.addThenChoose")}</span> : null}
                      {chosen ? <span className="muted">{t("picker.chosen")}</span> : null}
                    </span>
                  </Button>
                </li>
              );
            })}
          </ul>
        ) : items.length > 0 ? (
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
      {canUpload ? (
        <UploadList
          items={queue.items}
          busy={queue.busy}
          onClear={queue.clear}
          onCancel={queue.cancel}
          onAnswer={queue.answer}
          renderDone={(item) =>
            item.entry ? (
              <Button size="sm" onPress={() => onPick({ id: item.entry!.id, type: item.entry!.type, title: item.entry!.title ?? item.name, status: "unpublished", url: null })}>
                {t("picker.choose")}
              </Button>
            ) : null
          }
        />
      ) : null}
      <div className="visually-hidden" role="status" aria-live="polite">
        {queue.announcement}
      </div>
      <div className="dialog-actions">
        {canUpload ? (
          <>
            <Button icon="upload" onPress={() => fileInput.current?.click()} isDisabled={queue.busy} className="picker-upload" data-testid="picker-upload">
              {t("picker.upload")}
            </Button>
            <input
              ref={fileInput}
              type="file"
              multiple
              hidden
              tabIndex={-1}
              aria-hidden="true"
              data-testid="picker-file-input"
              {...(targets.every((k) => model.types.get(k)?.assetKind === "image") ? { accept: "image/*" } : {})}
              onChange={(e) => {
                const files = Array.from(e.target.files ?? []);
                e.target.value = "";
                added.current += files.length;
                queue.add(files);
              }}
            />
          </>
        ) : null}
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
