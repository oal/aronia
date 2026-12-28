// How a change to an entry's fields reads (the review page, the editor's history and restore): each value rendered by
// its field's kind in the model, with the model's labels in the UI language: rich text as the site renders it, an
// object or a component as its own labelled fields, a component by its type's label and a short summary (its title
// field, else its first text), a reference by its entry's title, and a place inside a value (`seo.title`,
// `sections[k:7Hq2].items`) by its fields' labels. Item keys stay out of the text; they are in each item's tooltip for
// developers. Holds no rule: it only shows what entries.diff and changesets.diff report.
import type { JsonValue } from "@aronia-cms/client";
import type { BlockNode, ComponentLike, ComponentNode, Mark, RichText as RichTextValue, TableCellNode, TableHeaderNode, TableNode, TableRowNode } from "@aronia-cms/richtext";
import { createContext, createElement, Fragment, useContext, useMemo, type ReactNode } from "react";
import { useQuery } from "@tanstack/react-query";
import { useApp } from "../app.js";
import { AssetThumb } from "./assets.js";
import { LinkNote, ReviewLink, ReviewText } from "./ReviewText.js";
import {
  canonical,
  diffComponents,
  diffRichText,
  humanizeKey,
  isComponentItem,
  isObject,
  isReference,
  isRichText,
  linkKey,
  linkOf,
  referencedIds,
  type InlineSpan,
  type ListItemDiff,
  type RichBlock,
  type RichTextRow,
  type TableCellDiff,
  type TableRowDiff,
  type ComponentRow,
  type FieldChanges as FieldChangesValue,
  type ItemChanges,
  type JsonObject,
  type OrderChange,
  type OrderItem,
} from "../model/diff.js";
import { addressWithHost, entryAddress, linkRuns, unnamed, visibleAddress } from "../model/links.js";
import { enumLabel, fieldLabel, typeLabel, type FieldDef, type FieldOwner, type FormModel } from "../model/form.js";
import { parsePath } from "../model/patch.js";
import { useI18n, type I18n } from "../i18n/i18n.js";
import { richTextChangeKey } from "../model/changes.js";
import { builtInLabel } from "./fieldLabels.js";
import { sizeText } from "../model/assets.js";

/** What a referenced entry is called; `failed` when reading it failed, so nothing is known of it. */
export interface EntryTitle {
  title: string | null;
  type: string | null;
  url?: string | null;
  failed?: boolean;
}

/** Entries referenced in a diff, by id: their title, type and address, or null for one the reviewer can't read. */
export type Titles = ReadonlyMap<string, EntryTitle | null>;

// ---- The model: where a path's fields are defined, and what they are called.

/** Where fields are looked up: an entry or component type, or a plain object type (with the field it is used under). */
type Scope = { type: string } | { object: string; usedIn: string | null };

function ownerOf(scope: Scope): FieldOwner {
  return "type" in scope ? { type: scope.type } : { object: scope.object, usedIn: scope.usedIn };
}

function fieldsOf(model: FormModel, scope: Scope | null): readonly FieldDef[] {
  if (scope === null) return [];
  return "type" in scope ? (model.types.get(scope.type)?.fields ?? []) : (model.objects.get(scope.object)?.fields ?? []);
}

function defIn(model: FormModel, scope: Scope | null, key: string): FieldDef | null {
  return fieldsOf(model, scope).find((f) => f.key === key) ?? null;
}

/** A field's label (the catalog's for the built-in ones every page has, else the model's, else its key made readable). */
function labelOf(model: FormModel, scope: Scope | null, key: string, t: I18n["t"]): string {
  const def = defIn(model, scope, key);
  const builtIn = builtInLabel(t);
  if (def && scope) return fieldLabel(model, ownerOf(scope), def, builtIn);
  return builtIn(key) ?? humanizeKey(key);
}

/** A plain object field's scope, with the field it is used under (for its translations: `{type}.{field}.{sub}`). */
function objectOf(def: FieldDef, owner: Scope | null): Scope {
  const usedIn = owner === null ? null : "type" in owner ? `${owner.type}.${def.key}` : owner.usedIn ? `${owner.usedIn}.${def.key}` : null;
  return { object: def.object ?? "", usedIn };
}

/** The scope inside a value of a field: an object's fields, a component's (by its type), or none. */
function scopeInside(def: FieldDef | null, value: JsonValue | undefined, owner: Scope | null): Scope | null {
  if (def === null) return isComponentItem(value) ? { type: value.type } : null;
  if ((def.kind === "object" || def.kind === "objects") && def.object) return objectOf(def, owner);
  if (def.kind === "component" || def.kind === "components") {
    if (isComponentItem(value)) return { type: value.type };
    // Without the item at hand: the one type the field allows.
    return def.components.length === 1 ? { type: def.components[0]! } : null;
  }
  return null;
}

/** A path described: its words (`Sections › Hero › Headline`), and the field it ends at with the scope it is in. */
interface Described {
  label: string;
  /** The label below the top-level field (inside its group, whose heading names that field). */
  inner: string;
  def: FieldDef | null;
  scope: Scope | null;
}

/**
 * A path in words, from a scope: each field by its label, an item of a component list by its type's label (when the
 * item's type is known: from `types`, the items a diff shows, or the only type the list allows, or the one allowed
 * type that has the next field). Keys never appear.
 */
function describe(model: FormModel, root: Scope | null, path: string, t: I18n["t"], types: ReadonlyMap<string, string | null> = new Map()): Described {
  const words: string[] = [];
  let scope: Scope | null = root;
  let def: FieldDef | null = null;
  let defScope: Scope | null = root;
  let prefix = "";
  const segments = parsePath(path);
  segments.forEach((step, i) => {
    if ("key" in step) {
      prefix += `[k:${step.key}]`;
      const known = types.get(prefix);
      if (def && (def.kind === "objects" || def.kind === "object") && def.object) scope = objectOf(def, defScope);
      else {
        const next = segments[i + 1];
        const candidates = def?.components ?? [];
        const type = known ?? (candidates.length === 1 ? candidates[0]! : candidates.find((c) => next && "field" in next && defIn(model, { type: c }, next.field) !== null) ?? null);
        scope = type ? { type } : null;
        if (type && known) words.push(typeLabel(model, type));
      }
      return;
    }
    words.push(labelOf(model, scope, step.field, t));
    prefix = prefix.length === 0 ? step.field : `${prefix}.${step.field}`;
    def = defIn(model, scope, step.field);
    defScope = scope;
    if (def?.kind === "object" && def.object) scope = objectOf(def, defScope);
    else if (def?.kind === "component") {
      const type = types.get(prefix) ?? (def.components.length === 1 ? def.components[0]! : null);
      scope = type ? { type } : null;
    } else if (def?.kind !== "objects" && def?.kind !== "components") scope = null;
  });
  return { label: words.join(" › "), inner: words.slice(1).join(" › "), def, scope: defScope };
}

/** A component's (or plain object item's) short summary: its type's title field, else its first non-empty text. */
function summaryOf(model: FormModel, scope: Scope | null, fields: JsonValue | undefined): string | null {
  if (!isObject(fields)) return null;
  const defs = fieldsOf(model, scope);
  const titleField = scope && "type" in scope ? model.types.get(scope.type)?.titleField : null;
  const candidates = [...(titleField ? [titleField] : []), ...defs.filter((d) => d.kind === "text" || d.kind === "slug").map((d) => d.key), ...(defs.length === 0 ? Object.keys(fields) : [])];
  for (const key of candidates) {
    const value = fields[key];
    if (typeof value === "string" && value.trim().length > 0) return value.length > 80 ? `${value.slice(0, 79)}…` : value;
  }
  return null;
}

/** The shared component's entry an item points at, if it is one. */
function sharedRef(item: JsonObject): string | null {
  const sys = item["sys"];
  if (isObject(sys) && typeof sys["ref"] === "string") return sys["ref"];
  return typeof item["ref"] === "string" ? item["ref"] : null;
}

// ---- Values.

/** Where a diff's asset references are read from (for their file's thumbnail): the changeset and the part's locale. */
export const DiffReads = createContext<{ changeset: string | null; locale: string | null }>({ changeset: null, locale: null });

/** The change a rendered part is in and the current change being reviewed (the review marks and scrolls to it). */
export const DiffChanges = createContext<DiffPlace | null>(null);

export interface DiffPlace {
  part: number;
  current: string | null;
  /** The entry is new: its values show as they are, since nothing in it is marked against another version. */
  created?: boolean;
  /** The changes new since an earlier review, which are marked. */
  since?: ReadonlySet<string>;
}

type ChangeAttrs = { "data-change-key"?: string; "data-change-current"?: "true"; "data-change-since"?: "true" };
function changeAttrs(key: string | undefined, ctx: DiffPlace | null): ChangeAttrs {
  if (key === undefined) return {};
  return { "data-change-key": key, ...(ctx?.current === key ? { "data-change-current": "true" as const } : {}), ...(ctx?.since?.has(key) ? { "data-change-since": "true" as const } : {}) };
}

/** Beside a field's or a component's name: something in it is new since the earlier review. */
function SinceMark({ path }: { path: string }) {
  const { t } = useI18n();
  const ctx = useContext(DiffChanges);
  const key = `p${ctx?.part}:${path}`;
  if (!ctx?.since || ![...ctx.since].some((k) => k === key || (k.startsWith(key) && /^[:.[#]/.test(k.slice(key.length))))) return null;
  return <span className="badge badge-since">{t("since.mark")}</span>;
}

/** A blob value's file, as a thumbnail reads it. */
function fileOf(value: JsonValue | undefined): { sha256: string; mediaType: string | null; name: string | null; size: number | null; focalPoint: { x: number; y: number } | null } | null {
  if (!isObject(value) || typeof value["sha256"] !== "string") return null;
  const focal = value["focalPoint"];
  return {
    sha256: value["sha256"],
    mediaType: typeof value["mediaType"] === "string" ? value["mediaType"] : null,
    name: typeof value["name"] === "string" ? value["name"] : null,
    size: typeof value["size"] === "number" ? value["size"] : null,
    focalPoint: isObject(focal) && typeof focal["x"] === "number" && typeof focal["y"] === "number" ? { x: focal["x"], y: focal["y"] } : null,
  };
}

/**
 * A reference to an asset: a small thumbnail of its file (read through the Authoring API, so restricted and unpublished
 * assets show too) with its title, file name and size. Without a readable file, the reference as a title.
 */
function AssetValue({ value, titles, model }: { value: JsonObject & { id: string }; titles: Titles; model: FormModel }) {
  const i18n = useI18n();
  const { api } = useApp();
  const reads = useContext(DiffReads);
  const asset = useQuery({
    queryKey: ["diff-asset", value.id, reads.locale, reads.changeset],
    staleTime: 60_000,
    retry: false,
    queryFn: async () => {
      const get = (changeset: string | null) => api.call("entries.get", { entry: value.id, locale: reads.locale, ...(changeset ? { changeset } : {}) });
      // A published changeset's id reads nothing more than today's asset; fall back to it.
      const entry = await get(reads.changeset).catch(() => get(null));
      return Object.values(entry.fields).map(fileOf).find((f) => f !== null) ?? null;
    },
  });
  const file = asset.data ?? null;
  return (
    <span className="diff-asset" data-testid="diff-asset">
      <AssetThumb file={file} alt="" width={256} className="diff-thumb" />
      <span className="diff-asset-meta">
        <ReferenceValue value={value} titles={titles} model={model} />
        {file ? <span className="muted">{[file.name, file.size !== null ? sizeText(file.size, i18n.number) : null].filter(Boolean).join(" · ")}</span> : null}
      </span>
    </span>
  );
}

/** What a reference reads as its title: the loaded title, the stub's, else untitled or what couldn't be read. */
function referenceTitleOf(value: JsonValue, titles: Titles, t: I18n["t"]): string | null {
  if (!isReference(value)) return null;
  const known = titles.get(value.id);
  const stubTitle = isObject(value["sys"]) && typeof value["sys"]["title"] === "string" ? value["sys"]["title"] : null;
  return known?.title ?? stubTitle ?? (known === undefined ? "…" : known && !known.failed ? t("entry.untitled") : `(${t(unnamed(known))})`);
}

/** Where a reference goes: its entry's address, else its id. */
function referenceAddressOfId(id: string, titles: Titles): string {
  const known = titles.get(id);
  return visibleAddress(known?.url ?? id);
}

/**
 * Entries referenced anywhere on either side of a change whose titles read the same: each gets its address, or its id
 * when it has none or two of them share one, so every occurrence on either side can be told apart. Computed for the
 * whole field change, not for pairs of values, so insertions, removals and reorders are told apart too.
 */
function ambiguousReferences(values: readonly (JsonValue | undefined | null)[], titles: Titles, t: I18n["t"]): ReadonlyMap<string, string> {
  const ids = new Set<string>();
  for (const value of values) if (value !== undefined && value !== null) referencedIds(value, ids);
  if (ids.size < 2) return new Map();
  const byTitle = new Map<string, string[]>();
  for (const id of ids) {
    // Not loaded yet: nothing says that two of these share a title.
    if (!titles.has(id)) continue;
    const title = referenceTitleOf({ id } as JsonValue, titles, t);
    if (title === null) continue;
    const group = byTitle.get(title);
    if (group) group.push(id);
    else byTitle.set(title, [id]);
  }
  const out = new Map<string, string>();
  for (const group of byTitle.values()) {
    if (group.length < 2) continue;
    const addresses = new Map(group.map((id) => [id, referenceAddressOfId(id, titles)]));
    for (const id of group) {
      const address = addresses.get(id)!;
      const shared = [...addresses].some(([other, theirs]) => other !== id && theirs === address);
      out.set(id, shared ? id : address);
    }
  }
  return out;
}

/** The addresses to show for this change's references, by entry id, down the tree; null outside a change. */
const AmbiguousReferences = createContext<ReadonlyMap<string, string> | null>(null);

/** The addresses to show for these values' references, by entry id: the same rule as a change's own. */
export function ReferenceAddresses({ values, titles, children }: { values: readonly (JsonValue | undefined | null)[]; titles: Titles; children: ReactNode }) {
  const { t } = useI18n();
  const addresses = useMemo(() => ambiguousReferences(values, titles, t), [values, titles, t]);
  return <AmbiguousReferences.Provider value={addresses}>{children}</AmbiguousReferences.Provider>;
}

/** The addresses to show for this change's references, by entry id; null outside one. */
export function useReferenceAddresses(): ReadonlyMap<string, string> | null {
  return useContext(AmbiguousReferences);
}

/** The outermost one decides: a value inside a field's change is told apart from everything else that changes in the field. */
function ReferenceChanges({ values, titles, children }: { values: readonly (JsonValue | undefined | null)[]; titles: Titles; children: ReactNode }) {
  const { t } = useI18n();
  if (useContext(AmbiguousReferences) !== null) return <>{children}</>;
  return <AmbiguousReferences.Provider value={ambiguousReferences(values, titles, t)}>{children}</AmbiguousReferences.Provider>;
}

export function ReferenceValue({ value, titles, model }: { value: JsonValue; titles: Titles; model?: FormModel | undefined }) {
  const { t } = useI18n();
  const addresses = useContext(AmbiguousReferences);
  if (!isReference(value)) return <ValueView value={value} def={null} scope={null} model={model ?? EMPTY_MODEL} titles={titles} />;
  const known = titles.get(value.id);
  const type = known?.type ?? (typeof value["type"] === "string" ? value["type"] : null);
  const address = addresses?.get(value.id);
  return (
    <span className="reference" title={value.id}>
      <bdi>{referenceTitleOf(value, titles, t)}</bdi>
      {type ? <span className="muted"> {model ? typeLabel(model, type) : type}</span> : null}
      {address ? <span className="reference-address"> ({address})</span> : null}
    </span>
  );
}

const EMPTY_MODEL: FormModel = { types: new Map(), objects: new Map(), enums: new Map(), labels: {} };

/** A JSON value shown as it is (a `json` field's, or one the model doesn't describe and isn't shaped like anything known). */
export function JsonView({ value }: { value: JsonValue | undefined }) {
  const { t } = useI18n();
  if (value === null || value === undefined) return <span className="muted">{t("diff.empty")}</span>;
  if (typeof value === "string") return <span className="text-value">{value}</span>;
  if (typeof value === "number" || typeof value === "boolean") return <code>{String(value)}</code>;
  return <pre className="json">{JSON.stringify(value, null, 2)}</pre>;
}

/** A plain object's or a component's fields, each labelled and shown by its kind, in the model's order. */
function FieldList({ fields, scope, model, titles }: { fields: JsonObject; scope: Scope | null; model: FormModel; titles: Titles }) {
  const { t } = useI18n();
  const defs = fieldsOf(model, scope);
  const known = defs.filter((d) => d.key in fields && !d.hidden);
  const rest = Object.keys(fields).filter((k) => !defs.some((d) => d.key === k));
  if (known.length === 0 && rest.length === 0) return null;
  return (
    <dl className="component-fields">
      {known.map((d) => (
        <div key={d.key}>
          <dt>{labelOf(model, scope, d.key, t)}</dt>
          <dd>
            <ValueView value={fields[d.key]} def={d} scope={scopeInside(d, fields[d.key], scope)} model={model} titles={titles} />
          </dd>
        </div>
      ))}
      {rest.map((k) => (
        <div key={k}>
          <dt>{labelOf(model, null, k, t)}</dt>
          <dd>
            <ValueView value={fields[k]} def={null} scope={null} model={model} titles={titles} />
          </dd>
        </div>
      ))}
    </dl>
  );
}

/**
 * A component as a reader sees it: its type's label and summary in the heading (the key in its tooltip), a shared one
 * by the entry it comes from, then its own fields, labelled.
 */
export function ComponentBox({ item, model, titles, label, bare = false }: { item: JsonValue | undefined; model: FormModel; titles: Titles; label?: string | undefined; bare?: boolean }) {
  const { t } = useI18n();
  const addresses = useContext(AmbiguousReferences);
  if (!isObject(item)) return <JsonView value={item ?? null} />;
  const type = typeof item["type"] === "string" ? item["type"] : typeof item["componentType"] === "string" ? item["componentType"] : null;
  const key = typeof item["key"] === "string" ? item["key"] : null;
  const scope: Scope | null = type ? { type } : null;
  const fields = item["fields"];
  const shared = sharedRef(item);
  const summary = summaryOf(model, scope, fields);
  const sharedTitle = shared ? (titles.get(shared)?.title ?? null) : null;
  const sharedAddress = shared ? addresses?.get(shared) : undefined;
  return (
    <div className="component-box">
      {bare ? null : (
        <p className="component-head" title={key ? t("diff.key", { key }) : undefined}>
          <strong>{label ?? (type ? typeLabel(model, type) : t("diff.item"))}</strong>
          {summary ? <span className="component-summary"> {summary}</span> : null}
          {shared ? (
            <span className="muted">
              {" "}· {sharedTitle ? t("diff.sharedFrom", { title: sharedTitle }) : t("diff.shared")}
              {sharedAddress ? <span className="reference-address"> ({sharedAddress})</span> : null}
            </span>
          ) : null}
        </p>
      )}
      {isObject(fields) ? <FieldList fields={fields} scope={scope} model={model} titles={titles} /> : null}
    </div>
  );
}

/** Whether a value is a blob field's file (`{ sha256, name, size, … }`). */
function isBlobValue(value: JsonValue | undefined): value is JsonObject {
  return isObject(value) && typeof value["sha256"] === "string";
}

/**
 * A file (a blob field's value) in words: its name, size, dimensions, duration, media type and focal point, labelled in
 * the UI language; the file's fingerprint shortened (the whole one in its tooltip), since two files with one name differ
 * only there.
 */
function BlobView({ value }: { value: JsonObject }) {
  const i18n = useI18n();
  const { t } = i18n;
  const text = (key: string) => (typeof value[key] === "string" ? (value[key] as string) : null);
  const num = (key: string) => (typeof value[key] === "number" ? (value[key] as number) : null);
  const focal = isObject(value["focalPoint"]) ? value["focalPoint"] : null;
  const rows: { key: string; label: string; value: React.ReactNode }[] = [];
  const name = text("name");
  if (name) rows.push({ key: "name", label: t("diff.file.name"), value: name });
  const size = num("size");
  if (size !== null) rows.push({ key: "size", label: t("diff.file.size"), value: sizeText(size, i18n.number) });
  const width = num("width");
  const height = num("height");
  if (width !== null) rows.push({ key: "width", label: t("diff.file.width"), value: t("diff.file.pixels", { count: width }) });
  if (height !== null) rows.push({ key: "height", label: t("diff.file.height"), value: t("diff.file.pixels", { count: height }) });
  const duration = num("duration");
  if (duration !== null) rows.push({ key: "duration", label: t("diff.file.duration"), value: t("diff.file.seconds", { seconds: i18n.number(Math.round(duration * 10) / 10) }) });
  const mediaType = text("mediaType");
  if (mediaType) rows.push({ key: "mediaType", label: t("diff.file.mediaType"), value: mediaType });
  if (focal && typeof focal["x"] === "number" && typeof focal["y"] === "number") {
    rows.push({
      key: "focalPoint",
      label: t("diff.file.focalPoint"),
      value: t("diff.file.focalValue", { x: i18n.number(Math.round(focal["x"] * 100)), y: i18n.number(Math.round(focal["y"] * 100)) }),
    });
  }
  const sha256 = text("sha256") ?? "";
  rows.push({ key: "sha256", label: t("diff.file.fingerprint"), value: <code title={sha256}>{sha256.slice(0, 8)}</code> });
  const file = fileOf(value);
  return (
    <div className="diff-file">
      <AssetThumb file={file} alt="" width={256} className="diff-thumb" />
      <dl className="component-fields file-facts">
      {rows.map((row) => (
        <div key={row.key}>
          <dt>{row.label}</dt>
          <dd>{row.value}</dd>
        </div>
      ))}
      </dl>
    </div>
  );
}

/** One value, shown by its field's kind (or, without a field, by its shape). */
export function ValueView({ value, def, scope, model, titles }: { value: JsonValue | undefined; def: FieldDef | null; scope: Scope | null; model: FormModel; titles: Titles }) {
  const { t, dateTime } = useI18n();
  if (value === null || value === undefined) return <span className="muted">{t("diff.empty")}</span>;
  const kind = def?.kind ?? null;
  if (kind === "json") return <JsonView value={value} />;
  // A moment in the reader's own zone, with the stored value in the tooltip.
  if (kind === "instant" && typeof value === "string" && !Number.isNaN(Date.parse(value))) {
    return (
      <time className="text-value" dateTime={value} title={value}>
        {dateTime(value)}
      </time>
    );
  }
  if ((kind === "blob" || kind === null) && isBlobValue(value)) return <BlobView value={value} />;
  if (kind === "richText" || (kind === null && isRichText(value))) {
    return isRichText(value) ? (
      <div className="rich-text">
        <ReviewText value={value as unknown as RichTextValue} titles={titles} />
      </div>
    ) : (
      <JsonView value={value} />
    );
  }
  if (kind === "enum" && typeof value === "string") return <span className="text-value">{enumLabel(model, def?.enum ?? "", value)}</span>;
  if (kind === "boolean" && typeof value === "boolean") return <span className="text-value">{t(value ? "diff.yes" : "diff.no")}</span>;
  if (typeof value === "string" || typeof value === "number" || typeof value === "boolean") return <JsonView value={value} />;
  if (isReference(value)) {
    const type = titles.get(value.id)?.type ?? (typeof value["type"] === "string" ? value["type"] : null);
    if (kind === "asset" || (type !== null && (model.types.get(type)?.assetKind ?? null) !== null)) return <AssetValue value={value} titles={titles} model={model} />;
    return <ReferenceValue value={value} titles={titles} model={model} />;
  }
  if (kind === "link" && isObject(value)) {
    if (value["kind"] === "external" && typeof value["href"] === "string") return <span className="text-value">{addressWithHost(value["href"])}</span>;
    if (value["kind"] === "internal" && isReference(value["ref"])) {
      return (
        <span>
          <ReferenceValue value={value["ref"]} titles={titles} model={model} />{" "}
          <span className="link-note">({entryAddress(value["ref"], value["query"], value["anchor"], titles)})</span>
        </span>
      );
    }
  }
  if (Array.isArray(value)) {
    if (value.length === 0) return <span className="muted">{t("diff.none")}</span>;
    return (
      <ul className="value-list">
        {value.map((item, i) => (
          <li key={isObject(item) && typeof item["key"] === "string" ? item["key"] : i}>
            {isComponentItem(item) || kind === "components" ? (
              <ComponentBox item={item} model={model} titles={titles} />
            ) : kind === "objects" && isObject(item) ? (
              <ObjectItem item={item} scope={scope} model={model} titles={titles} />
            ) : (
              <ValueView value={item} def={def?.item ? { ...def, kind: def.item.kind, enum: def.item.enum } : null} scope={null} model={model} titles={titles} />
            )}
          </li>
        ))}
      </ul>
    );
  }
  if (isComponentItem(value) || kind === "component") return <ComponentBox item={value} model={model} titles={titles} />;
  return <FieldList fields={value} scope={scope} model={model} titles={titles} />;
}

/** An item of a list of plain objects: its summary in the heading (the key in the tooltip), then its fields. */
function ObjectItem({ item, scope, model, titles, label, bare = false }: { item: JsonObject; scope: Scope | null; model: FormModel; titles: Titles; label?: string | undefined; bare?: boolean }) {
  const { t } = useI18n();
  const key = typeof item["key"] === "string" ? item["key"] : null;
  const fields = isObject(item["fields"]) ? item["fields"] : Object.fromEntries(Object.entries(item).filter(([k]) => k !== "key"));
  const summary = summaryOf(model, scope, fields);
  return (
    <div className="component-box">
      {bare ? null : (
        <p className="component-head" title={key ? t("diff.key", { key }) : undefined}>
          <strong>{label ?? t("diff.item")}</strong>
          {summary ? <span className="component-summary"> {summary}</span> : null}
        </p>
      )}
      <FieldList fields={fields} scope={scope} model={model} titles={titles} />
    </div>
  );
}

/** A block shown whole (in a run of unchanged ones, or removed or added): a component by its fields, text as the site renders it. */
function WholeBlock({ block, model, titles }: { block: RichBlock; model: FormModel; titles: Titles }) {
  if (block.type === "component") {
    const node = block as ComponentNode<ComponentLike>;
    return <ComponentBox item={node.attrs as unknown as JsonValue} model={model} titles={titles} />;
  }
  return <ReviewText value={{ type: "doc", attrs: { schemaVersion: 1 }, content: [block as BlockNode] }} titles={titles} />;
}

/** Text with its marks, as the review page renders them (where a link goes is said after it, by InlineSpans). */
function marked(text: React.ReactNode, marks: readonly Mark[]): React.ReactNode {
  let out = text;
  for (const mark of [...marks].reverse()) {
    switch (mark.type) {
      case "bold":
        out = <strong>{out}</strong>;
        break;
      case "italic":
        out = <em>{out}</em>;
        break;
      case "underline":
        out = <u>{out}</u>;
        break;
      case "strike":
        out = <s>{out}</s>;
        break;
      case "code":
        out = <code>{out}</code>;
        break;
      case "subscript":
        out = <sub>{out}</sub>;
        break;
      case "superscript":
        out = <sup>{out}</sup>;
        break;
      case "link":
        out = <ReviewLink mark={mark}>{out}</ReviewLink>;
        break;
    }
  }
  return out;
}

/** Text of one span, with a changed code block's newlines shown as ↵ (keeping the newline itself). */
function spanText(text: string, marks: readonly Mark[], code: boolean, t: I18n["t"]): React.ReactNode {
  if (!code || !text.includes("\n")) return marked(text, marks);
  const pieces = text.split("\n");
  return pieces.map((piece, i) => (
    <Fragment key={i}>
      {piece.length > 0 ? marked(piece, marks) : null}
      {i < pieces.length - 1 ? (
        <>
          <span className="diff-break-marker">
            <span aria-hidden="true">↵</span>
            <span className="visually-hidden">{t("diff.lineBreak")}</span>
          </span>
          {"\n"}
        </>
      ) : null}
    </Fragment>
  ));
}

/** A formatting mark's name in the UI language. */
function markLabel(type: string, t: I18n["t"]): string {
  switch (type) {
    case "bold":
      return t("rt.bold");
    case "italic":
      return t("rt.italic");
    case "underline":
      return t("rt.underline");
    case "strike":
      return t("rt.strike");
    case "code":
      return t("rt.code");
    case "subscript":
      return t("rt.subscript");
    case "superscript":
      return t("rt.superscript");
    default:
      return type;
  }
}

/** Marks added, removed or with changed settings between two sets of formatting marks (a link is named separately). */
function formattingMarkChanges(before: readonly Mark[], after: readonly Mark[]): { added: string[]; removed: string[]; changed: string[] } {
  const keyOf = (mark: Mark) => `${mark.type}:${canonical(mark as unknown as JsonValue)}`;
  const byType = (marks: readonly Mark[]) => {
    const map = new Map<string, string[]>();
    for (const mark of marks) {
      if (mark.type === "link") continue;
      const key = keyOf(mark);
      const list = map.get(mark.type);
      if (list) {
        if (!list.includes(key)) list.push(key);
      } else map.set(mark.type, [key]);
    }
    for (const list of map.values()) list.sort();
    return map;
  };
  const a = byType(before);
  const b = byType(after);
  const added: string[] = [];
  const removed: string[] = [];
  const changed: string[] = [];
  for (const [type, keys] of b) {
    const old = a.get(type);
    if (!old) {
      if (!added.includes(type)) added.push(type);
    } else if (old.join("\u0001") !== keys.join("\u0001")) {
      if (!changed.includes(type)) changed.push(type);
    }
  }
  for (const type of a.keys()) if (!b.has(type) && !removed.includes(type)) removed.push(type);
  return { added, removed, changed };
}

function formattingChangeKey(span: InlineSpan): string {
  const marks = formattingMarkChanges(span.beforeMarks ?? [], span.marks);
  return JSON.stringify([marks.added, marks.changed, marks.removed]);
}

interface LinkChange {
  before: string;
  after: string;
}

function linkChangeParts(span: InlineSpan): LinkChange | null {
  if (!span.changes?.includes("link")) return null;
  return { before: linkKey(linkOf(span.beforeMarks ?? [])), after: linkKey(linkOf(span.marks)) };
}

/** Whether a span belongs to a changed link's run: the changed words and any words inserted or deleted inside it. */
function belongsToLinkChange(span: InlineSpan, pair: LinkChange): boolean {
  const own = linkChangeParts(span);
  if (own) return own.before === pair.before && own.after === pair.after;
  if (span.op === "same") return false;
  const mark = linkOf(span.marks);
  if (!mark) return false;
  const key = linkKey(mark);
  return key === pair.before || key === pair.after;
}

/** The changed span that ends each contiguous changed-link run, so a link says its note once, after its words. */
function linkChangeEnds(spans: readonly InlineSpan[]): ReadonlyMap<number, InlineSpan> {
  const ends = new Map<number, InlineSpan>();
  let i = 0;
  while (i < spans.length) {
    const pair = linkChangeParts(spans[i]!);
    if (!pair) {
      i++;
      continue;
    }
    let start = i;
    let end = i;
    while (start > 0 && belongsToLinkChange(spans[start - 1]!, pair)) start--;
    while (end + 1 < spans.length && belongsToLinkChange(spans[end + 1]!, pair)) end++;
    ends.set(end, spans[i]!);
    i = end + 1;
  }
  return ends;
}

/** Which formatting marks changed on a kept span, in words. */
function FormattingNote({ span }: { span: InlineSpan }) {
  const i18n = useI18n();
  const { t } = i18n;
  const marks = formattingMarkChanges(span.beforeMarks ?? [], span.marks);
  const described = [
    ...marks.added.map((type) => t("diff.markAdded", { mark: markLabel(type, t) })),
    ...marks.changed.map((type) => t("diff.markChanged", { mark: markLabel(type, t) })),
    ...marks.removed.map((type) => t("diff.markRemoved", { mark: markLabel(type, t) })),
  ];
  const text = described.length > 0 ? t("diff.formattingMarks", { marks: i18n.list(described) }) : t("diff.formattingChanged");
  return (
    <>
      {" "}
      <span className="diff-change-note" data-change="formatting">
        {text}
      </span>
    </>
  );
}

/** Where a kept span's link was added, removed or went before and after, in words. */
function LinkChangeNote({ span, titles }: { span: InlineSpan; titles: Titles }) {
  const i18n = useI18n();
  const before = linkOf(span.beforeMarks ?? []);
  const after = linkOf(span.marks);
  let link: ReactNode = null;
  if (before && after) {
    link = i18n.rich("diff.linkChanged", {
      before: <LinkNote run={{ mark: before, texts: [] }} titles={titles} bare />,
      after: <LinkNote run={{ mark: after, texts: [] }} titles={titles} bare />,
    });
  } else if (after) {
    link = i18n.rich("diff.linkAdded", { where: <LinkNote run={{ mark: after, texts: [] }} titles={titles} bare /> });
  } else if (before) {
    link = i18n.rich("diff.linkRemoved", { where: <LinkNote run={{ mark: before, texts: [] }} titles={titles} bare /> });
  }
  return link ? (
    <>
      {" "}
      <span className="diff-change-note diff-link-change" data-change="link">
        {link}
      </span>
    </>
  ) : null;
}

/** Words kept, inserted or deleted: the inline part of an edited block, table cell or paired list item, with formatting and link changes named and where a link goes beside it. */
function InlineSpans({ spans, titles, code = false }: { spans: readonly InlineSpan[]; titles: Titles; code?: boolean }) {
  const { t } = useI18n();
  const links = linkRuns(spans);
  const sameFormatting = (a: InlineSpan | undefined, b: InlineSpan | undefined) =>
    a !== undefined && b !== undefined && a.op === "same" && b.op === "same" && a.changes?.includes("formatting") && b.changes?.includes("formatting") && formattingChangeKey(a) === formattingChangeKey(b);
  const linkEnds = linkChangeEnds(spans);
  const rendered = spans.map((span, i) => {
    // A changed link's run can end in any span: words kept, inserted or deleted, or a line break.
    const linkSpan = linkEnds.get(i);
    const linkNote = linkSpan ? <LinkChangeNote span={linkSpan} titles={titles} /> : null;
    if (span.hardBreak) {
      if (span.op === "same")
        return (
          <Fragment key={i}>
            {linkNote}
            <br />
          </Fragment>
        );
      const Tag = span.op === "ins" ? "ins" : "del";
      return (
        <Fragment key={i}>
          {linkNote}
          <Tag data-mark={t(span.op === "ins" ? "diff.inserted" : "diff.deleted")} className="diff-break">
            <span aria-hidden="true">↵</span>
            <span className="visually-hidden">{t("diff.lineBreak")}</span>
          </Tag>
        </Fragment>
      );
    }
    const link = links[i];
    const linkChanged = span.op === "same" && (span.changes?.includes("link") ?? false);
    const note = link && !linkChanged ? <LinkNote run={link} titles={titles} /> : null;
    // A link inserted or deleted whole takes its address with it; one with a word changed keeps it beside them.
    let from = i;
    while (link && from > 0 && links[from - 1] === null && linkOf(spans[from - 1]!.marks)) from--;
    const whole = spans.slice(from, i).every((s) => s.op === span.op);
    const after = whole ? null : note;
    const text = spanText(span.text, span.marks, code, t);
    const changed =
      span.changes !== undefined && span.changes.length > 0 ? (
        <span className="diff-mark-change" data-change={span.changes.join(" ")}>
          {text}
        </span>
      ) : (
        text
      );
    const content = (
      <>
        {changed}
        {whole ? note : null}
      </>
    );
    if (span.op === "ins")
      return (
        <Fragment key={i}>
          <ins data-mark={t("diff.inserted")}>{content}</ins>
          {after}
          {linkNote}
        </Fragment>
      );
    const showFormatting = span.op === "same" && span.changes?.includes("formatting") && !sameFormatting(span, spans[i + 1]);
    if (span.op === "del")
      return (
        <Fragment key={i}>
          <del data-mark={t("diff.deleted")}>{content}</del>
          {after}
          {linkNote}
        </Fragment>
      );
    return (
      <Fragment key={i}>
        {content}
        {after}
        {showFormatting ? <FormattingNote span={span} /> : null}
        {linkNote}
      </Fragment>
    );
  });
  return <>{rendered}</>;
}

/** A block edited in place: the after side's element (paragraph, heading, code), its words kept, inserted or deleted. */
function EditedBlock({ row, titles, attrs }: { row: Extract<RichTextRow, { kind: "edited" }>; titles: Titles; attrs: ChangeAttrs }) {
  const block = row.after as { type: string; attrs?: { level?: number } };
  if (block.type === "heading") {
    const level = Math.min(6, Math.max(1, block.attrs?.level ?? 2));
    return createElement(`h${level}`, { className: "block block-edited", ...attrs }, <InlineSpans spans={row.spans} titles={titles} />);
  }
  if (block.type === "codeBlock")
    return (
      <pre className="block block-edited" {...attrs}>
        <code>
          <InlineSpans spans={row.spans} titles={titles} code />
        </code>
      </pre>
    );
  return (
    <p className="block block-edited" {...attrs}>
      <InlineSpans spans={row.spans} titles={titles} />
    </p>
  );
}

/** A cell's blocks as the site renders them (a table cell holds blocks, usually a paragraph). */
function CellContent({ cell, model, titles }: { cell: TableHeaderNode | TableCellNode; model: FormModel; titles: Titles }) {
  return (
    <>
      {(cell.content ?? []).map((block, i) => (
        <WholeBlock key={i} block={block} model={model} titles={titles} />
      ))}
    </>
  );
}

function CellTag({ cell, children }: { cell: TableHeaderNode | TableCellNode; children: React.ReactNode }) {
  const attrs = cell.attrs;
  const colSpan = attrs?.colspan && attrs.colspan > 1 ? attrs.colspan : undefined;
  const rowSpan = attrs?.rowspan && attrs.rowspan > 1 ? attrs.rowspan : undefined;
  return cell.type === "tableHeader" ? (
    <th colSpan={colSpan} rowSpan={rowSpan}>{children}</th>
  ) : (
    <td colSpan={colSpan} rowSpan={rowSpan}>{children}</td>
  );
}

function CellDiff({ cell, model, titles }: { cell: TableCellDiff; model: FormModel; titles: Titles }) {
  const { t } = useI18n();
  if (cell.kind === "same" || cell.kind === "edited") {
    return (
      <CellTag cell={cell.after}>
        {cell.kind === "same" ? <CellContent cell={cell.after} model={model} titles={titles} /> : <InlineSpans spans={cell.spans} titles={titles} />}
      </CellTag>
    );
  }
  return (
    <CellTag cell={cell.cell}>
      <span className="visually-hidden">{t(cell.kind === "added" ? "diff.added" : "diff.removed")}</span>
      <CellContent cell={cell.cell} model={model} titles={titles} />
    </CellTag>
  );
}

function WholeRow({ row, model, titles }: { row: TableRowNode; model: FormModel; titles: Titles }) {
  return (
    <>
      {(row.content ?? []).map((cell, i) => (
        <CellTag key={i} cell={cell}>
          <CellContent cell={cell} model={model} titles={titles} />
        </CellTag>
      ))}
    </>
  );
}

/** Rows of a paired table: unchanged rows folded away (the header row always shown), changed rows by cell. */
function TableDiff({ row, model, titles, rowAttrs }: { row: Extract<RichTextRow, { kind: "table" }>; model: FormModel; titles: Titles; rowAttrs: (rowIndex: number) => ChangeAttrs }) {
  const { t } = useI18n();
  const rowColumns = (r: TableRowDiff) => (r.kind === "edited" ? r.cells.length : r.kind === "same" ? r.after.content.length : r.row.content.length);
  const columns = Math.max(...row.rows.map(rowColumns), 1);
  const body: React.ReactNode[] = [];
  let sameRun: TableRowDiff[] = [];
  const flush = () => {
    if (sameRun.length === 0) return;
    body.push(
      <tr key={`fold-${body.length}`} className="diff-table-fold">
        <td colSpan={columns}>{t("diff.unchangedRows", { count: sameRun.length })}</td>
      </tr>,
    );
    sameRun = [];
  };
  row.rows.forEach((r, i) => {
    if (r.kind === "same" && i > 0) {
      sameRun.push(r);
      return;
    }
    flush();
    const key = `row-${i}`;
    if (r.kind === "same") {
      body.push(
        <tr key={key} className="diff-table-row diff-table-same">
          <WholeRow row={r.after} model={model} titles={titles} />
        </tr>,
      );
    } else if (r.kind === "edited") {
      body.push(
        <tr key={key} className="diff-table-row diff-table-edited" {...rowAttrs(i)}>
          {r.cells.map((cell, j) => (
            <CellDiff key={j} cell={cell} model={model} titles={titles} />
          ))}
        </tr>,
      );
    } else if (r.kind === "removed") {
      body.push(
        <tr key={key} className="diff-table-row diff-table-removed" aria-label={t("diff.removed")} {...rowAttrs(i)}>
          <WholeRow row={r.row} model={model} titles={titles} />
        </tr>,
      );
    } else {
      body.push(
        <tr key={key} className="diff-table-row diff-table-added" aria-label={t("diff.added")} {...rowAttrs(i)}>
          <WholeRow row={r.row} model={model} titles={titles} />
        </tr>,
      );
    }
  });
  flush();
  return (
    <div className="diff-table-scroll" role="region" aria-label={t("diff.table")} tabIndex={0} data-testid="diff-table-scroll">
      <table className="diff-table">
        <tbody>{body}</tbody>
      </table>
    </div>
  );
}

/** A list item's blocks as the site renders them. */
function ListItemContent({ item, model, titles }: { item: { content?: readonly unknown[] }; model: FormModel; titles: Titles }) {
  return (
    <>
      {(item.content ?? []).map((block, i) => (
        <WholeBlock key={i} block={block as RichBlock} model={model} titles={titles} />
      ))}
    </>
  );
}

/** A paired list, item by item: unchanged items kept, changed ones word-diffed inside their paragraph, and added or removed items whole. */
function ListDiff({ row, model, titles, attrs }: { row: Extract<RichTextRow, { kind: "list" }>; model: FormModel; titles: Titles; attrs: ChangeAttrs }) {
  const { t } = useI18n();
  const Tag = row.after.type === "orderedList" ? "ol" : "ul";
  const start = row.after.type === "orderedList" ? (row.after as { attrs?: { start?: number } }).attrs?.start : undefined;
  const children = row.items.map((item: ListItemDiff, i) => {
    if (item.kind === "same") return <li key={i}><ListItemContent item={item.after} model={model} titles={titles} /></li>;
    if (item.kind === "edited") return <li key={i}><InlineSpans spans={item.spans} titles={titles} /></li>;
    if (item.kind === "removed") {
      return (
        <li key={i} className="list-item-removed">
          <span className="visually-hidden">{t("diff.removed")}</span>
          <ListItemContent item={item.item} model={model} titles={titles} />
        </li>
      );
    }
    return (
      <li key={i} className="list-item-added">
        <span className="visually-hidden">{t("diff.added")}</span>
        <ListItemContent item={item.item} model={model} titles={titles} />
      </li>
    );
  });
  return (
    <div className="block block-list" {...attrs}>
      {createElement(Tag, typeof start === "number" && start !== 1 ? { start } : null, ...children)}
    </div>
  );
}

/** A run of unchanged blocks, collapsed: how many, opened on demand. */
function SameBlocks({ blocks, model, titles }: { blocks: RichBlock[]; model: FormModel; titles: Titles }) {
  const { t } = useI18n();
  const count = blocks.length;
  return (
    <details className="block-same">
      <summary>{blocks.every((b) => b.type === "paragraph") ? t("diff.unchangedParagraphs", { count }) : t("diff.unchangedBlocks", { count })}</summary>
      {blocks.map((block, i) => (
        <WholeBlock key={i} block={block} model={model} titles={titles} />
      ))}
    </details>
  );
}

/**
 * A rich-text change in one column, as the site would render it: unchanged blocks collapsed, a block edited in place
 * with its inserted and deleted words marked, and blocks added or removed whole.
 */
export function RichTextDiff({ before, after, titles, model, changePath }: { before: JsonValue; after: JsonValue; titles: Titles; model: FormModel; changePath?: string | undefined }) {
  const { t } = useI18n();
  const ctx = useContext(DiffChanges);
  const rows = useMemo(() => diffRichText(before, after), [before, after]);
  const keyOf = (i: number, tableRow?: number) => (ctx === null ? undefined : richTextChangeKey(ctx.part, changePath ?? "", i, tableRow));
  const attrs = (i: number, tableRow?: number) => changeAttrs(keyOf(i, tableRow), ctx);
  if (rows.length === 0) return <p className="muted">{t("diff.empty")}</p>;
  return (
    <div className="rich-diff rich-text">
      {rows.map((row, i) => {
        if (row.kind === "same") return <SameBlocks key={i} blocks={row.blocks} model={model} titles={titles} />;
        if (row.kind === "edited") return <EditedBlock key={i} row={row} titles={titles} attrs={attrs(i)} />;
        if (row.kind === "table") return <TableDiff key={i} row={row} model={model} titles={titles} rowAttrs={(r) => attrs(i, r)} />;
        if (row.kind === "list") return <ListDiff key={i} row={row} model={model} titles={titles} attrs={attrs(i)} />;
        const whole = <WholeBlock block={row.block} model={model} titles={titles} />;
        return (
          <div key={i} className={`block block-${row.kind}`} role="group" aria-label={t(row.kind === "added" ? "diff.added" : "diff.removed")} {...attrs(i)}>
            {row.block.type === "table" ? (
              <div className="diff-table-scroll" role="region" aria-label={t("diff.table")} tabIndex={0} data-testid="diff-table-scroll">
                {whole}
              </div>
            ) : (
              whole
            )}
          </div>
        );
      })}
    </div>
  );
}

const COMPONENT_STATUS = { added: "diff.added", removed: "diff.removed", changed: "diff.changed", moved: "diff.moved", same: "diff.unchanged" } as const;

/** One component of a list written whole: its status, and the component before and after (or as added or removed). */
function ComponentChange({ row, model, titles }: { row: ComponentRow; model: FormModel; titles: Titles }) {
  const { t } = useI18n();
  const item = row.after ?? row.before;
  const summary = summaryOf(model, { type: row.type }, item?.["fields"]);
  return (
    <li className={`component-row component-${row.status}`}>
      <p title={t("diff.key", { key: row.key })}>
        <span className={`badge badge-${row.status}`}>{t(COMPONENT_STATUS[row.status])}</span> <strong>{typeLabel(model, row.type)}</strong>
        {summary ? <span className="component-summary"> {summary}</span> : null}
      </p>
      {row.status === "changed" ? (
        <div className="sides">
          <div className="side side-before">
            <h5>{t("diff.before")}</h5>
            <ComponentBox item={row.before ?? undefined} model={model} titles={titles} />
          </div>
          <div className="side side-after">
            <h5>{t("diff.after")}</h5>
            <ComponentBox item={row.after ?? undefined} model={model} titles={titles} />
          </div>
        </div>
      ) : row.status === "added" || row.status === "removed" ? (
        <ComponentBox item={item ?? undefined} model={model} titles={titles} bare />
      ) : null}
    </li>
  );
}

function Side({ side, value, def, scope, model, titles }: { side: "before" | "after"; value: JsonValue; def: FieldDef | null; scope: Scope | null; model: FormModel; titles: Titles }) {
  const { t } = useI18n();
  return (
    <div className={`side side-${side}`}>
      <h5>{t(side === "before" ? "diff.before" : "diff.after")}</h5>
      <ValueView value={value} def={def} scope={scope} model={model} titles={titles} />
    </div>
  );
}

/** One value's change: rendered rich text, a component list by component, or the values before and after by their kind. */
function ValueDiff({ path, changePath, label, def, scope, before, after, model, titles }: { path: string; changePath?: string | undefined; label: string; def: FieldDef | null; scope: Scope | null; before: JsonValue; after: JsonValue; model: FormModel; titles: Titles }) {
  const { t } = useI18n();
  const ctx = useContext(DiffChanges);
  const unchanged = canonical(before) === canonical(after);
  const richText = def?.kind === "richText" || (def === null && [before, after].every((v) => v === null || isRichText(v)) && [before, after].some(isRichText));
  const components = def?.kind === "components" || (def === null && [before, after].every((v) => v === null || (Array.isArray(v) && v.every(isComponentItem))) && [before, after].some((v) => Array.isArray(v) && v.length > 0));
  const inner = (value: JsonValue) => scopeInside(def, value, scope);
  const keyPath = changePath ?? path;
  const attrs = richText || ctx === null ? {} : changeAttrs(`p${ctx.part}:${keyPath}`, ctx);
  if (ctx?.created && before === null) {
    return (
      <div className="field-diff" data-field={path} data-kind="new" {...changeAttrs(`p${ctx.part}:${keyPath}`, ctx)}>
        <h4 className="field-name">
          {label} <SinceMark path={keyPath} />
        </h4>
        <ValueView value={after} def={def} scope={inner(after)} model={model} titles={titles} />
      </div>
    );
  }
  return (
    <ReferenceChanges values={[before, after]} titles={titles}>
      <div className="field-diff" data-field={path} data-kind={richText ? "richText" : components ? "components" : (def?.kind ?? "other")} {...attrs}>
        <h4 className="field-name">
          {label} {unchanged ? <span className="muted">{t("diff.unchangedField")}</span> : null}
          <SinceMark path={keyPath} />
        </h4>
        {richText ? (
          <RichTextDiff before={before} after={after} titles={titles} model={model} changePath={keyPath} />
        ) : components ? (
          <ul className="component-rows">
            {diffComponents(before, after).map((row) => (
              <ComponentChange key={row.key} row={row} model={model} titles={titles} />
            ))}
          </ul>
        ) : (
          <div className="sides">
            <Side side="before" value={before} def={def} scope={inner(before)} model={model} titles={titles} />
            <Side side="after" value={after} def={def} scope={inner(after)} model={model} titles={titles} />
          </div>
        )}
      </div>
    </ReferenceChanges>
  );
}

/** A top-level field's change, whole: its label from the model and its values by kind. */
export function FieldDiff({ field, type, model, before, after, titles, changePath }: { field: string; type: string; model: FormModel; before: JsonValue; after: JsonValue; titles: Titles; changePath?: string | undefined }) {
  const { t } = useI18n();
  const d = describe(model, { type }, field, t);
  return <ValueDiff path={field} changePath={changePath} label={d.label} def={d.def} scope={d.scope} before={before} after={after} model={model} titles={titles} />;
}

const ITEM_STATUS = { added: "diff.added", removed: "diff.removed", replaced: "diff.replaced", changed: "diff.changed" } as const;

/** One item of a keyed list: added, removed or replaced whole, or the fields that changed inside it. */
function ItemChange({ item, type, model, titles, types }: { item: ItemChanges; type: string; model: FormModel; titles: Titles; types: ReadonlyMap<string, string | null> }) {
  const { t } = useI18n();
  const ctx = useContext(DiffChanges);
  const list = describe(model, { type }, item.list, t, types);
  const objectScope: Scope | null = list.def?.kind === "objects" && list.def.object ? objectOf(list.def, list.scope) : null;
  // An item of a list of plain objects has no type of its own (the change names the component it is in).
  const itemType = objectScope !== null ? null : item.type;
  const scope: Scope | null = itemType !== null ? { type: itemType } : objectScope;
  const typeName = itemType !== null ? typeLabel(model, itemType) : t("diff.item");
  const value = item.status === "removed" ? item.before : item.after;
  const valueFields = isObject(value) ? value["fields"] : undefined;
  // A changed item carries only its changed fields: its summary is its title field's new value, when that changed.
  const titleField = scope && "type" in scope ? model.types.get(scope.type)?.titleField : null;
  const newTitle = titleField ? item.fields.find((c) => c.path === titleField)?.after : undefined;
  const summary =
    summaryOf(model, scope, valueFields ?? (isObject(item.before) ? item.before["fields"] : undefined)) ?? (typeof newTitle === "string" && newTitle.trim().length > 0 ? newTitle : null);
  const status = item.status === "replaced" ? "changed" : item.status;
  const box = (v: JsonValue, bare = false) =>
    itemType !== null || (objectScope === null && isComponentItem(v)) ? (
      <ComponentBox item={v} model={model} titles={titles} bare={bare} />
    ) : isObject(v) ? (
      <ObjectItem item={v} scope={scope} model={model} titles={titles} bare={bare} />
    ) : (
      <JsonView value={v} />
    );
  const wholeAttrs = item.status === "changed" || ctx === null ? {} : changeAttrs(`p${ctx.part}:${item.path}`, ctx);
  return (
    <li className={`component-row component-${status}`} data-item={item.path} {...wholeAttrs}>
      <p title={t("diff.key", { key: item.key })}>
        {ctx?.created && item.status === "added" ? null : <span className={`badge badge-${status}`}>{t(ITEM_STATUS[item.status])}</span>} <strong>{typeName}</strong>
        {summary ? <span className="component-summary"> {summary}</span> : null}
        {list.inner.length > 0 ? <span className="muted"> {t("diff.in", { list: list.inner })}</span> : null}
        {item.status === "changed" ? null : <SinceMark path={item.path} />}
      </p>
      {item.status === "replaced" ? (
        <div className="sides">
          <div className="side side-before">
            <h5>{t("diff.before")}</h5>
            {box(item.before)}
          </div>
          <div className="side side-after">
            <h5>{t("diff.after")}</h5>
            {box(item.after)}
          </div>
        </div>
      ) : item.status === "added" || item.status === "removed" ? (
        box(item.status === "added" ? item.after : item.before, true)
      ) : (
        item.fields.map((change) => {
          const d = describe(model, scope, change.path, t);
          const full = `${item.path}.${change.path}`;
          return <ValueDiff key={change.path} path={change.path} changePath={full} label={d.label} def={d.def} scope={d.scope} before={change.before} after={change.after} model={model} titles={titles} />;
        })
      )}
    </li>
  );
}

const ORDER_STATUS = { moved: "diff.moved", added: "diff.new", removed: "diff.removed" } as const;

/**
 * A keyed list's order before and after, the moved items marked, each item by its type and summary. Nothing moved
 * means an item was inserted somewhere other than the end: the order shows where it landed.
 */
function OrderDiff({ order, type, model, types, values }: { order: OrderChange; type: string; model: FormModel; types: ReadonlyMap<string, string | null>; values: ReadonlyMap<string, JsonValue> }) {
  const { t } = useI18n();
  const ctx = useContext(DiffChanges);
  const list = describe(model, { type }, order.list, t, types);
  const objectScope: Scope | null = list.def?.kind === "objects" && list.def.object ? objectOf(list.def, list.scope) : null;
  // Each item by its type and summary (from the item itself, or its value elsewhere in the diff), else by where it was.
  const position = new Map(order.before.map((i, index) => [i.key, index + 1]));
  const name = (i: OrderItem) => {
    const type = objectScope !== null ? null : i.type;
    const scope: Scope | null = type !== null ? { type } : objectScope;
    const known = values.get(`${order.list}[k:${i.key}]`);
    const fields = isObject(i.value) && isObject(i.value["fields"]) ? i.value["fields"] : isObject(known) ? known["fields"] : undefined;
    const summary = summaryOf(model, scope, fields);
    const at = position.get(i.key);
    return { label: type !== null ? typeLabel(model, type) : t("diff.item"), summary: summary ?? (at !== undefined ? `#${at}` : null) };
  };
  const moved = order.after.some((i) => i.status === "moved");
  const side = (sideName: "before" | "after", items: OrderChange["before"] | OrderChange["after"]) => (
    <div role="group" className={`side side-${sideName}`} aria-label={t(sideName === "before" ? "diff.orderBefore" : "diff.orderAfter")}>
      <h5>{t(sideName === "before" ? "diff.before" : "diff.after")}</h5>
      <ol className="order">
        {items.map((i) => {
          const n = name(i);
          return (
            <li key={i.key} className={`order-${i.status}`} title={t("diff.key", { key: i.key })}>
              {n.label}
              {n.summary ? <span className="component-summary"> {n.summary}</span> : null}{" "}
              {i.status !== "same" ? <span className={`badge badge-${i.status}`}>{t(ORDER_STATUS[i.status])}</span> : null}
            </li>
          );
        })}
      </ol>
    </div>
  );
  return (
    <li className="component-row component-moved" data-order={order.list} {...(ctx === null ? {} : changeAttrs(`p${ctx.part}:${order.list}#order`, ctx))}>
      <p>
        {moved ? <span className="badge badge-moved">{t("diff.reordered")}</span> : <span className="badge badge-added">{t("diff.insertedInPlace")}</span>}
        {list.inner.length > 0 ? <span className="muted"> {list.inner}</span> : null}
      </p>
      <div className="sides">
        {side("before", order.before)}
        {side("after", order.after)}
      </div>
    </li>
  );
}

/**
 * A top-level field's changes as changesets.diff reports them: the field whole (rendered by kind), or per component:
 * each item added, removed, replaced or changed inside, each list's new order, and other nested values by their place.
 */
export function FieldChanges({ group, type, model, titles }: { group: FieldChangesValue; type: string; model: FormModel; titles: Titles }) {
  const { t } = useI18n();
  // Item types the rows know, by item path: a nested list's place reads with its component's type.
  const types = new Map<string, string | null>();
  // Item values the rows carry, by item path: a list's order names its items by them.
  const values = new Map<string, JsonValue>();
  for (const row of group.rows) {
    if (row.kind !== "item") continue;
    types.set(row.item.path, row.item.type);
    const value = row.item.after ?? row.item.before;
    if (value !== null) values.set(row.item.path, value);
  }
  const top = describe(model, { type }, group.field, t);
  if (group.whole !== null && group.rows.length === 0) {
    return <FieldDiff field={group.field} type={type} model={model} before={group.whole.before} after={group.whole.after} titles={titles} />;
  }
  // The ids either side of this field's whole change, for telling equal-title references apart across every row.
  const changedValues: (JsonValue | null | undefined)[] = [];
  if (group.whole !== null) changedValues.push(group.whole.before, group.whole.after);
  for (const row of group.rows) {
    if (row.kind === "item") {
      changedValues.push(row.item.before, row.item.after);
      for (const change of row.item.fields) changedValues.push(change.before, change.after);
    } else if (row.kind === "order") {
      for (const item of [...row.order.before, ...row.order.after]) changedValues.push(item.value);
    } else {
      changedValues.push(row.change.before, row.change.after);
    }
  }
  return (
    <ReferenceChanges values={changedValues} titles={titles}>
    <div className="field-diff" data-field={group.field} data-kind="parts">
      <h4 className="field-name">{top.label}</h4>
      <ul className="component-rows">
        {group.whole !== null ? (
          <li className="component-row">
            <FieldDiff field={group.field} changePath={group.whole.path} type={type} model={model} before={group.whole.before} after={group.whole.after} titles={titles} />
          </li>
        ) : null}
        {group.rows.map((row) => {
          if (row.kind === "item") return <ItemChange key={row.item.path} item={row.item} type={type} model={model} titles={titles} types={types} />;
          if (row.kind === "order") return <OrderDiff key={`${row.order.list}#order`} order={row.order} type={type} model={model} types={types} values={values} />;
          const d = describe(model, { type }, row.change.path, t, types);
          return (
            <li key={row.label} className="component-row">
              <ValueDiff path={row.change.path} label={d.inner || d.label} def={d.def} scope={d.scope} before={row.change.before} after={row.change.after} model={model} titles={titles} />
            </li>
          );
        })}
      </ul>
    </div>
    </ReferenceChanges>
  );
}

/** A top-level field's label for lists of changed fields (the activity tab): the model's, in the UI language. */
export function fieldNameOf(model: FormModel, type: string, field: string, t: I18n["t"]): string {
  return labelOf(model, { type }, field, t);
}

/** A field's value shown by its kind and labelled from the model (a conflict's side, a preview). */
export function FieldValue({ value, def, owner, model, titles = new Map() }: { value: JsonValue | undefined; def: FieldDef; owner?: FieldOwner | null; model: FormModel; titles?: Titles }) {
  return <ValueView value={value} def={def} scope={scopeInside(def, value, owner ?? null)} model={model} titles={titles} />;
}
