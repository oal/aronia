import { isAroniaError } from "@aronia-cms/client";
import { createServerFn } from "@tanstack/react-start";
import { getRequestHeader, getRequestUrl, setResponseHeader } from "@tanstack/react-start/server";
import { withRequest } from "@aronia-cms/tanstack-start/server";
import { localeOfPath, localeOfRequest, type Locale } from "../words";
import { cms } from "./cms";

export interface Menu {
  name: string | null;
  /** The front page's address in the page's language, or null when it has none. */
  home: string | null;
  pages: { id: string; title: string | null; url: string }[];
  locale: Locale;
}

/** The menu is the site's tree in the page's locale: the front page gives the blog its name, the pages under it are the links. */
export const readMenu = createServerFn({ method: "GET" })
  .validator((path: unknown): string => (typeof path === "string" ? path : "/"))
  .handler(
    ({ data: path }): Promise<Menu> =>
      withRequest(cms, async (client, preview) => {
        const url = getRequestUrl();
        let locale = localeOfPath(path);
        try {
          const site = await client.site();
          if (site.urlStrategy === "hostPerLocale") setResponseHeader("Vary", "Host");
          locale = localeOfRequest(
            site,
            { url: url.href, headers: { get: (name) => getRequestHeader(name) ?? null } },
            path,
            preview !== null,
          );
          const tree = await client.run(client.q.tree({ depth: 1, limit: 100, select: { sys: true }, locale }));
          const [front, ...pages] = tree.items;
          return {
            name: front?.sys.title ?? null,
            home: front?.sys.url ?? null,
            pages: pages.map(({ id, sys }) => ({ id, title: sys.title, url: sys.url ?? "/" })),
            locale,
          };
        } catch (error) {
          if (isAroniaError(error, "not_found")) {
            return { name: null, home: null, pages: [], locale };
          }
          throw error;
        }
      }),
  );
