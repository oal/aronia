import { createElement, Fragment, type ComponentType, type ReactNode } from "react";
import { componentEdit, viewFor, type ComponentViewProps, type Edit, type EditableComponent, type EditableEntry, type FieldHolding } from "@aronia-cms/preview";
import { usePreview } from "./preview.js";

/** One view per component type the field allows: a missing one is a type error, null leaves the type out on purpose. */
export type ComponentViews<C extends EditableComponent> = { [K in C["type"]]: ComponentType<ComponentViewProps<Extract<C, { type: K }>>> | null };

export interface ComponentListProps<C extends EditableComponent, O extends EditableEntry | Edit> {
  /** The field's value. */
  items: readonly C[] | null | undefined;
  /** What the field is in: the entry, or the `edit` the component around it got. */
  of: O;
  /** The field (`"sections"`), so the components' fields can be edited on the page. */
  field: FieldHolding<O, readonly EditableComponent[]>;
  components: ComponentViews<C>;
}

/**
 * The components of a component field, each rendered by its view (docs/spec/07-frontend.md#component-views):
 * `<ComponentList items={entry.fields.sections} of={entry} field="sections" components={{ hero: Hero, quote: Quote }} />`.
 */
export function ComponentList<C extends EditableComponent, O extends EditableEntry | Edit>({ items, of, field, components }: ComponentListProps<C, O>): ReactNode {
  const active = usePreview() !== null;
  return createElement(Fragment, null, ...(items ?? []).map((item) => view(item, components, componentEdit(of, field, item.key, item.sys, active))));
}

export interface ComponentItemProps<C extends EditableComponent, O extends EditableEntry | Edit> {
  /** The field's value. Nothing renders when there is none. */
  value: C | null | undefined;
  /** What the field is in: the entry, or the `edit` the component around it got. */
  of: O;
  /** The field (`"factBox"`), so the component's fields can be edited on the page. */
  field: FieldHolding<O, EditableComponent>;
  components: ComponentViews<C>;
}

/** The component of a field that holds one, rendered by its view: `<ComponentItem value={entry.fields.factBox} of={entry} field="factBox" components={{ factBox: FactBox }} />`. */
export function ComponentItem<C extends EditableComponent, O extends EditableEntry | Edit>({ value, of, field, components }: ComponentItemProps<C, O>): ReactNode {
  const active = usePreview() !== null;
  return value ? view(value, components, componentEdit(of, field, null, value.sys, active)) : null;
}

function view(item: EditableComponent, components: object, edit: Edit): ReactNode {
  const View = viewFor(components as Record<string, ComponentType<ComponentViewProps<EditableComponent>> | null>, item.type);
  return View ? createElement(View, { key: item.key, fields: item.fields, componentKey: item.key, edit }) : null;
}
