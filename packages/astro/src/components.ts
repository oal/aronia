import { componentEdit, viewFor, type ComponentViewProps, type Edit, type EditableComponent, type EditableEntry } from "@aronia-cms/preview";

/**
 * One Astro component per component type a field allows, for `ComponentList.astro`'s and `ComponentItem.astro`'s `components`:
 * a missing one is a type error, null leaves the type out on purpose.
 */
export type ComponentViews<C extends EditableComponent> = { [K in C["type"]]: ((props: ComponentViewProps<Extract<C, { type: K }>>) => unknown) | null };

/** A component's view and its props, for the `.astro` components that render one (`Component` is null without a view). */
export function componentView(
  components: object,
  component: EditableComponent,
  of: EditableEntry | Edit | undefined,
  field: string | undefined,
  key: string | null,
  active: boolean,
): { Component: ((props: ComponentViewProps<EditableComponent>) => unknown) | null; props: ComponentViewProps<EditableComponent> } {
  return {
    Component: viewFor(components as Record<string, ((props: ComponentViewProps<EditableComponent>) => unknown) | null>, component.type),
    props: { fields: component.fields, componentKey: component.key, edit: componentEdit(of, field, key, component.sys, active) },
  };
}

/** Whether the request is in preview. A page without the middleware (a static one) isn't. */
export function isPreview(locals: object): boolean {
  return ((locals as { aronia?: { preview?: unknown } }).aronia?.preview ?? null) !== null;
}
