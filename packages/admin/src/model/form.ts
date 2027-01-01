// The content model as the entry editor reads it from the manifest (schema.get): each type's fields with everything the
// form needs (kind, format, constraints, targets, components, objects, enums, the editing hints), the labels in the UI
// language, and the sections a type's form is grouped into. The manifest is open JSON in the API, so it is read
// defensively; nothing here decides a rule, it only shows what the model says (the core decides on every write).
import type { JsonValue } from "@aronia-cms/client";
import { createI18n, isUiLanguage } from "../i18n/i18n.js";
import { humanizeKey, isObject, type JsonObject } from "./diff.js";
import { childPath, type Shape } from "./patch.js";

export interface Constraints {
  minLength?: number;
  maxLength?: number;
  min?: number;
  max?: number;
  pattern?: string;
  maxItems?: number;
  unique?: boolean;
}

/** A field as the manifest describes it. */
export interface FieldDef {
  key: string;
  kind: string;
  format: string | null;
  /** The extension editor's key (`[Editor("extension/editor")]`), or null for the built-in editor. */
  editor: string | null;
  required: boolean;
  nullable: boolean;
  localized: boolean;
  /** A localized components list whose items are the same in every language ([Matched]). */
  matched: boolean;
  /** Every target of this reference must have a variant in each language the entry is published in ([RequiresTargetLanguage]). */
  requiresTargetLanguage: boolean;
  /** A field of a matched item that is the same in every language ([Invariant]). */
  matchedInvariant: boolean;
  default: JsonValue;
  constraints: Constraints;
  builtIn: boolean;
  /** The [Display] name, before translations (null for none). */
  label: string | null;
  description: string | null;
  /** The hint an empty field shows (`[Display(Placeholder)]`), before translations; null for none. */
  placeholder?: string | null;
  group: string | null;
  order: number | null;
  /** Declaration order within its type or object. */
  index: number;
  hidden: boolean;
  readOnly: boolean;
  retired: boolean;
  /** A [Computed] value: shown, never written. */
  computed: boolean;
  multiLine: boolean;
  targets: readonly string[];
  /** A reference the manifest declares with an explicit empty target list (an optional content package reference). */
  targetless: boolean;
  components: readonly string[];
  object: string | null;
  enum: string | null;
  item: { kind: string; format: string | null; enum: string | null } | null;
  requiresPermission: string | null;
  /** A rich-text field's allowed nodes and marks (`[RichText(Allow = …)]`), or null when it allows every one. */
  allow: RichTextAllow | null;
  /** Who reads the field on the Query API (`[Visibility]`, M20-B): `signedIn`, group keys or `nobody`; null for every reader. */
  visibility?: readonly string[] | null;
}

/** The nodes and marks a rich-text field allows: text, list items and table rows and cells come with their parents. */
export interface RichTextAllow {
  nodes: readonly string[];
  marks: readonly string[];
}

export interface TypeDef {
  key: string;
  kind: string;
  label: string | null;
  description: string | null;
  /** Whether its entries have languages: some field is localized. */
  localized: boolean;
  titleField: string | null;
  singleton: boolean;
  /** A singleton per key (a menu's `[SingletonKey]` field), or null for one per site. */
  singletonKey: string | null;
  assetKind: string | null;
  hasRoute: boolean;
  /** A page placed in the site's tree (its route uses `.Parent()`), which takes a parent. */
  tree: boolean;
  /** The settings fields that name the page its entries are listed under (its route's `.Mount(…)`), for a type outside the tree. */
  mounts?: readonly { readonly settings: string; readonly field: string }[];
  /** The manifest's tree rules: the parent types a page may go under (null: any, and it may be a site's root), the child types it takes, and whether it takes none. */
  parentTypes: readonly string[] | null;
  childTypes: readonly string[] | null;
  leaf: boolean;
  /** The type's minimum visibility (`[Visibility]` on the type, M20-A): `signedIn` or group keys; null for public. */
  visibility?: readonly string[] | null;
  /** The sites its entries may be in (`[AllowedIn]`, the manifest's `allowedSites`); null for every site. */
  sites?: readonly string[] | null;
  /** The built-in redirect type (the manifest's `redirects`): its entries belong to a site. */
  redirects?: boolean;
  /** The editor opens it in write mode (`[WriteMode]`, docs/spec/13-admin.md#write-mode). */
  writeMode?: boolean;
  fields: readonly FieldDef[];
}

/** A visibility group the model declares (`[assembly: VisibilityGroup]`), labelled in the UI language. */
export interface VisibilityGroupDef {
  key: string;
  label: string;
  description: string | null;
}

export interface ObjectDef {
  name: string;
  fields: readonly FieldDef[];
}

export interface EnumDef {
  name: string;
  values: readonly string[];
  labels: { readonly [member: string]: string };
}

export interface FormModel {
  types: ReadonlyMap<string, TypeDef>;
  objects: ReadonlyMap<string, ObjectDef>;
  enums: ReadonlyMap<string, EnumDef>;
  /** The manifest's translations for the UI language (`labels.{language}`). */
  labels: { readonly [key: string]: string };
  /** The visibility groups the model declares, in the manifest's order (M20). */
  groups?: readonly VisibilityGroupDef[];
}

function str(value: JsonValue | undefined): string | null {
  return typeof value === "string" && value.length > 0 ? value : null;
}

function num(value: JsonValue | undefined): number | undefined {
  return typeof value === "number" ? value : undefined;
}

function strings(value: JsonValue | undefined): string[] {
  return Array.isArray(value) ? value.filter((v): v is string => typeof v === "string") : [];
}

function readConstraints(value: JsonValue | undefined): Constraints {
  if (!isObject(value)) return {};
  const c: Constraints = {};
  const minLength = num(value["minLength"]);
  const maxLength = num(value["maxLength"]);
  const min = num(value["min"]);
  const max = num(value["max"]);
  const maxItems = num(value["maxItems"]);
  if (minLength !== undefined) c.minLength = minLength;
  if (maxLength !== undefined) c.maxLength = maxLength;
  if (min !== undefined) c.min = min;
  if (max !== undefined) c.max = max;
  if (maxItems !== undefined) c.maxItems = maxItems;
  const pattern = str(value["pattern"]);
  if (pattern !== null) c.pattern = pattern;
  if (value["unique"] === true) c.unique = true;
  return c;
}

export function readField(f: JsonObject, index: number, computed = false): FieldDef | null {
  const key = str(f["key"]);
  const kind = str(f["kind"]);
  if (key === null || kind === null) return null;
  const item = isObject(f["item"]) ? { kind: str(f["item"]["kind"]) ?? "text", format: str(f["item"]["format"]), enum: str(f["item"]["enum"]) } : null;
  const declaredTargets = Array.isArray(f["targets"]) ? strings(f["targets"]) : null;
  const targets = declaredTargets ?? [];
  return {
    key,
    kind,
    format: str(f["format"]),
    editor: str(f["editor"]),
    required: f["required"] === true,
    nullable: f["nullable"] === true,
    localized: f["localized"] === true,
    matched: f["matched"] === true,
    matchedInvariant: f["matchedInvariant"] === true,
    requiresTargetLanguage: f["requiresTargetLanguage"] === true,
    default: f["default"] ?? null,
    constraints: readConstraints(f["constraints"]),
    builtIn: f["builtIn"] === true,
    label: str(f["label"]),
    description: str(f["description"]),
    placeholder: str(f["placeholder"]),
    group: str(f["group"]),
    order: num(f["order"]) ?? null,
    index,
    hidden: f["hidden"] === true,
    readOnly: f["readOnly"] === true,
    retired: f["retired"] === true,
    computed,
    multiLine: f["multiLine"] === true,
    targets,
    targetless: (kind === "ref" || kind === "refs" || kind === "asset") && declaredTargets !== null && declaredTargets.length === 0,
    components: strings(f["components"]),
    object: str(f["object"]),
    enum: str(f["enum"]),
    item,
    requiresPermission: str(f["requiresPermission"]),
    allow: isObject(f["allow"]) ? { nodes: strings(f["allow"]["nodes"]), marks: strings(f["allow"]["marks"]) } : null,
    visibility: Array.isArray(f["visibility"]) && f["visibility"].length > 0 ? strings(f["visibility"]) : null,
  };
}

function readFields(value: JsonValue | undefined, computed = false): FieldDef[] {
  const list = Array.isArray(value) ? value : [];
  const out: FieldDef[] = [];
  list.forEach((f, i) => {
    if (!isObject(f)) return;
    const field = readField(f, i, computed);
    if (field) out.push(field);
  });
  return out;
}

const readable = (name: string | null) => (name === null ? null : humanizeKey(name));

/** The UI's own word for a built-in type that has no label in the model: a menu's item. */
function builtInType(key: string, name: string | null, language: string): string | null {
  return key === "menuItem" && name === "MenuItem" ? createI18n(isUiLanguage(language) ? language : "en").t("type.menuItem") : null;
}

/** Reads the manifest for the entry editor, with the translations of `language`. */
export function readForm(manifest: JsonValue | undefined, language: string): FormModel {
  const types = new Map<string, TypeDef>();
  const objects = new Map<string, ObjectDef>();
  const enums = new Map<string, EnumDef>();
  if (!isObject(manifest)) return { types, objects, enums, labels: {}, groups: [] };
  for (const t of Array.isArray(manifest["types"]) ? manifest["types"] : []) {
    if (!isObject(t)) continue;
    const key = str(t["key"]);
    if (key === null) continue;
    const fields = readFields(t["fields"]);
    const computed = readFields(t["computed"], true).map((f, i) => ({ ...f, index: fields.length + i }));
    types.set(key, {
      key,
      kind: str(t["kind"]) ?? "entry",
      label: str(t["label"]) ?? builtInType(key, str(t["name"]), language) ?? readable(str(t["name"])),
      description: str(t["description"]),
      // The type's own flag is only its fields' default: it has languages when any field is localized, as the core
      // says (ContentTypeSchema.HasVariants, retired fields included, computed values not).
      localized: fields.some((f) => f.localized),
      titleField: str(t["titleField"]),
      singleton: t["singleton"] === true,
      singletonKey: str(t["singletonKey"]),
      assetKind: str(t["assetKind"]),
      hasRoute: isObject(t["route"]),
      tree: isObject(t["route"]) && t["route"]["tree"] === true,
      mounts: isObject(t["route"]) ? strings(t["route"]["tokens"]).flatMap((token) => (/^mount:([^:]+):([^:]+)$/.exec(token) ? [{ settings: token.split(":")[1]!, field: token.split(":")[2]! }] : [])) : [],
      parentTypes: Array.isArray(t["parentTypes"]) ? strings(t["parentTypes"]) : null,
      childTypes: Array.isArray(t["childTypes"]) ? strings(t["childTypes"]) : null,
      leaf: t["leaf"] === true,
      visibility: Array.isArray(t["visibility"]) && t["visibility"].length > 0 ? strings(t["visibility"]) : null,
      sites: Array.isArray(t["allowedSites"]) ? strings(t["allowedSites"]) : null,
      redirects: t["redirects"] === true,
      writeMode: t["writeMode"] === true,
      fields: [...fields, ...computed],
    });
  }
  for (const o of Array.isArray(manifest["objects"]) ? manifest["objects"] : []) {
    if (!isObject(o)) continue;
    const name = str(o["name"]);
    if (name !== null) objects.set(name, { name, fields: readFields(o["fields"]) });
  }
  for (const e of Array.isArray(manifest["enums"]) ? manifest["enums"] : []) {
    if (!isObject(e)) continue;
    const name = str(e["name"]);
    if (name === null) continue;
    const labels: { [member: string]: string } = {};
    if (isObject(e["labels"])) {
      for (const [member, label] of Object.entries(e["labels"])) {
        if (typeof label === "string") labels[member] = label;
      }
    }
    enums.set(name, { name, values: strings(e["values"]), labels });
  }
  const all = isObject(manifest["labels"]) ? manifest["labels"][language] : undefined;
  const labels: { [key: string]: string } = {};
  if (isObject(all)) {
    for (const [k, v] of Object.entries(all)) {
      if (typeof v === "string") labels[k] = v;
    }
  }
  const groups: VisibilityGroupDef[] = [];
  for (const g of Array.isArray(manifest["visibilityGroups"]) ? manifest["visibilityGroups"] : []) {
    if (!isObject(g)) continue;
    const key = str(g["key"]);
    if (key === null) continue;
    groups.push({
      key,
      label: labels[`visibility:${key}`] ?? str(g["label"]) ?? humanizeKey(key),
      description: labels[`visibility:${key}:description`] ?? str(g["description"]),
    });
  }
  return { types, objects, enums, labels, groups };
}

/**
 * Where a field sits, for its translation keys: an entry or component type's own field (`{type}.{field}`), or a plain
 * object's field used under a type's field (`{type}.{field}.{sub}` first, then `{object}.{sub}`).
 */
export type FieldOwner = { type: string } | { object: string; usedIn: string | null };

function translationKeys(owner: FieldOwner, field: string): string[] {
  if ("type" in owner) return [`${owner.type}.${field}`];
  return owner.usedIn ? [`${owner.usedIn}.${field}`, `${owner.object}.${field}`] : [`${owner.object}.${field}`];
}

/** What a built-in label callback is asked for a file field (an asset's blob, which the model may name anything). */
export const FILE_FIELD = "$file";

/**
 * A field's label: the manifest's translation, else its [Display] name, else the UI's own label for a built-in field
 * (the slug) or a file field (`builtIn(FILE_FIELD)`), else its key made readable.
 */
export function fieldLabel(model: FormModel, owner: FieldOwner, field: FieldDef, builtIn: (key: string) => string | null = () => null): string {
  for (const key of translationKeys(owner, field.key)) {
    const label = model.labels[key];
    if (label) return label;
  }
  const own = field.builtIn ? builtIn(field.key) : field.kind === "blob" ? builtIn(FILE_FIELD) : null;
  return field.label ?? own ?? humanizeKey(field.key);
}

/** A field's description: the manifest's translation, else its [Display] description, else none. */
export function fieldDescription(model: FormModel, owner: FieldOwner, field: FieldDef): string | null {
  for (const key of translationKeys(owner, field.key)) {
    const text = model.labels[`${key}:description`];
    if (text) return text;
  }
  return field.description;
}

/** A field's placeholder, the hint it shows while empty: the manifest's translation, else its [Display] placeholder, else none. */
export function fieldPlaceholder(model: FormModel, owner: FieldOwner, field: FieldDef): string | null {
  for (const key of translationKeys(owner, field.key)) {
    const text = model.labels[`${key}:placeholder`];
    if (text) return text;
  }
  return field.placeholder ?? null;
}

/** A type's label in the UI language. */
export function typeLabel(model: FormModel, key: string): string {
  return model.labels[key] ?? model.types.get(key)?.label ?? humanizeKey(key);
}

/** A type's description in the UI language. */
export function typeDescription(model: FormModel, type: string): string | null {
  return model.labels[`${type}:description`] ?? model.types.get(type)?.description ?? null;
}

/** A group's label: `group:{name}` translated, else its name. */
export function groupLabel(model: FormModel, group: string): string {
  return model.labels[`group:${group}`] ?? group;
}

/** An enum member's label: `{enum}.{member}` translated, else its [Display] name, else the member made readable. */
export function enumLabel(model: FormModel, enumName: string, member: string): string {
  return model.labels[`${enumName}.${member}`] ?? model.enums.get(enumName)?.labels[member] ?? humanizeKey(member);
}

/** Fields in the form's order: `[Display(Order)]` first (lowest first), then declaration order. */
export function ordered(fields: readonly FieldDef[]): FieldDef[] {
  return [...fields].sort((a, b) => {
    const ao = a.order ?? Number.POSITIVE_INFINITY;
    const bo = b.order ?? Number.POSITIVE_INFINITY;
    return ao !== bo ? ao - bo : a.index - b.index;
  });
}

export interface Section {
  /** The group's name, or null for the fields in no group. */
  group: string | null;
  fields: FieldDef[];
}

/**
 * Where layout reads a field's value to decide whether it is shown: the form's value at a path, as last saved (a
 * removal that is not saved yet still shows its row), and whether the form's own Undo would put it back.
 */
export interface FieldView {
  /** The value at a path, as the form shows it. */
  valueAt: (path: string) => JsonValue | undefined;
  /** The value at a path as last saved; optional for callers with no draft to compare with. */
  savedAt?: (path: string) => JsonValue | undefined;
  /** Whether the form's own Undo would put a value back at a path. */
  canUndoAt?: (path: string) => boolean;
}

/** Whether a field is a reference with no target type in this site's model (an optional field of a content package). */
export function isTargetlessReference(field: FieldDef): boolean {
  return field.targetless;
}

/** Whether a reference field holds a value: a reference, or at least one in a list. */
function hasReferenceValue(field: FieldDef, value: JsonValue | undefined): boolean {
  if (value === null || value === undefined) return false;
  if (field.kind === "refs") return Array.isArray(value) && value.some((item) => item !== null && item !== undefined);
  return !Array.isArray(value) || value.length > 0;
}

/**
 * Whether a field is shown in the form: a hidden field never is, and a reference with no target is shown only while it
 * has a value in what the form shows, still has one saved (a removal waits for its save), or the form's own Undo would
 * bring it back.
 */
export function fieldShown(field: FieldDef, path: string, view?: FieldView): boolean {
  if (field.hidden) return false;
  if (!isTargetlessReference(field)) return true;
  return (
    hasReferenceValue(field, view?.valueAt(path)) ||
    hasReferenceValue(field, view?.savedAt?.(path)) ||
    (view?.canUndoAt?.(path) ?? false)
  );
}

/**
 * The form's sections: fields in order (hidden ones left out), grouped by `[Display(Group)]`, the groups (and the
 * fields in no group) ordered by where each one's first field is. `at` is the path the fields sit at.
 */
export function sections(fields: readonly FieldDef[], view?: FieldView, at = ""): Section[] {
  const out: Section[] = [];
  const byGroup = new Map<string | null, Section>();
  for (const field of ordered(fields)) {
    if (!fieldShown(field, childPath(at, field.key), view)) continue;
    let section = byGroup.get(field.group);
    if (!section) {
      section = { group: field.group, fields: [] };
      byGroup.set(field.group, section);
      out.push(section);
    }
    section.fields.push(field);
  }
  return out;
}

/** The value a field shows when the entry has none: its default, else empty for its kind. */
export function emptyValue(field: FieldDef): JsonValue {
  if (field.default !== null) return field.default;
  switch (field.kind) {
    case "refs":
    case "components":
    case "objects":
    case "list":
      return [];
    default:
      return null;
  }
}

/**
 * The model's shape for paths (`Shape` in patch.ts), from an entry type: which fields are single components (their
 * fields under `fields`) and objects, so `factBox.facts[k:f1].text` reads and writes the right place.
 */
export function shapeOf(model: FormModel, type: string): Shape {
  return {
    root: { type },
    field: (scope, key) => {
      const fields = "type" in scope ? model.types.get(scope.type)?.fields : model.objects.get(scope.object)?.fields;
      const f = fields?.find((x) => x.key === key);
      return f ? { kind: f.kind, object: f.object, nullable: f.nullable } : undefined;
    },
  };
}

/**
 * The page types a page of `child` may go under, as the manifest's tree rules say (the parent's child types and leaf
 * mark, the child's parent types): what the core checks when the page is created (docs/spec/13-admin.md#content).
 */
/**
 * Whether a type's entries may be in a site (`[AllowedIn]`), to offer it there; true for a type allowed everywhere, and
 * where no site is chosen. The core refuses the rest.
 */
export function allowedIn(type: TypeDef, site: string | null): boolean {
  return site === null || !type.sites || type.sites.includes(site);
}

/**
 * Whether an entry of the type belongs to a site and can't be shared: a page, a singleton, a redirect, or a type
 * limited with [AllowedIn]. The core refuses without a site what may not belong to no site.
 */
export function needsSite(type: TypeDef): boolean {
  return type.kind === "page" || type.hasRoute || type.singleton || type.redirects === true || type.sites != null;
}

export function parentTypesFor(model: FormModel, child: TypeDef): string[] {
  if (!child.tree) return [];
  return [...model.types.values()]
    .filter((p) => p.tree && !p.leaf && (p.childTypes === null || p.childTypes.includes(child.key)) && (child.parentTypes === null || child.parentTypes.includes(p.key)))
    .map((p) => p.key);
}
