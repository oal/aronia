import { isAroniaError } from "@aronia-cms/client";
import { createServerFn } from "@tanstack/react-start";
import { withRequest } from "@aronia-cms/tanstack-start/server";
import { cms } from "./cms";

export interface Menu {
  name: string | null;
  home: string;
  pages: { id: string; title: string | null; url: string }[];
}

/** The menu is the site's tree: the front page gives the blog its name, the pages under it are the links. */
export const readMenu = createServerFn({ method: "GET" }).handler(
  (): Promise<Menu> =>
    withRequest(cms, async (client) => {
      const items = await client.run(client.q.tree({ depth: 1, limit: 100, select: { sys: true } })).then(
        (tree) => tree.items,
        (error: unknown) => {
          if (isAroniaError(error, "not_found")) return []; // no front page is published yet
          throw error;
        },
      );
      const [front, ...pages] = items;
      return {
        name: front?.sys.title ?? null,
        home: front?.sys.url ?? "/",
        pages: pages.map(({ id, sys }) => ({ id, title: sys.title, url: sys.url ?? "/" })),
      };
    }),
);
