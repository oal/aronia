import { componentEdit, viewFor, type ComponentViewProps, type Edit, type EditableComponent, type EditableEntry, type FieldHolding } from "@aronia-cms/preview";

/** Extra props a component view may take, besides the `fields`, `componentKey` and `edit` the list supplies itself. */
export type ComponentViewExtras = object;

/** The keys a list or item supplies itself, which extra props may not replace (a type error). */
type ReservedComponentViewProps = "fields" | "componentKey" | "edit";

/**
 * `P` with any reserved key turned into `never`: used as `P`'s constraint so extra props may be any object type,
 * including a named interface, but may not replace the props the list supplies (`fields`, `componentKey`, `edit`).
 */
export type CheckedComponentViewExtras<P> = { [K in keyof P]: K extends ReservedComponentViewProps ? never : P[K] };

/** The views checked against `P`, without the reserved-key rejection that could get in the way of inference. */
type ComponentViewMap<C extends EditableComponent, P extends ComponentViewExtras = {}> = {
  [K in C["type"]]: ((props: ComponentViewProps<Extract<C, { type: K }>> & P) => unknown) | null;
};

/**
 * One Astro component per component type a field allows, for `ComponentList.astro`'s and `ComponentItem.astro`'s `components`:
 * a missing one is a type error, null leaves the type out on purpose. A view may declare the extra props it needs in `P`.
 */
export type ComponentViews<C extends EditableComponent, P extends ComponentViewExtras = {}> =
  [Extract<keyof P, ReservedComponentViewProps>] extends [never] ? ComponentViewMap<C, P> : never;

/** Extra props for a list's or item's views: an object, or one per item. */
export type ComponentViewPropsOption<C, P extends ComponentViewExtras> = P | ((item: C) => P);

/** `ComponentList.astro`'s props: the field's value, views, and extra props for each view. */
export type ComponentListProps<C extends EditableComponent, O extends EditableEntry | Edit, P extends ComponentViewExtras = {}> = {
  /** The field's value. */
  items: readonly C[] | null | undefined;
  /** What the field is in: the entry, or the `edit` the component around it got. */
  of: O;
  /** The field (`"sections"`), so the components' fields can be edited on the page. */
  field: FieldHolding<O, readonly EditableComponent[]>;
  /** The Astro component for each component type the field allows: a missing one is a type error, null leaves it out on purpose. */
  components: ComponentViewMap<C, NoInfer<P>>;
  /** Extra props for each view, spread after its own: an object, or a function of the item. Not `fields`, `componentKey` or `edit`. */
  props?: ComponentViewPropsOption<C, P>;
};

/** `ComponentItem.astro`'s props: the field's component, views, and extra props for the view. */
export type ComponentItemProps<C extends EditableComponent, O extends EditableEntry | Edit, P extends ComponentViewExtras = {}> = {
  /** The field's value. */
  value: C | null | undefined;
  /** What the field is in: the entry, or the `edit` the component around it got. */
  of: O;
  /** The field (`"factBox"`), so the component's fields can be edited on the page. */
  field: FieldHolding<O, EditableComponent>;
  /** The Astro component for each component type the field allows: a missing one is a type error, null leaves it out on purpose. */
  components: ComponentViewMap<C, NoInfer<P>>;
  /** Extra props for each view, spread after its own: an object, or a function of the item. Not `fields`, `componentKey` or `edit`. */
  props?: ComponentViewPropsOption<C, P>;
};

/**
 * A component's view and its props, for the `.astro` components that render one and for an app that writes the loop
 * itself (`Component` is null without a view, and for a shared component past what an entry's read expands, which has no fields). `extra` is spread on the props after its own `fields`, `componentKey` and
 * `edit` (as `ComponentList.astro`'s `props`, which may not replace those three).
 */
export function viewOf(
  components: object,
  component: EditableComponent,
  of: EditableEntry | Edit | undefined,
  field: string | undefined,
  key: string | null,
  active: boolean,
  extra: object = {},
): { Component: ((props: ComponentViewProps<EditableComponent> & Record<string, unknown>) => unknown) | null; props: ComponentViewProps<EditableComponent> & Record<string, unknown> } {
  return {
    Component: component.fields
      ? (viewFor(components as Record<string, ((props: ComponentViewProps<EditableComponent> & Record<string, unknown>) => unknown) | null>, component.type) as
          | ((props: ComponentViewProps<EditableComponent> & Record<string, unknown>) => unknown)
          | null)
      : null,
    props: { fields: component.fields, componentKey: component.key, edit: componentEdit(of, field, key, component.sys, active), ...extra },
  };
}

/** Whether the request is in preview. A page without the middleware (a static one) isn't. */
export function isPreview(locals: object): boolean {
  return ((locals as { aronia?: { preview?: unknown } }).aronia?.preview ?? null) !== null;
}
