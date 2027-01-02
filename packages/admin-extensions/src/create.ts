// The create dialogs an extension's section can open (ADR 0047, docs/spec/13-admin.md#extensions): a new entry and a
// new redirect, made through the admin's own dialogs. The admin decides who may create, picks the layer, writes a path
// that was counted decoded as a redirect's `from`, and opens what was made.
/** What was made, and the changeset it is in (null: the shared draft). */
export interface MadeEntry {
  readonly id: string;
  readonly type: string;
  readonly locale: string | null;
  readonly changeset: string | null;
}

/** What the New entry dialog begins with. */
export interface NewEntryValues {
  /** The dialog's heading, in the admin's language. */
  heading: string;
  title?: string | undefined;
  /** The site's default when left out, or when the site doesn't have it. */
  locale?: string | null | undefined;
}

/** What the New redirect dialog begins with. */
export interface NewRedirectValues {
  /** The path asked for, decoded, as statistics.missing gives it, from its first "/". Never encode it: the admin does. */
  path: string;
  /** The language the path is in, when known. */
  locale?: string | null | undefined;
  /** The page chosen to begin with. `note` says why, until another is chosen. */
  suggestion?: { id: string; type: string; title: string | null; note?: string | undefined } | null | undefined;
}

/** Opens the admin's New entry dialog. Resolves as the dialog closes, to what was made or null. The admin opens what was made: don't navigate. */
export type OpenNewEntry = (values: NewEntryValues) => Promise<MadeEntry | null>;

/** Opens the admin's New redirect dialog. Resolves as the dialog closes, to what was made or null. The admin opens what was made: don't navigate. */
export type OpenNewRedirect = (values: NewRedirectValues) => Promise<MadeEntry | null>;
