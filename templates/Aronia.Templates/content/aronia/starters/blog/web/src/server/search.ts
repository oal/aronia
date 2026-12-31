import { createServerFn } from "@tanstack/react-start";
import { cacheAtMost, withRequest } from "@aronia-cms/tanstack-start/server";
import { cms } from "./cms";
import { readSearch, searchAddress, type SearchResult } from "./searchData";

/** The search page's data for the unprefixed /search address. */
export const searchPosts = createServerFn({ method: "GET" })
  .validator((input: { q: string; path: string }) => ({ q: String(input.q), path: String(input.path) }))
  .handler(({ data }) =>
    withRequest(cms, async (client, preview): Promise<SearchResult | { redirect: string }> => {
      cacheAtMost(0, "SearchPage");
      const { locale, searchUrl } = await searchAddress(client, data.path, preview);
      if (searchUrl !== null && searchUrl !== data.path) return { redirect: searchUrl };
      return { ...(await readSearch(client, data.q, locale)), preview, locale };
    }),
  );
