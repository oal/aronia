// The comments of the entries a page shows, in as few calls as they take.
import type { AuthoringInput, AuthoringResult } from "@aronia-cms/client/authoring";
import { MAX_COMMENT_MARKS } from "../editor/preview/link.js";
import { PAGE, type Comment } from "./model.js";

type List = (input: AuthoringInput<"comments.list">) => Promise<AuthoringResult<"comments.list">>;

/** More calls than `MAX_COMMENT_MARKS` comments take: a page of the list ends early where the entries are large. */
const CALLS = 10;

/** All there are on the first entry (the page's own), and of the others as many as a page marks. */
export async function readPage(list: List, entries: readonly string[]): Promise<Comment[]> {
  const own = entries[0];
  const read = async (of: readonly string[], enough: (items: number, calls: number) => boolean) => {
    const items: Comment[] = [];
    let cursor: string | null = null;
    let calls = 0;
    do {
      const page: AuthoringResult<"comments.list"> = await list({ entries: [...of], limit: PAGE, ...(cursor ? { cursor } : {}) });
      items.push(...page.items);
      cursor = page.next;
      calls++;
    } while (cursor !== null && !enough(items.length, calls));
    return { items, all: cursor === null };
  };
  if (own === undefined) return [];
  if (entries.length === 1) return (await read([own], () => false)).items;
  const { items, all } = await read(entries, (count, calls) => count >= MAX_COMMENT_MARKS || calls >= CALLS);
  // The list goes by the entries' ids, so the page's own may come after where it was cut.
  return all ? items : [...(await read([own], () => false)).items, ...items.filter((c) => c.entry.id !== own)];
}
