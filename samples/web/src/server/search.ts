import { withRequest } from "@aronia-cms/tanstack-start/server";
import { createServerFn } from "@tanstack/react-start";
import { schema } from "../aronia.gen";
import { cms } from "./cms";

/** The longest search the form sends. */
export const maxQueryLength = 100;

const limit = 20;

/** A page that matched. */
export interface FoundPage {
  id: string;
  title: string;
  url: string;
}

/**
 * The request's site's pages that match `q`, best first, in the default locale (null before a search): titles weigh
 * more than an article's text. Authors and tags match too but have no page, so only page types are asked for, each site's
 * own.
 */
export const searchPages = createServerFn({ method: "GET" })
  .validator((q: unknown): string => {
    if (typeof q !== "string") throw new TypeError("searchPages needs what to search for.");
    return q;
  })
  .handler(({ data: q }) =>
    withRequest(cms, async (client, preview) => {
      let pages: FoundPage[] | null = q === "" ? null : [];
      let more = false;
      // Nothing the form sends is longer or has a NUL, but an address can: those find nothing.
      if (q !== "" && q.length <= maxQueryLength && !q.includes("\0")) {
        const locale = schema.sites.main.defaultLocale;
        const options = { locale, limit, select: { heading: true } } as const;
        const found = client.siteId === "docs"
          ? await client.search(q, { ...options, type: ["docPage", "landingPage"] })
          : await client.search(q, { ...options, type: ["article", "newsPage", "landingPage"] });
        pages = found.items.flatMap(({ id, sys }) => (sys.url === null ? [] : [{ id, title: sys.title ?? sys.url, url: sys.url }]));
        more = found.next !== null;
      }
      return { pages, more, preview };
    }),
  );
