// The entry editor's address: `/admin/entries/{id}?locale=nb&changeset=…&field=…` (kept apart so the router reads it
// without loading the editor).
export interface EditorSearch {
  locale?: string;
  changeset?: string;
  /** A field to focus when the form opens (a problem in another locale links here). */
  field?: string;
}

export function readEditorSearch(search: Record<string, unknown>): EditorSearch {
  const out: EditorSearch = {};
  for (const key of ["locale", "changeset", "field"] as const) {
    const value = search[key];
    if (typeof value === "string" && value.length > 0) out[key] = value;
  }
  return out;
}
