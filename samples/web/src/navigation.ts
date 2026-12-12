import type { MenuItem } from "./aronia.gen";

/**
 * A link in a menu as the header and footer draw it: a label, where it goes (null for a heading over its children),
 * whether it leaves the site, and the links nested under it.
 */
export interface NavLink {
  key: string;
  label: string;
  href: string | null;
  external: boolean;
  children: NavLink[];
}

/**
 * A menu's items (the built-in `Menu` type's nested `MenuItem`s) as links. An internal link to a page that isn't live
 * here has no URL: the item is left out, unless it has children of its own, when it stays as their heading. A heading
 * whose children are all left out goes too.
 */
export function menuLinks(items: readonly MenuItem[]): NavLink[] {
  return items.flatMap((item): NavLink[] => {
    const children = menuLinks(item.fields.items);
    const link = item.fields.link;
    const href = link?.url ?? null;
    if (href === null && children.length === 0) return [];
    return [{ key: item.key, label: item.fields.label, href, external: link?.kind === "external", children }];
  });
}

/** Whether a link is the current page or a page below it (`/journal` for `/journal/2026/…`), for `aria-current`. */
export function isCurrent(link: NavLink, path: string): boolean {
  if (link.external || link.href === null) return false;
  const href = link.href.replace(/\/+$/, "");
  return path === link.href || (href.length > 0 && path.startsWith(`${href}/`));
}
