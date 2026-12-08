import {
  editableAttributes,
  editableComponentAttributes,
  type ComponentField,
  type ComponentIn,
  type EditableAttributes,
  type EditableComponent,
  type EditableEntry,
  type FieldPath,
  type PreviewSession,
} from "@aronia-cms/preview";

/** `editable(entry, "heading")`, and `editable.component(entry, "sections", section, "headline")`, bound to preview. */
export interface Editable {
  <E extends EditableEntry>(entry: E, path: FieldPath<E>): EditableAttributes;
  component<E extends EditableEntry, F extends ComponentField<E>, C extends ComponentIn<E, F> & EditableComponent>(entry: E, field: F, component: C, path: FieldPath<C>): EditableAttributes;
}

/**
 * Visual-editing attributes (docs/spec/07-frontend.md#visual-editing) for a request: `data-aronia` in preview, nothing
 * outside it. Whether the page is in preview comes from the request, so it takes the session:
 * `const editable = editableFor(Astro.locals.aronia.preview)`, then `<h1 {...editable(entry, "heading")}>`.
 */
export function editableFor(preview: PreviewSession | null): Editable {
  const active = preview !== null;
  const editable = (<E extends EditableEntry>(entry: E, path: FieldPath<E>) => editableAttributes(entry, path, active)) as Editable;
  editable.component = (entry, field, component, path) => editableComponentAttributes(entry, field, component, path, active);
  return editable;
}
