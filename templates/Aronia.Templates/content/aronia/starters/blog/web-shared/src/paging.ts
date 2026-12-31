/**
 * Numbered pages of a list, for the TanStack Start and Astro front ends. AroniaStarter.Cms/Paging.cs holds the same rules
 * for Razor. The first page has no ?page= in its address.
 */

/** The Query API's largest offset (Aronia:Query:MaxOffset, default 10 000): change this with it. */
export const MAX_OFFSET = 10_000;

/** The most pages a list can have, given whether its first page shows a lead post: the last page the offset limit reaches. */
export function maxPages(lead: boolean): number {
  return lead
    ? (MAX_OFFSET >= 7 ? 2 + Math.floor((MAX_OFFSET - 7) / 9) : 1)
    : 1 + Math.floor(MAX_OFFSET / 9);
}

/**
 * The page a request asks for: 1 without ?page=, and null when the value isn't a positive number without leading zeros
 * (or has more than five digits).
 */
export function pageNumber(value: string | null | undefined): number | null {
  if (value === null || value === undefined) return 1;
  if (!/^[1-9][0-9]{0,4}$/.test(value)) return null;
  return Number(value);
}

/** What to skip and take for a page: page 1 takes 7 with a lead (9 without), every other page takes 9. */
export function sliceOf(page: number, lead: boolean): { offset: number; limit: number } {
  if (page <= 1) return { offset: 0, limit: lead ? 7 : 9 };
  return { offset: lead ? 7 + (page - 2) * 9 : (page - 1) * 9, limit: 9 };
}

/** How many pages a list of `total` entries has, at most what the offset limit reaches. */
export function pageCount(total: number, lead: boolean): number {
  const pages = lead
    ? (total <= 7 ? 1 : 1 + Math.ceil((total - 7) / 9))
    : Math.max(1, Math.ceil(total / 9));
  return Math.min(pages, maxPages(lead));
}

/**
 * The pages to show: the first, the last, and the current page with one on each side. A gap of one page shows that
 * page's number; a longer gap is null (shown as an ellipsis).
 */
export function pageLinks(page: number, pages: number): (number | null)[] {
  const shown = [...new Set([1, pages, page - 1, page, page + 1])]
    .filter((n) => n >= 1 && n <= pages)
    .sort((a, b) => a - b);
  const links: (number | null)[] = [];
  shown.forEach((n, i) => {
    const prev = shown[i - 1];
    if (prev !== undefined) {
      if (n - prev === 2) links.push(prev + 1);
      else if (n - prev > 2) links.push(null);
    }
    links.push(n);
  });
  return links;
}

/** The query for a page: ?page=n, or null for page 1 (its address has no ?page=). */
export function pageQuery(page: number): string | null {
  return page > 1 ? `?page=${page}` : null;
}
