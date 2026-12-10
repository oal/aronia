import type { ComponentType, ReactNode } from "react";
import type { EntryOf, ResolvedEntry, SchemaShape } from "@aronia-cms/client";
import { stegaClean } from "@aronia-cms/preview";

/** What a template gets: the typed entry, and the resolved page around it (route, breadcrumbs). */
export interface TemplateProps<S extends SchemaShape, K extends S["pageTypes"]> {
  entry: EntryOf<S, K>;
  page: ResolvedEntry<EntryOf<S, S["pageTypes"]>>;
}

/** Page-head data a template derives from its entry. The title comes from `sys.title` unless it gives one. */
export interface TemplateHead {
  title?: string;
  description?: string | null;
}

/** A template: a component, optionally with a `head` function for its entry type. */
export type Template<S extends SchemaShape, K extends S["pageTypes"]> = ComponentType<TemplateProps<S, K>> & {
  head?: (entry: EntryOf<S, K>) => TemplateHead;
};

/** One template per page type: a page type without one is a type error, unless the registry has a `fallback`. */
export type Templates<S extends SchemaShape> =
  | { [K in S["pageTypes"]]: Template<S, K> }
  | ({ [K in S["pageTypes"]]?: Template<S, K> } & { fallback: Template<S, S["pageTypes"]> });

/**
 * Declares the template registry, keyed on the entry's `type` (docs/spec/07-frontend.md#routing-one-catch-all-route):
 * `defineTemplates<Schema>()({ article: ArticlePage, … })`.
 */
export function defineTemplates<S extends SchemaShape>() {
  return <T extends Templates<S>>(templates: T): T => templates;
}

// The registry is keyed on `type`, so the entry and its template always match. TypeScript can't correlate the two
// through the union, hence this one cast.
function templateFor<S extends SchemaShape>(templates: Templates<S>, type: string): Template<S, S["pageTypes"]> {
  const registry = templates as Record<string, Template<S, S["pageTypes"]> | undefined>;
  const template = registry[type] ?? registry["fallback"];
  if (!template) throw new Error(`There is no template for the page type '${type}'.`);
  return template;
}

/** Renders the template for the page's entry type. */
export function PageTemplate<S extends SchemaShape>({ templates, page }: { templates: Templates<S>; page: ResolvedEntry<EntryOf<S, S["pageTypes"]>> }): ReactNode {
  const Template = templateFor(templates, page.entry.type);
  return <Template entry={page.entry} page={page} />;
}

/**
 * The page's head data: the template's `head`, over the entry's title. Works for every page type. What it returns goes
 * outside the body, so it carries no stega marks (docs/spec/07-frontend.md#stega).
 */
export function pageHead<S extends SchemaShape>(templates: Templates<S>, page: ResolvedEntry<EntryOf<S, S["pageTypes"]>>): { title: string | null; description: string | null } {
  const own = templateFor(templates, page.entry.type).head?.(page.entry) ?? {};
  return stegaClean({ title: own.title ?? page.entry.sys.title, description: own.description ?? null });
}
