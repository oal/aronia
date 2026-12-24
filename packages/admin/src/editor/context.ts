import { createContext, useContext, type ReactNode } from "react";
import type { JsonValue } from "@aronia-cms/client";
import type { FieldDef, FieldOwner, FormModel } from "../model/form.js";
import type { Appearance, EditorRegistry } from "./registry.js";
import type { Held, ListOp } from "../model/patch.js";
import type { ConflictView, EditorSession, Marker, Warning } from "./session.js";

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

/** What every field of an open form shares. */
export interface FormContextValue {
  model: FormModel;
  session: EditorSession;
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
  /** Fields whose permission the actor lacks (access.mine's readOnlyFields), read-only. */
  readOnlyFields: ReadonlySet<string>;
  /** The value at a path, as the form shows it (a nested editor that writes its value whole reads its own). */
  valueAt: (path: string) => JsonValue | undefined;
  /** Sets a value at a path (the slug follows the title while it is generated). */
  set: (path: string, value: JsonValue, unset?: boolean) => void;
  /** A list operation (insert, move, remove by item key) at a path. */
  op: (op: ListOp) => void;
  /** Writes what is waiting now (a control lost focus). */
  flush: () => void;
  /** The slug is still generated from the title (a new entry, its slug not edited by hand). */
  slugAuto: boolean;
  /** Uploads a file (uploads.create, multipart). */
  services: { upload: (file: File) => Promise<UploadedBlob> };
  warningsAt: (path: string) => readonly Warning[];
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
}

/** The top fields the working changeset changes (entries.diff from the published entry to its draft there). */
export interface ChangedFields {
  name: string;
  fields: ReadonlySet<string>;
}

export const FormContext = createContext<FormContextValue | null>(null);

export function useForm(): FormContextValue {
  const value = useContext(FormContext);
  if (value === null) throw new Error("useForm needs a FormContext.");
  return value;
}
