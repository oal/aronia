// An entry that only a changeset has (docs/spec/13-admin.md#where-edits-go): made there, or moved there as somebody asked
// for approval of it, which leaves an empty draft behind. What is read of it in the shared draft is an empty stand-in.
import type { AuthoringResult } from "@aronia-cms/client/authoring";

type DraftItem = AuthoringResult<"drafts.list">["items"][number];

/** Whether what was read in the shared draft may be such a stand-in: it was never published. */
export function neverPublished({ sys }: Pick<AuthoringResult<"entries.get">, "sys">): boolean {
  return sys.version === null && sys.publishedAt === null && sys.firstPublishedAt === null;
}

/** The changeset that has all there is of a never published entry in this language, by its drafts; null where the shared draft has something. One that was sent goes first. */
export function onlyIn(drafts: readonly DraftItem[], locale: string | null): string | null {
  const own = drafts.filter((d) => d.locale === locale);
  const inside = (items: readonly DraftItem[]) => items.flatMap((d) => (d.changeset === null ? [] : [d.changeset]));
  const holds = (items: readonly DraftItem[]) => items.some((d) => d.changeset === null && d.changedFields.length > 0);
  const found = inside(own).length > 0 ? (holds(own) ? [] : inside(own)) : holds(drafts) ? [] : inside(drafts);
  return (found.find((c) => c.state !== "open") ?? found[0])?.id ?? null;
}
