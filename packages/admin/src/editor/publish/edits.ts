// The unpublished edits the publish dialog lists under the entry it was opened from (docs/spec/13-admin.md#publishing):
// entries.find in the shared draft, newest first, a page at a time. An edit is a live entry with draft changes
// (`changed`) or one that isn't live (`draft`); the operation takes one status, so two lists are read and merged.
import { useCallback, useEffect, useRef, useState } from "react";
import type { AuthoringClient, AuthoringResult } from "@aronia-cms/client/authoring";

export type Edit = AuthoringResult<"entries.find">["items"][number];

/** How many rows a list shows at first, and adds with Show more. */
export const ROWS = 5;
const PAGE = 20;
/** How many reads one Show more may take when most of what it reads is listed elsewhere. */
const READS = 4;

export interface EditsScope {
  site: string | null;
  /** `me`, or null for everyone's. */
  editedBy: "me" | null;
}

export class EditsPager {
  readonly #api: AuthoringClient;
  readonly #scope: EditsScope;
  readonly #lists = (["changed", "draft"] as const).map((status) => ({ status, items: [] as Edit[], cursor: null as string | null, done: false }));

  constructor(api: AuthoringClient, scope: EditsScope) {
    this.#api = api;
    this.#scope = scope;
  }

  /** The next entries `keep` lets through, newest first, and whether there may be more. */
  async next(keep: (edit: Edit) => boolean): Promise<{ items: Edit[]; more: boolean }> {
    const items: Edit[] = [];
    let reads = 0;
    while (items.length < ROWS) {
      const empty = this.#lists.filter((l) => l.items.length === 0 && !l.done);
      if (empty.length > 0) {
        if (reads++ === READS) break;
        await Promise.all(empty.map((l) => this.#read(l)));
        continue;
      }
      const newest = this.#lists.filter((l) => l.items.length > 0).sort((a, b) => Date.parse(b.items[0]!.updatedAt) - Date.parse(a.items[0]!.updatedAt))[0];
      if (newest === undefined) break;
      const edit = newest.items.shift()!;
      // One language live and another not: in both lists.
      if (keep(edit) && !items.some((i) => i.id === edit.id)) items.push(edit);
    }
    return { items, more: this.#lists.some((l) => l.items.length > 0 || !l.done) };
  }

  async #read(list: { status: string; items: Edit[]; cursor: string | null; done: boolean }): Promise<void> {
    const { site, editedBy } = this.#scope;
    const page = await this.#api.call("entries.find", {
      status: list.status,
      sort: "-updatedAt",
      limit: PAGE,
      ...(site ? { site } : {}),
      ...(editedBy ? { editedBy } : {}),
      ...(list.cursor ? { cursor: list.cursor } : {}),
    });
    list.items.push(...page.items);
    list.cursor = page.next ?? null;
    list.done = list.cursor === null;
  }
}

export interface EditsList {
  items: readonly Edit[];
  more: boolean;
  loading: boolean;
  error: unknown;
  showMore: () => void;
}

/** One list, read from the start each time `on` turns true. */
export function useEdits(api: AuthoringClient, on: boolean, scope: EditsScope, keep: (edit: Edit) => boolean): EditsList {
  const [state, setState] = useState<Omit<EditsList, "showMore">>({ items: [], more: false, loading: false, error: null });
  const pager = useRef<EditsPager | null>(null);
  const filter = useRef(keep);
  filter.current = keep;
  const read = useCallback(() => {
    const from = pager.current;
    if (from === null) return;
    setState((s) => ({ ...s, loading: true, error: null }));
    from
      .next((edit) => filter.current(edit))
      .then(({ items, more }) => {
        if (pager.current === from) setState((s) => ({ items: [...s.items, ...items.filter((i) => !s.items.some((k) => k.id === i.id))], more, loading: false, error: null }));
      })
      .catch((error: unknown) => {
        if (pager.current === from) setState((s) => ({ ...s, more: true, loading: false, error }));
      });
  }, []);
  const { site, editedBy } = scope;
  useEffect(() => {
    if (!on) return;
    setState({ items: [], more: false, loading: true, error: null });
    pager.current = new EditsPager(api, { site, editedBy });
    read();
    return () => {
      pager.current = null;
    };
  }, [api, on, site, editedBy, read]);
  return { ...state, showMore: read };
}
