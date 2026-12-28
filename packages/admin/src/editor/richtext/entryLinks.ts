// The `@` menu's rules (docs/spec/13-admin.md#the--menu): where `@` may open, what it searches and what a chosen
// entry becomes. The search is the entry picker's own (entries.search with a query, else entries.find), in the field's
// site and layer, over the types links may point at; the link it makes is an ordinary internal link mark.
import type { AuthoringClient } from "@aronia-cms/client/authoring";
import type { Node } from "@tiptap/pm/model";
import { PluginKey } from "@tiptap/pm/state";
import type { FormContextValue } from "../context.js";
import type { LinkAttrs } from "./LinkPicker.js";

/** The `@` menu's plugin. */
export const ENTRY_LINK = new PluginKey("aroniaEntryLink");

/** The transaction meta of the link's insertion: the menu it replaces must not reopen on the inserted text. */
export const ENTRY_LINK_INSERT = "aroniaEntryLinkInsert";

/** The transaction meta of a value from outside the editor. */
export const EXTERNAL_CHANGE = "aroniaExternal";

/** How long the title read may take before the listed title is used. */
export const TITLE_READ_TIMEOUT_MS = 1500;

/** An entry `@` may link to, as the menu lists it. */
export interface EntryLink {
  id: string;
  type: string;
  title: string | null;
  url: string | null;
  /** The changeset view read it from the shared draft ("shared"), when it did. */
  layer?: string | null;
  /** Whether it is published, as the search lists it. */
  status?: string;
}

/** Where `@` searches: the types links may point at (none: every type), the site and the layer. */
export interface EntryLinkScope {
  types: readonly string[];
  site: string | null;
  changeset: string | null;
}

/** The characters `@` may follow: the start of the text or its line, a space, an opening bracket or a quote. */
export const ENTRY_LINK_PREFIXES: readonly string[] = [" ", "\u00a0", "\t", "(", "[", "{", "\"", "'", "«", "“", "‘", "„", "‹"];

/** entries.search's query limit (SearchEntries.MaxQuery). */
export const ENTRY_LINK_MAX_QUERY = 200;

export const entryLinkItemId = (id: string) => `entry:${id}`;

/** What the menu calls an entry: its title, else Untitled (never the text the link gets). */
export function entryLinkLabel(entry: Pick<EntryLink, "title">, untitled: string): string {
  return entry.title !== null && entry.title.trim().length > 0 ? entry.title : untitled;
}

/**
 * The text a chosen link gets: its title (the one the choosing read in the form's locale, else the one listed), else
 * the query as typed, else the entry's address. Null when there is none (the entry isn't offered then).
 */
export function entryLinkText(title: string | null | undefined, query: string, url: string | null | undefined): string | null {
  if (typeof title === "string" && title.trim().length > 0) return title;
  const typed = query.trim();
  if (typed.length > 0) return typed;
  return typeof url === "string" && url.length > 0 ? url : null;
}

/** Whether the character before `pos` lets `@` open: start of a block, a space, an opening bracket or a quote. */
export function entryLinkPrefixAllowed(doc: Node, pos: number): boolean {
  const $pos = doc.resolve(pos);
  if ($pos.parentOffset === 0) return true;
  // The whole text before the @ in this block, across formatted runs, with a leaf (a hard break) read as a space.
  const before = $pos.parent.textBetween(0, $pos.parentOffset, undefined, " ");
  const last = before.slice(-1);
  return last.length === 0 || ENTRY_LINK_PREFIXES.includes(last);
}

/** The link mark's attributes for an internal link to an entry (as the link picker sets them). */
export function entryLinkAttrs(entry: Pick<EntryLink, "id" | "type" | "url">, title: string | null): LinkAttrs {
  return {
    kind: "internal",
    ref: { id: entry.id, type: entry.type, sys: { title, url: entry.url ?? null } },
  };
}

/**
 * Whether a query typed after `@` keeps the menu open: short enough for entries.search, and not a `/` typed after a
 * space (which is the insert menu's, and one menu is open at a time).
 */
export function entryLinkQueryAllowed(query: string): boolean {
  return query.trim().length <= ENTRY_LINK_MAX_QUERY && !/(^|\s)\//.test(query);
}

/**
 * What `@` offers for a query: the entry picker's search, in the form's site and layer, limited to the types links may
 * point at. An empty query lists the latest edited entries, as the picker does. No locale filter is sent: an entry
 * written in another language must still be found; its title is read in the form's locale when it is chosen.
 */
export async function searchEntryLinks(api: AuthoringClient, scope: EntryLinkScope, query: string, signal?: AbortSignal): Promise<EntryLink[]> {
  const types = scope.types.length > 0 ? [...scope.types] : null;
  const layer = { ...(scope.changeset ? { changeset: scope.changeset } : {}), ...(scope.site ? { site: scope.site } : {}) };
  const options = signal ? { signal } : undefined;
  const q = query.trim();
  const rows =
    q.length > 0
      ? (
          await api.call(
            "entries.search",
            {
              q,
              ...(types ? { type: types } : {}),
              ...layer,
              limit: 20,
            },
            options,
          )
        ).items.map((hit) => hit.entry)
      : (
          await api.call(
            "entries.find",
            {
              ...(types ? { type: types } : {}),
              ...layer,
              sort: "-updatedAt",
              limit: 20,
            },
            options,
          )
        ).items;
  return rows.map((entry) => ({ id: entry.id, type: entry.type, title: entry.title ?? null, url: entry.address ?? null, layer: entry.layer ?? null, status: entry.status }));
}

/**
 * An entry's title in the form's locale, for the link picker: read when choosing, since the search lists entries in any
 * language. The listed title stands where the read fails, finds none or takes too long.
 */
export async function readEntryTitle(api: AuthoringClient, form: Pick<FormContextValue, "model" | "locale" | "changeset">, entry: EntryLink): Promise<string | null> {
  if (form.model.types.get(entry.type)?.localized !== true) return entry.title;
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), TITLE_READ_TIMEOUT_MS);
  try {
    const read = await api.call(
      "entries.get",
      { entry: entry.id, ...(form.locale ? { locale: form.locale } : {}), ...(form.changeset ? { changeset: form.changeset } : {}) },
      { signal: controller.signal },
    );
    return read.sys.title?.trim() ? read.sys.title : entry.title;
  } catch {
    return entry.title;
  } finally {
    clearTimeout(timer);
  }
}
