// The entry editor's address: `/admin/entries/{id}?locale=nb&changeset=…&mode=edit&field=…` (kept apart so the router reads
// it without loading the editor).

/**
 * What the person does with the entry on the stage (docs/spec/13-admin.md#modes): goes around the site (where a page opens),
 * edits it, or translates it beside another language.
 */
export type EditorMode = "browse" | "edit" | "translate";

const MODES: readonly EditorMode[] = ["browse", "edit", "translate"];

export interface EditorSearch {
  locale?: string;
  changeset?: string;
  /** Left out for the mode the entry opens in; going from entry to entry keeps it (the router). */
  mode?: EditorMode;
  /** A field to focus when the form opens (a problem in another locale links here). */
  field?: string;
}

/** The entry an admin path opens, or null on another page. */
export function entryInPath(pathname: string): string | null {
  const raw = /^(?:\/admin)?\/entries\/([^/]+)\/?$/.exec(pathname)?.[1];
  if (raw === undefined) return null;
  try {
    return decodeURIComponent(raw);
  } catch {
    return raw;
  }
}

export function readEditorSearch(search: Record<string, unknown>): EditorSearch {
  const out: EditorSearch = {};
  for (const key of ["locale", "changeset", "field"] as const) {
    const value = search[key];
    if (typeof value === "string" && value.length > 0) out[key] = value;
  }
  const mode = MODES.find((known) => known === search["mode"]);
  if (mode) out.mode = mode;
  return out;
}
