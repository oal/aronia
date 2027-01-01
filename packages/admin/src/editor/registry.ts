// The field editor registry (docs/spec/13-admin.md#field-editors): every editor, built in or later a plugin's, is one
// entry `{ kind, format?, component }`, and the form looks each field up here. A field whose kind (and format) has no
// editor shows as read-only JSON, as a module's custom field type does until it registers one.
import type { ComponentType } from "react";
import type { JsonValue } from "@aronia-cms/client";
import type { FieldDef, FieldOwner } from "../model/form.js";

/** How write mode lays a field out (see `FieldEditorProps.appearance`). */
export type Appearance = "title" | "lede" | "place" | "block" | "chip";

/** What an editor gets for its field. */
export interface FieldEditorProps {
  field: FieldDef;
  /** Where the field is declared, for its labels and its children's (an entry or component type, or a plain object). */
  owner: FieldOwner;
  /** The field's path in the entry (`heading`, `seo.title`, `sections[k:7Hq2].headline`). */
  path: string;
  value: JsonValue | undefined;
  /** The id of the editor's own control (its label points at it). */
  id: string;
  /** The ids of the description, hints and problems that describe the control. */
  describedBy: string | undefined;
  label: string;
  /** The hint the editor shows while the field is empty (`[Display(Placeholder)]`, translated); null for none. */
  placeholder?: string | null;
  /**
   * How the field is laid out (write mode, docs/spec/13-admin.md#write-mode): `title` and `lede` (the large first lines),
   * `place` (a field written in place in the flow), `block` (a field of an item built in place), `chip` (a grouped field
   * opened from its chip), or none for the form. For styling only: an editor holds no rule by it.
   */
  appearance?: Appearance;
  readOnly: boolean;
  /** The core reported a problem with the value. */
  invalid: boolean;
  /** Sets the field's value (written about a second later). */
  onChange: (value: JsonValue) => void;
  /** The control lost focus: written now. */
  onBlur: () => void;
}

export interface FieldEditor {
  kind: string;
  /** A text format (`email`, `url`, `color`) or a number format: looked up before the kind alone. */
  format?: string;
  component: ComponentType<FieldEditorProps>;
  /**
   * How the editor is labelled: `input` (one control, the label points at `id`) or `group` (several controls, labelled
   * as a group by the field's label).
   */
  labelling?: "input" | "group";
  /**
   * The editor holds plain text the page shows as it is (`text` without a format): as the editor types, the form posts
   * each value to the preview pane's page (`aronia:patch`, docs/spec/13-admin.md#on-the-page), which follows before the
   * autosave's refresh. A field with a format (an email, a URL) never patches, whichever editor it falls back to.
   */
  patches?: boolean;
  /**
   * The editor's field can be edited on the page in the preview pane (M17-C, docs/spec/13-admin.md#on-the-page): its
   * region turns into an editor in place, whose changes the form sets as typing in the field does. Only plain text
   * (`text` without a format, single- or multi-line) in the first cut.
   */
  onPage?: boolean;
}

/** Chooses an extension's editor for a field, when the field names one and an extension provides it. */
export type ExtensionEditorResolver = (field: Pick<FieldDef, "kind" | "format"> & { editor?: string | null | undefined }, builtIn: FieldEditor | undefined) => FieldEditor | undefined;

/** Editors by `kind` and `kind:format`, and an optional resolver for a field's named extension editor. */
export class EditorRegistry {
  private readonly entries = new Map<string, FieldEditor>();

  constructor(private readonly extensionEditor: ExtensionEditorResolver | null = null) {}

  register(editor: FieldEditor): this {
    this.entries.set(editor.format ? `${editor.kind}:${editor.format}` : editor.kind, editor);
    return this;
  }

  /**
   * The editor for a field: the extension's when the field names one and the resolver provides it, else the built-in
   * one of its kind and format, else its kind, else none.
   */
  find(field: Pick<FieldDef, "kind" | "format"> & { editor?: string | null | undefined }): FieldEditor | undefined {
    const builtIn = (field.format ? this.entries.get(`${field.kind}:${field.format}`) : undefined) ?? this.entries.get(field.kind);
    if (field.editor && this.extensionEditor) {
      const chosen = this.extensionEditor(field, builtIn);
      if (chosen !== undefined) return chosen;
    }
    return builtIn;
  }

  /** A copy of this registry with a resolver for extension editors. */
  withExtensionEditor(extensionEditor: ExtensionEditorResolver): EditorRegistry {
    const copy = new EditorRegistry(extensionEditor);
    for (const [key, editor] of this.entries) copy.entries.set(key, editor);
    return copy;
  }

  kinds(): string[] {
    return [...this.entries.keys()];
  }
}
