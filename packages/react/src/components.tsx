import { createElement, Fragment, type ComponentType, type ReactNode } from "react";
import type { JsonLdContext, JsonLdInput, JsonLdPieces } from "@aronia-cms/client";
import { componentEdit, viewFor, type ComponentViewProps, type Edit, type EditableComponent, type EditableEntry, type FieldHolding } from "@aronia-cms/preview";
import { usePreview } from "./preview.js";

/** Extra props a component view may take, besides the `fields`, `componentKey` and `edit` the list supplies itself. */
export type ComponentViewExtras = object;

/** What a component view's `jsonLd` gets: its fields, the page's JSON-LD context, and the component it is for. */
export type ComponentJsonLd<C extends EditableComponent> = (fields: C["fields"], context: JsonLdContext, component: C) => ReturnType<JsonLdPieces>;

/** A component view: a React component for one component type, which may add nodes to the page's structured data with `jsonLd`. */
export type ComponentView<C extends EditableComponent, P extends ComponentViewExtras = {}> = ComponentType<ComponentViewProps<C> & P> & { jsonLd?: ComponentJsonLd<C> };

/** The keys a list or item supplies itself, which extra props may not replace (a type error). React's `key` is its own. */
type ReservedComponentViewProps = "fields" | "componentKey" | "edit" | "key";

/** Rejects extra props whose keys are reserved; an empty object when none are. */
type NoReservedComponentViewProps<P> = { [K in Extract<keyof P, ReservedComponentViewProps>]: never };

/** One view per component type the field allows: a missing one is a type error, null leaves the type out on purpose. A view may declare the extra props it needs in `P`. */
export type ComponentViews<C extends EditableComponent, P extends ComponentViewExtras = {}> = {
  [K in C["type"]]: ComponentView<Extract<C, { type: K }>, P> | null;
} & NoReservedComponentViewProps<P>;

/** Extra props for a list's or item's views: an object, or one per item. */
export type ComponentViewPropsOption<C, P extends ComponentViewExtras> = (P | ((item: C) => P)) & NoReservedComponentViewProps<P>;

/** A function's result with reserved keys made impossible; an empty object when it has none. */
type CheckedComponentViewPropsFunction<C, Fn extends (item: C) => unknown> = Fn & ((item: C) => NoReservedComponentViewProps<ReturnType<Fn>>);

/** Rejects a callable `P` so a function passed as `props` is read by its result, never as the props themselves. */
type ObjectComponentViewProps<P> = P extends (...args: never[]) => unknown ? never : P;

export interface ComponentListProps<C extends EditableComponent, O extends EditableEntry | Edit, P extends ComponentViewExtras = {}> {
  /** The field's value. */
  items: readonly C[] | null | undefined;
  /** What the field is in: the entry, or the `edit` the component around it got. */
  of: O;
  /** The field (`"sections"`), so the components' fields can be edited on the page. */
  field: FieldHolding<O, readonly EditableComponent[]>;
  components: ComponentViews<C, NoInfer<P>>;
  /** Extra props for each view, spread after its own: an object, or a function of the item. Not `fields`, `componentKey` or `edit`. */
  props?: ComponentViewPropsOption<C, P>;
  /** Wraps each rendered view (an `<li>`, a `<div>`): gets the view and the item it came from. */
  children?: (view: ReactNode, item: C) => ReactNode;
}

/**
 * The components of a component field, each rendered by its view (docs/spec/07-frontend.md#component-views):
 * `<ComponentList items={entry.fields.sections} of={entry} field="sections" components={{ hero: Hero, quote: Quote }} />`.
 * `props` adds props to each view (an object, or a function of the item) and `children` wraps each rendered view.
 */
export function ComponentList<C extends EditableComponent, O extends EditableEntry | Edit, P extends ComponentViewExtras = {}>(props: ComponentListProps<C, O, P> & { props?: P } & { props?: NoInfer<ObjectComponentViewProps<P>> }): ReactNode;
export function ComponentList<C extends EditableComponent, O extends EditableEntry | Edit, P extends ComponentViewExtras = {}, Fn extends (item: C) => P = (item: C) => P>(
  props: Omit<ComponentListProps<C, O, P>, "components" | "props"> & { props: CheckedComponentViewPropsFunction<C, Fn>; components: ComponentViews<C, P> },
): ReactNode;
export function ComponentList<C extends EditableComponent, O extends EditableEntry | Edit, Fn extends (item: C) => any>(
  props: Omit<ComponentListProps<C, O, ReturnType<Fn>>, "components" | "props"> & { props: Fn; components: ComponentViews<C, ReturnType<Fn>> },
): ReactNode;
export function ComponentList<C extends EditableComponent, O extends EditableEntry | Edit, P extends ComponentViewExtras = {}>({
  items,
  of,
  field,
  components,
  props,
  children,
}: {
  items: readonly C[] | null | undefined;
  of: O;
  field: FieldHolding<O, readonly EditableComponent[]>;
  components: object;
  props?: P | ((item: C) => P);
  children?: (view: ReactNode, item: C) => ReactNode;
}): ReactNode {
  const active = usePreview() !== null;
  return createElement(
    Fragment,
    null,
    ...(items ?? []).filter(hasFields).map((item) => {
      const rendered = view(item, components, componentEdit(of, field, item.key, item.sys, active), extraProps(props, item));
      if (rendered === null || !children) return rendered;
      return createElement(Fragment, { key: item.key }, children(rendered, item));
    }),
  );
}

export interface ComponentItemProps<C extends EditableComponent, O extends EditableEntry | Edit, P extends ComponentViewExtras = {}> {
  /** The field's value. Nothing renders when there is none. */
  value: C | null | undefined;
  /** What the field is in: the entry, or the `edit` the component around it got. */
  of: O;
  /** The field (`"factBox"`), so the component's fields can be edited on the page. */
  field: FieldHolding<O, EditableComponent>;
  components: ComponentViews<C, NoInfer<P>>;
  /** Extra props for the view, spread after its own: an object, or a function of the component. Not `fields`, `componentKey` or `edit`. */
  props?: ComponentViewPropsOption<C, P>;
}

/** The component of a field that holds one, rendered by its view: `<ComponentItem value={entry.fields.factBox} of={entry} field="factBox" components={{ factBox: FactBox }} />`. */
export function ComponentItem<C extends EditableComponent, O extends EditableEntry | Edit, P extends ComponentViewExtras = {}>(props: ComponentItemProps<C, O, P> & { props?: P } & { props?: NoInfer<ObjectComponentViewProps<P>> }): ReactNode;
export function ComponentItem<C extends EditableComponent, O extends EditableEntry | Edit, P extends ComponentViewExtras = {}, Fn extends (item: C) => P = (item: C) => P>(
  props: Omit<ComponentItemProps<C, O, P>, "components" | "props"> & { props: CheckedComponentViewPropsFunction<C, Fn>; components: ComponentViews<C, P> },
): ReactNode;
export function ComponentItem<C extends EditableComponent, O extends EditableEntry | Edit, Fn extends (item: C) => any>(
  props: Omit<ComponentItemProps<C, O, ReturnType<Fn>>, "components" | "props"> & { props: Fn; components: ComponentViews<C, ReturnType<Fn>> },
): ReactNode;
export function ComponentItem<C extends EditableComponent, O extends EditableEntry | Edit, P extends ComponentViewExtras = {}>({
  value,
  of,
  field,
  components,
  props,
}: {
  value: C | null | undefined;
  of: O;
  field: FieldHolding<O, EditableComponent>;
  components: object;
  props?: P | ((item: C) => P);
}): ReactNode {
  const active = usePreview() !== null;
  return value && hasFields(value) ? view(value, components, componentEdit(of, field, null, value.sys, active), extraProps(props, value)) : null;
}

/** Whether a component came with its fields: a shared one past what an entry's read expands is left as stored, without them, and out of the page. */
const hasFields = (item: EditableComponent): boolean => Boolean(item.fields);

function extraProps<C extends EditableComponent, P extends ComponentViewExtras>(props: P | ((item: C) => P) | undefined, item: C): P | undefined {
  return typeof props === "function" ? (props as (item: C) => P)(item) : props;
}

function view(item: EditableComponent, components: object, edit: Edit, extra: object | undefined): ReactNode {
  const View = viewFor(components as Record<string, ComponentType<ComponentViewProps<EditableComponent>> | null>, item.type);
  return View ? createElement(View, { fields: item.fields, componentKey: item.key, edit, ...extra, key: item.key }) : null;
}

/**
 * Gives a component view its `jsonLd`, for the template's `componentJsonLd` to collect with `componentJsonLd()`.
 * A view can also set `View.jsonLd = ...` directly; this keeps the type.
 */
export function defineComponentView<C extends EditableComponent, P extends ComponentViewExtras = {}>(
  component: ComponentType<ComponentViewProps<C> & P>,
  jsonLd: ComponentJsonLd<C>,
): ComponentView<C, P> {
  return Object.assign(component, { jsonLd });
}

/** A view that may carry `jsonLd`, as {@link ComponentView} does: a function component, with `jsonLd` or without it. */
export type ComponentJsonLdRegistry = Readonly<Record<string, { readonly jsonLd?: ComponentJsonLd<any> } | ((...args: never[]) => unknown) | null | undefined>>;

/**
 * The nodes the views of a component or a list of them add to the page's structured data, in render order: a view's
 * static `jsonLd(fields, context, component)` is called like a template's `jsonLd`, and one without it adds nothing. A
 * view with nested components calls this for them in its own `jsonLd`, after its own node.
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
