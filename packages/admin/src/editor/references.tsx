// The editors that point at other entries and files (docs/spec/13-admin.md#field-editors): references and reference
// lists through the entry picker, links (internal through the picker, external checked for a safe scheme), assets
// (the picker over the asset types, or an upload in place that makes the asset entry in the form's layer) and an asset
// type's own blob. Thumbnails of unpublished files come through the Authoring API (uploads.file) as data URLs, which
// the page's CSP allows.
import { useQuery } from "@tanstack/react-query";
import { useContext, useEffect, useId, useRef, useState } from "react";
import { createPortal } from "react-dom";
import { describeProblem } from "../api.js";
import { AssetThumb, createAssetEntry, describeUpload, useThumbnail } from "../components/assets.js";
import { MediaPlayer } from "../components/MediaPlayer.js";
import { uploadTarget } from "../model/create.js";
import { SiteQuestion } from "../pages/assets/uploads.js";
import { acceptOf, fileFormat, kindOf, sizeText, type FocalPoint } from "../model/assets.js";
import { FocalPointPicker } from "./FocalPoint.js";
import { isAroniaError, type JsonValue } from "@aronia-cms/client";
import { isSafeHref } from "@aronia-cms/richtext";
import { useApp, useSite } from "../app.js";
import { useNewLayer } from "../components/WorkingIn.js";
import { Icon } from "../components/icons.js";
import { Button, Notice } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import { isObject, isReference, type JsonObject } from "../model/diff.js";
import { isTargetlessReference, typeLabel } from "../model/form.js";
import { FileStageContext, useForm, useFormValueAt, type EntryTitle } from "./context.js";
import { AssetPicker } from "./AssetPicker.js";
import { EntryPicker, type Picked } from "./Picker.js";
import { PictureText } from "./PictureText.js";
import type { FieldEditorProps } from "./registry.js";
import { typedAddress } from "./richtext/typedAddress.js";
import { useNewer, useUnfinished } from "./unfinished.js";

/** A reference as the form writes it: the entry's id and type (the core stores `{ id }` and answers with the stub). */
function stub(entry: Picked): JsonObject {
  return { id: entry.id, type: entry.type };
}

/** Why a chosen entry can't be shown: it was deleted, or the core doesn't say it is there (deleted for good, or not the person's to read). */
type Gone = "deleted" | "unseen";

/**
 * Whether the chosen entry is gone, once a read of it said so (`error`). The core answers a deleted entry and one the
 * person can't read alike, but gives the events of a deleted one they could read.
 */
function useGone(id: string | null, error: unknown): Gone | null {
  const { api } = useApp();
  const missing = id !== null && isAroniaError(error, "not_found") && error.reason === "entry";
  const events = useQuery({
    queryKey: ["entry-gone", id],
    enabled: missing,
    staleTime: 60_000,
    retry: false,
    queryFn: async (): Promise<Gone> => ((await api.call("entries.events", { entry: id!, limit: 20 })).items.some((e) => e.type === "entry.deleted") ? "deleted" : "unseen"),
  });
  return !missing || events.isPending ? null : (events.data ?? "unseen");
}

/**
 * What the form knows of a referenced entry: the stub's own title, else what the picker said, else the entry's draft
 * title in the form's layer. Stubs show published titles only, so an entry that isn't published (an author made
 * yesterday, an image just uploaded) is read once for its title.
 */
function useTitle(value: JsonValue | undefined): (EntryTitle & { gone: Gone | null }) | null {
  const ctx = useForm();
  const { api } = useApp();
  const ref = isReference(value) ? value : null;
  const sys = ref?.["sys"];
  const fromStub = isObject(sys) && typeof sys["title"] === "string" ? sys["title"] : null;
  const type = ref ? (typeof ref["type"] === "string" ? ref["type"] : (ctx.titles.get(ref.id)?.type ?? "")) : "";
  const remembered = ref ? ctx.titles.get(ref.id)?.title : undefined;
  const localized = ctx.model.types.get(type)?.localized ?? false;
  const draft = useQuery({
    queryKey: ["entry-title", ref?.id ?? null, localized ? ctx.locale : null, ctx.changeset],
    enabled: ref !== null && fromStub === null && remembered === undefined,
    staleTime: 60_000,
    queryFn: async () => {
      const entry = await api.call("entries.get", { entry: ref!.id, ...(localized ? { locale: ctx.locale } : {}), changeset: ctx.changeset });
      ctx.titles.remember(ref!.id, { title: entry.sys.title, type: entry.type, url: entry.sys.address ?? null });
      return entry.sys.title;
    },
  });
  const gone = useGone(ref?.id ?? null, draft.error);
  if (!ref) return null;
  return { title: fromStub ?? remembered ?? draft.data ?? null, type, gone };
}

function ReferenceChip({ value }: { value: JsonValue | undefined }) {
  const { t } = useI18n();
  const ctx = useForm();
  const known = useTitle(value);
  if (!known || !isReference(value)) return null;
  if (known.gone)
    return (
      <span className="ref-chip ref-gone" title={value.id} data-testid="ref-gone">
        <Icon name="alert" />
        <span className="ref-title">{t(known.gone === "deleted" ? "editor.ref.deleted" : "editor.ref.unseen")}</span>
        {known.type ? <span className="chip">{typeLabel(ctx.model, known.type)}</span> : null}
      </span>
    );
  return (
    <span className="ref-chip" title={value.id}>
      <span className="ref-title">{known.title ?? t("entry.untitled")}</span>
      {known.type ? <span className="chip">{typeLabel(ctx.model, known.type)}</span> : null}
    </span>
  );
}

/** The languages a new entry gets from a [RequiresTargetLanguage] reference: the edited one first, then the rest. */
function targetLanguages(locales: readonly string[], current: string | null): readonly string[] {
  const first = current ?? locales[0] ?? null;
  return first === null ? [] : [first, ...locales.filter((l) => l !== first)];
}

/** One reference: the chosen entry, Choose or Change through the picker, and Remove. */
export function RefEditor(p: FieldEditorProps) {
  const i18n = useI18n();
  const { t } = i18n;
  const ctx = useForm();
  const [open, setOpen] = useState(false);
  const [missingLanguages, setMissingLanguages] = useState<readonly string[]>([]);
  const chosen = isReference(p.value);
  const targetless = isTargetlessReference(p.field);
  return (
    <div className="ref-editor" id={p.id} aria-describedby={p.describedBy}>
      {chosen ? <ReferenceChip value={p.value} /> : <span className="muted">{t("editor.ref.none")}</span>}
      {p.readOnly ? null : targetless ? (
        chosen ? (
          <div className="buttons">
            <Button
              size="sm"
              variant="quiet"
              onPress={() => {
                setMissingLanguages([]);
                p.onChange(null);
                p.onBlur();
                // Its row goes too, once that is saved.
                ctx.announce(t("editor.list.removed", { name: p.label }));
              }}
            >
              {t("editor.remove")}
            </Button>
          </div>
        ) : null
      ) : (
        <div className="buttons">
          <Button size="sm" onPress={() => setOpen(true)}>
            {chosen ? t("editor.ref.change") : t("editor.ref.choose")}
          </Button>
          {chosen ? (
            <Button
              size="sm"
              variant="quiet"
              onPress={() => {
                setMissingLanguages([]);
                p.onChange(null);
                p.onBlur();
              }}
            >
              {t("editor.remove")}
            </Button>
          ) : null}
        </div>
      )}
      {missingLanguages.length > 0 ? (
        <Notice tone="warning" role="alert" testId="ref-missing-languages">
          <p>{t("editor.ref.missingLanguages", { languages: i18n.list(missingLanguages.map((l) => i18n.languageName(l, true))) })}</p>
        </Notice>
      ) : null}
      {targetless ? null : (
        <EntryPicker
          isOpen={open}
          onOpenChange={setOpen}
          targets={p.field.targets}
          model={ctx.model}
          changeset={ctx.changeset}
          reference={{ site: ctx.site, required: p.field.required }}
          languages={p.field.requiresTargetLanguage ? targetLanguages(ctx.session.sys.locales ?? [], ctx.locale) : undefined}
          title={t("editor.ref.pickTitle", { label: p.label })}
          onPick={(entry) => {
            ctx.titles.remember(entry.id, { title: entry.title, type: entry.type, url: entry.url ?? null });
            setMissingLanguages(entry.missingLanguages ?? []);
            p.onChange(stub(entry));
            p.onBlur();
          }}
        />
      )}
    </div>
  );
}

/** Moves an item of a plain array (a new array). */
function moved<T>(items: readonly T[], from: number, to: number): T[] {
  const out = [...items];
  const [item] = out.splice(from, 1);
  out.splice(to, 0, item!);
  return out;
}

/** A reference list: the chosen entries in order, each movable and removable, and Add through the picker. */
export function RefsEditor(p: FieldEditorProps) {
  const i18n = useI18n();
  const { t } = i18n;
  const ctx = useForm();
  const [open, setOpen] = useState(false);
  const [missingLanguages, setMissingLanguages] = useState<readonly string[]>([]);
  const items = (Array.isArray(p.value) ? p.value : []).filter(isReference);
  const targetless = isTargetlessReference(p.field);
  const listRef = useRef<HTMLOListElement>(null);
  const ids = items.map((i) => i.id);
  const titleOf = (v: JsonValue) => {
    if (!isReference(v)) return "";
    const sys = v["sys"];
    return (isObject(sys) && typeof sys["title"] === "string" ? sys["title"] : null) ?? ctx.titles.get(v.id)?.title ?? t("entry.untitled");
  };
  const move = (from: number, to: number, button: "up" | "down") => {
    const name = titleOf(items[from]!);
    p.onChange(moved(items, from, to));
    p.onBlur();
    ctx.announce(t("editor.list.moved", { name, position: to + 1, count: items.length }));
    const id = items[from]!.id;
    requestAnimationFrame(() => {
      const el = listRef.current?.querySelector<HTMLButtonElement>(`[data-ref="${id}"][data-move="${button}"]`);
      const fallback = listRef.current?.querySelector<HTMLButtonElement>(`[data-ref="${id}"][data-move]:not([disabled])`);
      (el && !el.disabled ? el : fallback)?.focus();
    });
  };
  return (
    <div className="refs-editor" id={p.id}>
      {items.length === 0 ? <p className="muted">{t("editor.ref.none")}</p> : null}
      {items.length > 0 ? (
        <ol className="refs-list" ref={listRef} aria-label={p.label}>
          {items.map((item, i) => {
            const name = titleOf(item);
            return (
              <li key={item.id} className="refs-item">
                <ReferenceChip value={item} />
                {p.readOnly ? null : (
                  <span className="item-controls">
                    {targetless ? null : (
                      <>
                        <Button size="sm" variant="quiet" isDisabled={i === 0} aria-label={t("editor.list.moveUp", { name })} onPress={() => move(i, i - 1, "up")} {...{ "data-ref": item.id, "data-move": "up" }}>
                          <Icon name="arrowUp" />
                        </Button>
                        <Button
                          size="sm"
                          variant="quiet"
                          isDisabled={i === items.length - 1}
                          aria-label={t("editor.list.moveDown", { name })}
                          onPress={() => move(i, i + 1, "down")}
                          {...{ "data-ref": item.id, "data-move": "down" }}
                        >
                          <Icon name="arrowDown" />
                        </Button>
                      </>
                    )}
                    <Button
                      size="sm"
                      variant="quiet"
                      aria-label={t("editor.list.remove", { name })}
                      onPress={() => {
                        setMissingLanguages([]);
                        p.onChange(items.filter((_, j) => j !== i));
                        p.onBlur();
                        ctx.announce(t("editor.list.removed", { name }));
                      }}
                    >
                      <Icon name="trash" />
                    </Button>
                  </span>
                )}
              </li>
            );
          })}
        </ol>
      ) : null}
      {p.readOnly || targetless ? null : (
        <Button size="sm" onPress={() => setOpen(true)}>
          {t("editor.refs.add")}
        </Button>
      )}
      {missingLanguages.length > 0 ? (
        <Notice tone="warning" role="alert" testId="ref-missing-languages">
          <p>{t("editor.ref.missingLanguages", { languages: i18n.list(missingLanguages.map((l) => i18n.languageName(l, true))) })}</p>
        </Notice>
      ) : null}
      {targetless ? null : (
        <EntryPicker
          isOpen={open}
          onOpenChange={setOpen}
          targets={p.field.targets}
          model={ctx.model}
          changeset={ctx.changeset}
          exclude={ids}
          reference={{ site: ctx.site, required: p.field.required }}
          languages={p.field.requiresTargetLanguage ? targetLanguages(ctx.session.sys.locales ?? [], ctx.locale) : undefined}
          title={t("editor.ref.pickTitle", { label: p.label })}
          onPick={(entry) => {
            ctx.titles.remember(entry.id, { title: entry.title, type: entry.type, url: entry.url ?? null });
            setMissingLanguages(entry.missingLanguages ?? []);
            p.onChange([...items, stub(entry)]);
            p.onBlur();
          }}
        />
      )}
    </div>
  );
}

/** What a text in the field is saved as: "example.com" is https://example.com, as in the link picker. "index.html" is more likely a file beside the page, and stays as typed. */
function addressOf(text: string): string {
  const address = typedAddress(text);
  return address === null || address.place === "last" ? text.trim() : address.href;
}

type LinkKind = "none" | "internal" | "external";

/** A link: none, internal (an entry through the picker, with an optional anchor) or external (an address, checked). */
export function LinkEditor(p: FieldEditorProps) {
  const { t } = useI18n();
  const ctx = useForm();
  const link = isObject(p.value) ? p.value : null;
  const savedKind: LinkKind = link?.["kind"] === "external" ? "external" : link?.["kind"] === "internal" ? "internal" : "none";
  const [chosenKind, setChosenKind] = useState<LinkKind | null>(null);
  const kind = chosenKind ?? savedKind;
  const savedHref = link?.["kind"] === "external" && typeof link["href"] === "string" ? link["href"] : "";
  const [href, setHref] = useState<string | null>(null);
  const text = href ?? savedHref;
  /** The address the text in the box was saved as: that isn't a newer value, and the box shows it once it is left. */
  const written = useRef<string | null>(null);
  useNewer(JSON.stringify([savedKind, savedHref, isObject(link?.["ref"]) ? link["ref"]["id"] : null, link?.["anchor"] ?? null]), () => {
    setChosenKind(null);
    if (savedKind === "external" && savedHref === written.current) return;
    written.current = null;
    setHref(null);
  });
  const [open, setOpen] = useState(false);
  const name = useId();
  const hrefId = `${p.id}-href`;
  const anchorId = `${p.id}-anchor`;
  const errorId = `${p.id}-unsafe`;
  const unsafe = kind === "external" && text.trim().length > 0 && !isSafeHref(href === null ? savedHref : addressOf(href));
  // A kind chosen with nothing to link to yet, or the address cleared: the draft still holds what it did.
  useUnfinished(unsafe || kind !== savedKind || (kind === "external" && href !== null && text.trim().length === 0));
  const ref = link?.["kind"] === "internal" ? link["ref"] : undefined;
  const anchor = link?.["kind"] === "internal" && typeof link["anchor"] === "string" ? link["anchor"] : "";
  const choose = (next: LinkKind) => {
    setChosenKind(next);
    setHref(null);
    if (next === "none") {
      p.onChange(null);
      p.onBlur();
    }
  };
  const kinds: { id: LinkKind; label: string }[] = [
    ...(p.field.nullable || !p.field.required ? [{ id: "none" as const, label: t("editor.link.none") }] : []),
    { id: "internal", label: t("editor.link.internal") },
    { id: "external", label: t("editor.link.external") },
  ];
  return (
    <div className="link-editor">
      <div className="radios radios-inline" role="radiogroup" aria-label={t("editor.link.kind", { label: p.label })} id={p.id} aria-describedby={p.describedBy}>
        {kinds.map((k) => (
          <label key={k.id} className="radio">
            <input type="radio" name={name} checked={kind === k.id} disabled={p.readOnly} onChange={() => choose(k.id)} />
            <span>{k.label}</span>
          </label>
        ))}
      </div>
      {kind === "internal" ? (
        <div className="link-internal">
          <div className="ref-editor">
            {isReference(ref) ? <ReferenceChip value={ref} /> : <span className="muted">{t("editor.ref.none")}</span>}
            {p.readOnly ? null : (
              <Button size="sm" onPress={() => setOpen(true)}>
                {isReference(ref) ? t("editor.ref.change") : t("editor.ref.choose")}
              </Button>
            )}
          </div>
          {isReference(ref) ? (
            <div className="field field-inline">
              <label className="field-sublabel" htmlFor={anchorId}>
                {t("editor.link.anchor")}
              </label>
              <input
                id={anchorId}
                className="input"
                readOnly={p.readOnly}
                value={anchor}
                onChange={(e) => p.onChange({ kind: "internal", ref: { id: ref.id }, anchor: e.target.value.length > 0 ? e.target.value : null, query: link?.["query"] ?? null })}
                onBlur={p.onBlur}
              />
            </div>
          ) : null}
          <EntryPicker
            isOpen={open}
            onOpenChange={setOpen}
            targets={p.field.targets}
            model={ctx.model}
            changeset={ctx.changeset}
            reference={{ site: ctx.site, required: p.field.required }}
            title={t("editor.link.pickTitle")}
            onPick={(entry) => {
              ctx.titles.remember(entry.id, { title: entry.title, type: entry.type, url: entry.url ?? null });
              p.onChange({ kind: "internal", ref: stub(entry), anchor: null, query: null });
              p.onBlur();
            }}
          />
        </div>
      ) : null}
      {kind === "external" ? (
        <div className="field">
          <label className="field-sublabel" htmlFor={hrefId}>
            {t("editor.link.href")}
          </label>
          <input
            id={hrefId}
            className="input"
            type="url"
            spellCheck={false}
            readOnly={p.readOnly}
            aria-invalid={unsafe || p.invalid || undefined}
            aria-describedby={unsafe ? errorId : undefined}
            placeholder="https://"
            value={text}
            onChange={(e) => {
              const next = e.target.value;
              setHref(next);
              const address = addressOf(next);
              written.current = address.length > 0 && isSafeHref(address) ? address : null;
              if (written.current !== null) p.onChange({ kind: "external", href: address });
            }}
            onBlur={() => {
              if (written.current !== null && written.current === savedHref) setHref(null);
              p.onBlur();
            }}
          />
          {unsafe ? (
            <p className="field-local-error" id={errorId} role="alert">
              {t("editor.link.unsafe")}
            </p>
          ) : null}
        </div>
      ) : null}
    </div>
  );
}

interface BlobView {
  sha256: string;
  name: string | null;
  mediaType: string | null;
  width: number | null;
  height: number | null;
  size: number | null;
  focalPoint: FocalPoint | null;
}

function blobOf(value: JsonValue | undefined): BlobView | null {
  if (!isObject(value) || typeof value["sha256"] !== "string") return null;
  const focal = value["focalPoint"];
  return {
    sha256: value["sha256"],
    name: typeof value["name"] === "string" ? value["name"] : null,
    mediaType: typeof value["mediaType"] === "string" ? value["mediaType"] : null,
    width: typeof value["width"] === "number" ? value["width"] : null,
    height: typeof value["height"] === "number" ? value["height"] : null,
    size: typeof value["size"] === "number" ? value["size"] : null,
    focalPoint: isObject(focal) && typeof focal["x"] === "number" && typeof focal["y"] === "number" ? { x: focal["x"], y: focal["y"] } : null,
  };
}

function Thumbnail({ blob, alt }: { blob: BlobView | null; alt: string }) {
  return <AssetThumb file={blob} alt={alt} width={256} className="thumb" />;
}

/** Reads a file's input change, then clears the input so the same file can be chosen again. */
function FileButton({ label, onFile, disabled, accept }: { label: string; onFile: (file: File) => void; disabled?: boolean; accept?: string }) {
  const input = useRef<HTMLInputElement>(null);
  return (
    <>
      <Button size="sm" isDisabled={disabled ?? false} onPress={() => input.current?.click()}>
        {label}
      </Button>
      <input
        ref={input}
        type="file"
        hidden
        tabIndex={-1}
        aria-hidden="true"
        {...(accept ? { accept } : {})}
        onChange={(e) => {
          const file = e.target.files?.[0];
          e.target.value = "";
          if (file) onFile(file);
        }}
      />
    </>
  );
}

/** The asset entry a reference points at, read for its file (to show a thumbnail). */
function useAssetFile(id: string | null) {
  const { api } = useApp();
  const ctx = useForm();
  return useQuery({
    queryKey: ["asset-file", id, ctx.locale, ctx.changeset],
    enabled: id !== null,
    staleTime: 60_000,
    queryFn: async () => {
      const entry = await api.call("entries.get", { entry: id!, locale: ctx.locale, changeset: ctx.changeset });
      const blobField = Object.values(entry.fields).find((v) => blobOf(v) !== null);
      return { blob: blobOf(blobField), title: entry.sys.title, entry };
    },
  });
}

/** An asset: the chosen asset's thumbnail, Choose from the library (the picker over its types), or Upload in place. */
export function AssetEditor(p: FieldEditorProps) {
  const i18n = useI18n();
  const { t } = i18n;
  const ctx = useForm();
  const { api, upload: uploadFile } = useApp();
  const [open, setOpen] = useState(false);
  const [busy, setBusy] = useState<string | null>(null);
  const [failure, setFailure] = useState<string | null>(null);
  const id = isReference(p.value) ? p.value.id : null;
  const file = useAssetFile(id);
  const known = useTitle(p.value);
  const gone = useGone(id, file.error);
  const targetless = isTargetlessReference(p.field);
  const assetTypes = targetless ? [] : (p.field.targets.length > 0 ? p.field.targets : [...ctx.model.types.values()].filter((ty) => ty.assetKind !== null).map((ty) => ty.key)).filter(
    (key) => ctx.model.types.get(key)?.assetKind !== null,
  );
  const onlyImages = assetTypes.length > 0 && assetTypes.every((key) => ctx.model.types.get(key)?.assetKind === "image");
  const { sites, ready } = useSite();
  // An uploaded file that waits for the person to say which site its asset belongs to. It waits for the value the field
  // had when the question was asked (`was`): any other value, whoever set it, drops it, so an answer never replaces
  // what the person didn't see then.
  const [asking, setAsking] = useState<{ name: string; blob: Parameters<typeof createAssetEntry>[2]; sites: readonly string[]; was: string | null } | null>(null);
  const waiting = asking !== null && asking.was === id && !p.readOnly ? asking : null;
  useEffect(() => {
    if (asking !== null && waiting === null) setAsking(null);
  }, [asking, waiting]);
  useUnfinished(waiting !== null);
  const latest = useRef(id);
  latest.current = id;
  // Where the focus goes when the question goes away with its buttons.
  const box = useRef<HTMLDivElement>(null);
  const newLayer = useNewLayer();
  const create = async (name: string, blob: Parameters<typeof createAssetEntry>[2], pickedSite: string | null, was: string | null = null) => {
    const target = uploadTarget({
      model: ctx.model,
      candidates: assetTypes,
      mediaType: blob.mediaType,
      place: { from: "reference", site: ctx.site, locale: ctx.locale, required: p.field.required },
      sites,
      sitesLoaded: ready,
      pickedSite,
    });
    if (!target) throw new Error(t("editor.asset.noType"));
    if (target.ask && pickedSite === null) {
      setAsking({ name, blob, sites: target.possibleSites, was: latest.current });
      ctx.announce(t("assets.upload.askSite", { name }));
      return;
    }
    const entry = await createAssetEntry(api, ctx.model, blob, { target, changeset: (await newLayer(ctx.changeset, null, ctx.session.target.entry)).changeset });
    ctx.titles.remember(entry.entry.id, { title: entry.entry.sys.title ?? blob.name, type: target.type, url: entry.entry.sys.address ?? null });
    // The field may have changed while an answered file's entry was made: the newer value stays.
    if (pickedSite === null || latest.current === was) {
      p.onChange({ id: entry.entry.id, type: target.type });
      p.onBlur();
    }
    ctx.announce(t("editor.asset.uploaded", { name }));
  };
  const run = async (name: string, work: () => Promise<void>) => {
    setFailure(null);
    setAsking(null);
    setBusy(name);
    try {
      await work();
    } catch (error) {
      setFailure(describeUpload(error, ctx.model, assetTypes, i18n).message);
    } finally {
      setBusy(null);
    }
  };
  const upload = (picked: File) => {
    ctx.announce(t("editor.asset.uploading", { name: picked.name }));
    return run(picked.name, async () => create(picked.name, (await uploadFile(picked)).blob, null));
  };
  // An asset without a title (an upload nobody described yet) goes by its file's name. The name follows the thumbnail,
  // so the thumbnail itself is decorative (alt="") rather than read twice.
  const name = known?.title ?? file.data?.title ?? file.data?.blob?.name ?? "";
  return (
    <div
      ref={box}
      tabIndex={-1}
      className={`asset-editor${p.appearance === "place" ? " asset-editor-place" : ""}${id ? "" : " asset-editor-empty"}`}
      id={p.id}
      aria-describedby={p.describedBy}
      aria-busy={busy !== null}
    >
      {gone ? (
        <div className="asset-chosen asset-gone" data-testid="asset-gone">
          <span className="asset-gone-mark" aria-hidden="true">
            <Icon name={onlyImages ? "image" : "file"} />
          </span>
          <div className="asset-meta">
            <span className="ref-title">{t(gone === "unseen" ? "editor.ref.unseen" : onlyImages ? "editor.asset.deletedPicture" : "editor.asset.deletedFile")}</span>
            {p.readOnly || targetless ? null : <span className="muted">{t("editor.asset.chooseAnother")}</span>}
          </div>
        </div>
      ) : id ? (
        <div className="asset-chosen">
          <Thumbnail blob={file.data?.blob ?? null} alt="" />
          <div className="asset-meta">
            <span className="ref-title">{name || t("entry.untitled")}</span>
            {file.data?.blob ? (
              <span className="muted">
                {[fileFormat(file.data.blob.mediaType, file.data.blob.name), file.data.blob.width && file.data.blob.height ? `${file.data.blob.width}×${file.data.blob.height}` : null].filter(Boolean).join(" · ")}
              </span>
            ) : null}
          </div>
          {file.data && ctx.model.types.get(file.data.entry.type)?.assetKind === "image" ? <PictureText key={file.data.entry.id} picture={file.data.entry} path={p.path} owner={p.owner} field={p.field} readOnly={p.readOnly} /> : null}
        </div>
      ) : p.appearance === "place" ? (
        // Write mode's place for a picture: what it is, large, with the ways to fill it under it.
        <p className="asset-place-label" aria-hidden="true">
          <Icon name="image" />
          {p.label}
        </p>
      ) : (
        <p className="muted">{t("editor.ref.none")}</p>
      )}
      {busy ? (
        <p className="muted" role="status">
          {t("editor.asset.uploading", { name: busy })}
        </p>
      ) : null}
      {failure ? (
        <p className="field-local-error" role="alert">
          {failure}
        </p>
      ) : null}
      {p.readOnly || (targetless && !id) ? null : (
        <div className="buttons">
          {targetless ? null : (
            <>
              <Button size="sm" onPress={() => setOpen(true)} isDisabled={busy !== null}>
                {t("editor.asset.library")}
              </Button>
              <FileButton label={t("editor.asset.upload")} disabled={busy !== null} onFile={(f) => void upload(f)} {...acceptOf(ctx.model, assetTypes)} />
            </>
          )}
          {id ? (
            <Button
              size="sm"
              variant="quiet"
              onPress={() => {
                setAsking(null);
                p.onChange(null);
                p.onBlur();
                if (targetless) ctx.announce(t("editor.list.removed", { name: p.label }));
              }}
            >
              {t("editor.remove")}
            </Button>
          ) : null}
        </div>
      )}
      {waiting ? (
        <SiteQuestion
          possibleSites={waiting.sites}
          count={1}
          name={waiting.name}
          onAnswer={(site) => {
            box.current?.focus();
            void run(waiting.name, () => create(waiting.name, waiting.blob, site, waiting.was));
          }}
          onCancel={() => {
            box.current?.focus();
            setAsking(null);
          }}
        />
      ) : null}
      {targetless ? null : (
        <AssetPicker
          isOpen={open}
          onOpenChange={setOpen}
          types={assetTypes}
          model={ctx.model}
          changeset={ctx.changeset}
          place={{ from: "reference", site: ctx.site, locale: ctx.locale, required: p.field.required }}
          title={t(onlyImages ? "editor.asset.pickPicture" : "editor.asset.pickFile", { label: p.label })}
          readOnly={p.readOnly}
          takenBy={ctx.takenBy ?? null}
          onPick={(entry) => {
            setAsking(null);
            ctx.titles.remember(entry.id, { title: entry.title, type: entry.type, url: entry.url ?? null });
            p.onChange(stub(entry));
            p.onBlur();
          }}
        />
      )}
    </div>
  );
}

/** An asset type's file: large, with the focal point picker for an image (on the stage where the asset is open there), its details, and Replace. */
export function BlobEditor(p: FieldEditorProps) {
  const i18n = useI18n();
  const { t } = i18n;
  const ctx = useForm();
  const [busy, setBusy] = useState<string | null>(null);
  const [failure, setFailure] = useState<string | null>(null);
  // The host fills in a file's facts (media type, size, dimensions) when it stores the value; the form writes only the
  // file and its focal point, so until the host answers, the facts last read for the same file are shown.
  const read = blobOf(p.value);
  const facts = useRef<BlobView | null>(null);
  if (read && read.mediaType !== null) facts.current = read;
  const known = facts.current;
  const blob = read && read.mediaType === null && known && known.sha256 === read.sha256 ? { ...known, name: read.name ?? known.name, focalPoint: read.focalPoint } : read;
  const kind = blob === null ? null : kindOf(blob.mediaType);
  const image = blob !== null && kind === "image" && blob.mediaType !== "image/svg+xml";
  const playable = blob !== null && (kind === "video" || kind === "audio");
  const large = useThumbnail(image ? blob.sha256 : null, blob?.mediaType ?? null, 1080);
  const titleField = ctx.model.types.get(ctx.entryType)?.titleField ?? null;
  const titleValue = useFormValueAt(titleField);
  const decorative = useFormValueAt("decorative") === true;
  const alt = decorative ? "" : typeof titleValue === "string" ? titleValue : "";
  const upload = async (picked: File) => {
    setFailure(null);
    setBusy(picked.name);
    try {
      const stored = await ctx.services.upload(picked);
      p.onChange({ sha256: stored.sha256, name: stored.name });
      p.onBlur();
      ctx.announce(t("editor.asset.uploaded", { name: picked.name }));
    } catch (error) {
      setFailure(describeProblem(error, i18n).message);
    } finally {
      setBusy(null);
    }
  };
  const setFocal = (point: FocalPoint | null) => {
    if (!blob) return;
    p.onChange({ sha256: blob.sha256, ...(blob.name ? { name: blob.name } : {}), ...(point ? { focalPoint: { x: point.x, y: point.y } } : {}) });
  };
  const stage = useContext(FileStageContext);
  const onStage = stage !== null && stage.path === p.path && stage.entry === ctx.session.target.entry ? stage.place : null;
  const shown = !blob ? null : playable ? (
    <MediaPlayer file={{ sha256: blob.sha256, mediaType: blob.mediaType, name: blob.name }} label={alt} />
  ) : image && large.data ? (
    <FocalPointPicker src={large.data} alt={alt} value={blob.focalPoint} readOnly={p.readOnly} onChange={setFocal} onCommit={p.onBlur} describedBy={p.describedBy} />
  ) : (
    <AssetThumb file={blob} alt={alt} width={1080} className="blob-preview" />
  );
  return (
    <div className="asset-editor blob-editor" id={p.id} aria-describedby={p.describedBy} aria-busy={busy !== null} data-testid="blob-editor">
      {onStage ? createPortal(shown ?? <p className="muted">{t("editor.blob.none")}</p>, onStage) : shown}
      {blob ? (
        <>
          <div className="asset-meta blob-meta">
            <span className="ref-title">{blob.name ?? blob.sha256.slice(0, 12)}</span>
            <span className="muted" data-testid="blob-facts">
              {[blob.mediaType, blob.width && blob.height ? `${i18n.number(blob.width)} × ${i18n.number(blob.height)}` : null, blob.size !== null ? sizeText(blob.size, i18n.number) : null]
                .filter(Boolean)
                .join(" · ")}
            </span>
          </div>
        </>
      ) : (
        <p className="muted">{t("editor.blob.none")}</p>
      )}
      {busy ? (
        <p className="muted" role="status">
          {t("editor.asset.uploading", { name: busy })}
        </p>
      ) : null}
      {failure ? (
        <p className="field-local-error" role="alert">
          {failure}
        </p>
      ) : null}
      {p.readOnly ? null : (
        <div className="buttons">
          <FileButton label={blob ? t("editor.blob.replace") : t("editor.asset.upload")} disabled={busy !== null} onFile={(f) => void upload(f)} />
        </div>
      )}
    </div>
  );
}
