// What the Content section reads from the manifest (docs/spec/13-admin.md#content): which types may go where in the
// site's tree, how a drop in the tree becomes an entries.move input, and how the Content index groups the types. These
// are hints that keep refused moves out of the way; the core checks every move and creation again, and its refusals show.
import type { AuthoringInput } from "@aronia-cms/client/authoring";
import { allowedIn, type FormModel, type TypeDef } from "../../model/form.js";

/** The model's redirect type, when it has one. */
export function redirectType(model: FormModel): TypeDef | null {
  return [...model.types.values()].find((type) => type.redirects === true) ?? null;
}

/** The types a redirect may point at: the site's pages and types with a route. The redirect dialog and its suggestion check use this one rule. */
export function redirectTargets(model: FormModel, site: string): TypeDef[] {
  return [...model.types.values()].filter((type) => (type.kind === "page" || type.hasRoute) && allowedIn(type, site));
}

/** Whether a page of `child` may go under a page of `parent` (null: the site's top level), as the manifest's tree rules say. */
export function canPlace(model: FormModel, child: string, parent: string | null): boolean {
  const c = model.types.get(child);
  if (!c?.tree) return false;
  if (parent === null) return c.parentTypes === null;
  const p = model.types.get(parent);
  if (!p?.tree || p.leaf) return false;
  return (p.childTypes === null || p.childTypes.includes(child)) && (c.parentTypes === null || c.parentTypes.includes(parent));
}

/** The page types a new page under `parent` (null: the top level) may have, in the site when one is named (`[AllowedIn]`). */
export function childTypesFor(model: FormModel, parent: string | null, site: string | null = null): TypeDef[] {
  return [...model.types.values()].filter((t) => canPlace(model, t.key, parent) && allowedIn(t, site));
}

/** The types New makes in a site, whatever page is open: its pages, those listed under a page (articles) with them, then its other entries. */
export function newTypesFor(model: FormModel, site: string, may: (type: TypeDef) => boolean): { pages: TypeDef[]; entries: TypeDef[] } {
  const types = [...model.types.values()].filter((t) => t.kind !== "component" && t.kind !== "asset" && t.assetKind === null && !t.singleton && !t.redirects && allowedIn(t, site) && may(t));
  const isPage = (t: TypeDef) => t.kind === "page" || t.hasRoute;
  return { pages: types.filter(isPage), entries: types.filter((t) => !isPage(t)) };
}

/** A page as the tree holds it: enough to place it. */
export interface Placed {
  id: string;
  type: string;
  /** The page it sits under in the tree as loaded (null: the top level). */
  parent: string | null;
}

/** Where a drop (or a keyboard move) puts a page: under a page, or before or after a sibling. */
export type Placement = { kind: "on"; target: string } | { kind: "before" | "after"; target: string };

/**
 * Whether `moving` may go where `placement` says: never on or beside itself, never under its own descendant as far as
 * the loaded tree shows (the core refuses cycles too), and only under a parent the manifest's rules allow.
 */
export function mayPlace(model: FormModel, moving: Placed, placement: Placement, find: (id: string) => Placed | undefined): boolean {
  const target = find(placement.target);
  if (!target || target.id === moving.id) return false;
  const parent = placement.kind === "on" ? target : target.parent === null ? null : find(target.parent);
  if (parent === undefined) return false;
  for (let at: Placed | null | undefined = parent; at; at = at.parent === null ? null : find(at.parent)) {
    if (at.id === moving.id) return false;
  }
  return canPlace(model, moving.type, parent === null ? null : parent.type);
}

/** entries.move's input for a placement, in the layer the tab works in. */
export function moveInput(placement: Placement, find: (id: string) => Placed | undefined, changeset: string | null): Omit<AuthoringInput<"entries.move">, "entry"> {
  const layer = changeset ? { changeset } : { target: "shared" };
  if (placement.kind === "on") return { parent: placement.target, ...layer };
  const target = find(placement.target);
  const parent = target?.parent ?? null;
  return { ...(parent === null ? { root: true } : { parent }), [placement.kind]: placement.target, ...layer };
}

/** How the Content index groups the types: the pages (the tree's and other routed ones), the other entries, assets, settings and menus. */
export interface ContentGroups {
  pages: TypeDef[];
  entries: TypeDef[];
  assets: TypeDef[];
  /** One entry per site: opened directly. */
  singletons: TypeDef[];
  /** One entry per key (menus): listed by key, each opened directly. */
  keyed: TypeDef[];
}

/** The types the Content index lists, grouped; with a site, only those its entries may be in (`[AllowedIn]`). */
export function contentGroups(model: FormModel, label: (key: string) => string, site: string | null = null): ContentGroups {
  const groups: ContentGroups = { pages: [], entries: [], assets: [], singletons: [], keyed: [] };
  for (const type of model.types.values()) {
    if (type.kind === "component" || !allowedIn(type, site)) continue;
    if (type.singleton) (type.singletonKey ? groups.keyed : groups.singletons).push(type);
    else if (type.kind === "asset" || type.assetKind !== null) groups.assets.push(type);
    else if (type.kind === "page" || type.hasRoute) groups.pages.push(type);
    else groups.entries.push(type);
  }
  const byLabel = (a: TypeDef, b: TypeDef) => label(a.key).localeCompare(label(b.key));
  for (const list of Object.values(groups)) list.sort(byLabel);
  return groups;
}

/**
 * The index's groups under All sites: only the entry and asset types whose entries may be shared (belong to no site), as
 * the core lists them (access.mine's `unsited`, the types entries.create takes without a site). The admin holds no rule
 * of its own for it (13, The admin follows the chosen site).
 */
export function sharedGroups(model: FormModel, label: (key: string) => string, shared: ReadonlySet<string>): ContentGroups {
  const all = contentGroups(model, label);
  const keep = (type: TypeDef) => shared.has(type.key);
  return { pages: [], entries: all.entries.filter(keep), assets: all.assets.filter(keep), singletons: [], keyed: [] };
}

/** Whether the site has a tree at all (some type's pages sit in it), or with no site named, whether any may. */
export function hasTree(model: FormModel, site: string | null = null): boolean {
  return [...model.types.values()].some((t) => t.tree && allowedIn(t, site));
}
