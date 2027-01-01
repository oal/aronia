import type { JsonLdContext, JsonLdInput, JsonLdPieces } from "@aronia-cms/client";
import { componentEdit, viewFor, type ComponentViewProps, type Edit, type EditableComponent, type EditableEntry, type FieldHolding } from "@aronia-cms/preview";

/** Extra props a component view may take, besides the `fields`, `componentKey` and `edit` the list supplies itself. */
export type ComponentViewExtras = object;

/** What a component view's `jsonLd` gets: its fields, the page's JSON-LD context, and the component it is for. */
export type ComponentJsonLd<C extends EditableComponent> = (fields: C["fields"], context: JsonLdContext, component: C) => ReturnType<JsonLdPieces>;

/** A component view: an Astro component for one component type, which may add nodes to the page's structured data with `jsonLd`. */
export type ComponentView<C extends EditableComponent, P extends ComponentViewExtras = {}> = ((props: ComponentViewProps<C> & P) => unknown) & { jsonLd?: ComponentJsonLd<C> };

/**
 * Gives a component view its `jsonLd`, for the template's `componentJsonLd` to collect with `componentJsonLd()`.
 * Astro components have no class to override, so the component is returned with `jsonLd` attached to it.
 */
export function defineComponentView<C extends EditableComponent, P extends ComponentViewExtras = {}>(
  component: (props: ComponentViewProps<C> & P) => unknown,
  jsonLd: ComponentJsonLd<C>,
): ComponentView<C, P> {
  return Object.assign(component, { jsonLd });
}

/** The keys a list or item supplies itself, which extra props may not replace (a type error). */
type ReservedComponentViewProps = "fields" | "componentKey" | "edit";

/**
 * `P` with any reserved key turned into `never`: used as `P`'s constraint so extra props may be any object type,
 * including a named interface, but may not replace the props the list supplies (`fields`, `componentKey`, `edit`).
 */
export type CheckedComponentViewExtras<P> = { [K in keyof P]: K extends ReservedComponentViewProps ? never : P[K] };

/** The views checked against `P`, without the reserved-key rejection that could get in the way of inference. */
type ComponentViewMap<C extends EditableComponent, P extends ComponentViewExtras = {}> = {
  [K in C["type"]]: ComponentView<Extract<C, { type: K }>, P> | null;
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

/** A view that may carry `jsonLd`, as {@link ComponentView} does: a component function, with `jsonLd` or without it. */
export type ComponentJsonLdRegistry = Readonly<Record<string, { readonly jsonLd?: ComponentJsonLd<any> } | ((...args: never[]) => unknown) | null | undefined>>;

/**
 * The nodes the views of a component or a list of them add to the page's structured data, in render order: a view's
 * `jsonLd(fields, context, component)` is called like a template's `jsonLd`, and one without it adds nothing. A view with
 * nested components calls this for them in its own `jsonLd`, after its own node.
 */
export function componentJsonLd<C extends EditableComponent>(
  items: C | readonly C[] | null | undefined,
  components: ComponentJsonLdRegistry,
  context: JsonLdContext,
): JsonLdInput[] {
  const list: readonly C[] = items == null ? [] : Array.isArray(items) ? items : [items as C];
  const nodes: JsonLdInput[] = [];
  for (const item of list) {
    if (!item?.fields) continue;
    const view = viewFor(components as ComponentJsonLdRegistry, item.type) as { readonly jsonLd?: ComponentJsonLd<any> } | null;
    const given = view?.jsonLd?.(item.fields, context, item);
    const pieces = (Array.isArray(given) ? given : [given]) as readonly (JsonLdInput | null | undefined)[];
    for (const piece of pieces) {
      if (piece) nodes.push(piece);
    }
  }
  return nodes;
}
