import { componentEdit, viewFor, type ComponentViewProps, type Edit, type EditableComponent, type EditableEntry } from "@aronia-cms/preview";

/** Extra props a component view may take, besides the `fields`, `componentKey` and `edit` the list supplies itself. */
export type ComponentViewExtras = { fields?: never; componentKey?: never; edit?: never; [key: string]: unknown };

/**
 * One Astro component per component type a field allows, for `ComponentList.astro`'s and `ComponentItem.astro`'s `components`:
 * a missing one is a type error, null leaves the type out on purpose. A view may declare the extra props it needs in `P`.
 */
export type ComponentViews<C extends EditableComponent, P extends ComponentViewExtras = {}> = {
  [K in C["type"]]: ((props: ComponentViewProps<Extract<C, { type: K }>> & P) => unknown) | null;
};

/**
 * A component's view and its props, for the `.astro` components that render one and for an app that writes the loop
 * itself (`Component` is null without a view). `extra` is spread on the props after its own `fields`, `componentKey` and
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
    Component: viewFor(components as Record<string, ((props: ComponentViewProps<EditableComponent> & Record<string, unknown>) => unknown) | null>, component.type) as
      | ((props: ComponentViewProps<EditableComponent> & Record<string, unknown>) => unknown)
      | null,
    props: { fields: component.fields, componentKey: component.key, edit: componentEdit(of, field, key, component.sys, active), ...extra },
  };
}

/** Whether the request is in preview. A page without the middleware (a static one) isn't. */
export function isPreview(locals: object): boolean {
  return ((locals as { aronia?: { preview?: unknown } }).aronia?.preview ?? null) !== null;
}
