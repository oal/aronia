import { createContext, useCallback, useContext, useSyncExternalStore, type ReactNode } from "react";
import type { JsonValue } from "@aronia-cms/client";
import { fieldShown, isTargetlessReference, type FieldDef, type FieldOwner, type FormModel } from "../model/form.js";
import type { JsonObject } from "../model/diff.js";
import type { Appearance, EditorRegistry } from "./registry.js";
import { childPath, type Held, type ListOp } from "../model/patch.js";
import type { Claims } from "./claims.js";
import type { FormSaving } from "./saving.js";
import type { ConflictView, EditorSession, Marker, PlacedProblem, Warning } from "./session.js";

/** Translation mode: another locale's values beside this one's, read-only (its draft in the layer, else published). */
export interface TranslationView {
  locale: string;
  /** The locale's name in the UI language. */
  language: string;
  /** Still reading the other locale. */
  loading: boolean;
  /** The other locale's value at a path (items matched by key); undefined where it has none. */
  valueAt: (path: string) => JsonValue | undefined;
}

/** A file uploads.create stored. */
export interface UploadedBlob {
  sha256: string;
  name: string;
  mediaType: string;
  width: number | null;
  height: number | null;
  size: number;
}

/** What the form knows about a referenced entry. */
export interface EntryTitle {
  title: string | null;
  type: string;
  url?: string | null;
}

export interface EntryTitles {
  get(id: string): EntryTitle | undefined;
  remember(id: string, title: EntryTitle): void;
}

/** Someone else's claims keep the items of a list in their order: whose, and taking over from them, which moves the item. */
export interface OrderHeld {
  path: string;
  names: string;
  takeOver: () => void;
}

/** What every field of an open form shares. */
export interface FormContextValue {
  model: FormModel;
  session: EditorSession;
  /** Everything the form saves: the entry, and the pictures described in it. */
  saving: FormSaving;
  registry: EditorRegistry;
  /** The entry's type and site, and where the form reads and writes. */
  entryType: string;
  site: string | null;
  locale: string | null;
  changeset: string | null;
  /** Whether the entry's type has variants (so invariant fields are marked). */
  localized: boolean;
  /** Editing a language other than the site's first: a shared field says on focus that a change reaches every language. */
  sharedHint: boolean;
  /** Nothing can be written (someone else's lease, no permission). */
  readOnly: boolean;
  /**
   * Whether the actor may change the items of a matched list (its `sys.rights.matchedItems`).
   */
  mayChangeItems: boolean;
  /** Whether a path is in a matched list: its top field is [Matched], and every list inside that field is matched too. */
  isMatchedList: (path: string) => boolean;
  /** The entry's other languages, in the site's order. */
  otherLanguages: readonly string[];
  /** What those languages hold, as last read: the key to a hint, a question before a removal or what Undo lost. */
  otherValues: ReadonlyMap<string, JsonObject>;
  /** Reads those languages again before a decision that depends on what they hold now. */
  readOtherValues: () => Promise<ReadonlyMap<string, JsonObject>>;
  /** Offers Undo in the editor after an item of a matched list is removed. */
  onMatchedRemoved?: ((name: string) => void) | undefined;
  /** Who took over editing, when that is why nothing can be written. */
  takenBy?: string | null;
  /** The field that still takes text though the form is read-only: someone else took over while the person was writing in it. */
  goesOn: string | null;
  /** Top fields that are someone else's now, or wait for the person's choice (docs/spec/13-admin.md#field-claims), read-only. */
  claims: Claims;
  /** Takes such a field over, or back. */
  takeOverField: (field: string) => void;
  /** Fields whose permission the actor lacks (access.mine's readOnlyFields), read-only. */
  readOnlyFields: ReadonlySet<string>;
  /** The value at a path, as the form shows it, read live from the session (a nested editor that writes its value whole reads its own). */
  valueAt: (path: string) => JsonValue | undefined;
  /** The value at a path as last saved: a removal that isn't saved yet still shows its row. */
  savedAt: (path: string) => JsonValue | undefined;
  /** Whether the form's own Undo would put a value back at or inside a path. */
  canUndoAt: (path: string) => boolean;
  /** Sets a value at a path (the slug follows the title while it is generated). */
  set: (path: string, value: JsonValue, unset?: boolean) => void;
  /** A list operation (insert, move, remove by item key) at a path. */
  op: (op: ListOp) => void;
  /** Moves an item, which needs all of the form for the moment it takes; `done` runs once it moved, not where someone keeps it back. */
  reorder: (op: ListOp, done: () => void) => void;
  /** Who kept the last item from being moved, and where. */
  orderHeld: OrderHeld | null;
  /** Writes what is waiting now (a control lost focus). */
  flush: () => void;
  /** The slug is still generated from the title (a new entry, its slug not edited by hand). */
  slugAuto: boolean;
  /** Uploads a file (uploads.create, multipart). */
  services: { upload: (file: File) => Promise<UploadedBlob> };
  warningsAt: (path: string) => readonly Warning[];
  /**
   * The core's problems at a path and inside it, in order, each with its path relative to `path` (`""` for the
   * path itself, `"title"` for a nested field, `"days[k:mon].open"` inside a list).
   */
  problemsAt: (path: string) => readonly PlacedProblem[];
  /** Whether the core has a problem with the value at a path or with anything in it (a folded field says so). */
  hasProblems: (path: string) => boolean;
  conflictAt: (path: string) => ConflictView | undefined;
  /**
   * The page in the preview pane follows a plain text field as the editor types (`aronia:patch`, M17-B): the value the
   * field showed before and the new one. Only an editor's own changes go here, never values from elsewhere.
   */
  patchPage?: (path: string, previous: string, value: string) => void;
  /**
   * The form's value of a plain text field after any change: the page in the pane is patched back to it when an earlier
   * patch left it showing another value (a held change discarded, a conflict's other side taken).
   */
  syncPage?: (path: string, value: string) => void;
  /** Goes to a field of the form, wherever it is drawn. */
  goTo?: (path: string) => void;
  /** The field the page in the pane is editing in place (M17-C), its row marked; null for none. */
  onPage?: string | null;
  /** Changes the core refused at a path, held with their values (shown on the field with Try again and Discard). */
  heldAt: (path: string) => readonly Held[];
  /** Renders a field (the form's own row): what nested editors use for their children. */
  renderField: (field: FieldDef, owner: FieldOwner, path: string, options?: { depth?: number; appearance?: Appearance; quiet?: boolean }) => ReactNode;
  /** Titles of entries the form references, by id: from the entry's stubs, and from the picker before a write answers. */
  titles: EntryTitles;
  /** Announces a short status to assistive technology (a move, an upload). */
  announce: (message: string) => void;
  /** Whether a path is in a localized top field (its value differs per locale). */
  isLocalized: (path: string) => boolean;
  /** Translation mode, when on. */
  translation: TranslationView | null;
  /** The conflict marker a publish left on a top field. */
  markerAt: (field: string) => Marker | undefined;
  /** Resolves a field's marker (drafts.resolveConflicts), then reads the draft again. */
  resolveMarker: (field: string, take: "mine" | "theirs") => Promise<void>;
  /** Top fields changed in the working changeset (its name), marked in the changeset colour; null outside one. */
  changed: ChangedFields | null;
  /** What a memoised row compares to know the form's shared, reactive state at this render. */
  reactive: FormReactive;
}

/** The form's shared, reactive state at one render, for a memoised row to compare (see `sameFormShared`). */
export interface FormReactive {
  /** Text standing for every warning or problem on a field: changes when any appears, goes or changes. */
  problems: string;
  /** Text standing for every conflict: empty without one. */
  conflicts: string;
  /** Refused changes: its array identity changes when any is held, released or discarded. */
  held: readonly Held[];
  /** Conflict markers as last read. */
  markers: readonly Marker[];
  /** The entry's sys as last read (the slug's address and site, rights, visibility). */
  sys: unknown;
  /** The other languages' values as last read. */
  otherValues: ReadonlyMap<string, JsonObject>;
}

function sameSet(a: ReadonlySet<string>, b: ReadonlySet<string>): boolean {
  if (a === b) return true;
  if (a.size !== b.size) return false;
  for (const value of a) if (!b.has(value)) return false;
  return true;
}

/** Whether two owners of a field name the same declaration (list items make a fresh `{ type }` each render). */
export function sameFieldOwner(a: FieldOwner, b: FieldOwner): boolean {
  if (a === b) return true;
  if ("type" in a) return "type" in b && a.type === b.type;
  return "object" in b && a.object === b.object && a.usedIn === b.usedIn;
}

/**
 * Whether everything a row shows besides its own value is the same in two form contexts: one that differs must
 * render its row again. Anything that changes what a row reads, shows or writes goes here.
 */
export function sameFormShared(a: FormContextValue, b: FormContextValue): boolean {
  return (
    a.session === b.session &&
    a.model === b.model &&
    a.registry === b.registry &&
    a.entryType === b.entryType &&
    a.site === b.site &&
    a.locale === b.locale &&
    a.changeset === b.changeset &&
    a.localized === b.localized &&
    a.sharedHint === b.sharedHint &&
    a.readOnly === b.readOnly &&
    a.mayChangeItems === b.mayChangeItems &&
    a.otherValues === b.otherValues &&
    a.otherLanguages === b.otherLanguages &&
    a.isMatchedList === b.isMatchedList &&
    a.readOtherValues === b.readOtherValues &&
    a.onMatchedRemoved === b.onMatchedRemoved &&
    a.goesOn === b.goesOn &&
    a.claims === b.claims &&
    a.orderHeld === b.orderHeld &&
    sameSet(a.readOnlyFields, b.readOnlyFields) &&
    a.savedAt === b.savedAt &&
    a.canUndoAt === b.canUndoAt &&
    a.slugAuto === b.slugAuto &&
    a.services === b.services &&
    a.titles === b.titles &&
    a.onPage === b.onPage &&
    a.translation === b.translation &&
    a.changed === b.changed &&
    a.announce === b.announce &&
    (a.patchPage === undefined) === (b.patchPage === undefined) &&
    (a.syncPage === undefined) === (b.syncPage === undefined) &&
    a.reactive.problems === b.reactive.problems &&
    a.reactive.conflicts === b.reactive.conflicts &&
    a.reactive.held === b.reactive.held &&
    a.reactive.markers === b.reactive.markers &&
    a.reactive.sys === b.reactive.sys &&
    a.reactive.otherValues === b.reactive.otherValues
  );
}

/** The top fields the working changeset changes (entries.diff from the published entry to its draft there). */
export interface ChangedFields {
  name: string;
  fields: ReadonlySet<string>;
}

/**
 * What the ids of the rows drawn here start with: a field open over the page is in the entry's form too, and each of the
 * two has its own label.
 */
export const RowIds = createContext("f");

export const FormContext = createContext<FormContextValue | null>(null);

export function useForm(): FormContextValue {
  const value = useContext(FormContext);
  if (value === null) throw new Error("useForm needs a FormContext.");
  return value;
}

/**
 * Another field's value at `path`, for an editor whose own field depends on it (the slug's title, an asset's alt
 * text): subscribes to the session so the editor renders again when that value changes, since a memoised row doesn't
 * render for changes to other fields. Null reads nothing.
 */
export function useFormValueAt(path: string | null): JsonValue | undefined {
  const ctx = useForm();
  const session = ctx.session;
  const subscribe = useCallback((listener: () => void) => (path === null ? () => {} : session.subscribeValue(path, listener)), [session, path]);
  const read = () => (path === null ? undefined : ctx.valueAt(path));
  return useSyncExternalStore(subscribe, read, read);
}

/**
 * Which of these fields' references without a target show now (`fieldShown`), as text to compare. It renders whoever lays
 * the fields out again when one comes or goes, which nothing else says: neither a key press nor Undo ending changes the
 * form's context, and a memoised list item keeps the one it has.
 */
export function useShownTargetless(fields: readonly FieldDef[], at = ""): string {
  const ctx = useForm();
  const session = ctx.session;
  const some = fields.some(isTargetlessReference);
  const subscribe = useCallback((listener: () => void) => (some ? session.subscribe(listener) : () => {}), [session, some]);
  const read = () => (some ? fields.filter((f) => isTargetlessReference(f) && fieldShown(f, childPath(at, f.key), ctx)).map((f) => f.key).join(" ") : "");
  return useSyncExternalStore(subscribe, read, read);
}

/** Where the open asset's file is drawn large, on the stage, while its field is in the drawer; null elsewhere. The path and entry say which field it is. */
export const FileStageContext = createContext<{ entry: string; path: string; place: HTMLElement } | null>(null);

/**
 * Whether a row is drawn in a field opened over the page (`FieldSurface`), rather than in the entry's form:
 * the form's own rows stay mounted, and a picture's text (which holds a session of its own) must not hold a
 * second lease on the picture while the surface has it.
 */
export const InFieldSurfaceContext = createContext(false);

/** The path of the field open over the page, or null. The entry's form under an open surface is inert. */
export const OpenFieldSurfaceContext = createContext<string | null>(null);
