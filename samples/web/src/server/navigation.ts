import { isAroniaError } from "@aronia-cms/client";
import { withRequest } from "@aronia-cms/tanstack-start/server";
import { createServerFn } from "@tanstack/react-start";
import { isLocale, type Locale } from "../i18n";
import { cms } from "./cms";

/** A page in a section's navigation: its title and URL. */
export interface SectionPage {
  id: string;
  title: string;
  href: string | null;
}

/** A section of the site (a page below the front page) and the pages directly below it, in the tree's order. */
export interface SectionNav {
  root: SectionPage;
  pages: SectionPage[];
}

/**
 * A section's navigation from the site's tree: `cms.tree` walks the section's page and its children (`depth: 1`),
 * pages through them and nests them, in the editors' order (in preview, the preview stack's tree). Null when the
 * section has no pages below it. Its cache tag (`r:{site}:{locale}`, the locale's route set) joins the page's, so moving,
 * adding or renaming a page purges it.
 */
export const sectionNav = createServerFn({ method: "GET" })
  .validator((input: unknown): { root: string; locale: Locale } => {
    const { root, locale } = (input ?? {}) as { root?: unknown; locale?: unknown };
    if (typeof root !== "string" || !/^[0-9a-f-]{36}$/.test(root) || typeof locale !== "string" || !isLocale(locale)) {
      throw new TypeError("sectionNav needs a page id and one of the site's locales.");
    }
    return { root, locale };
  })
  .handler(({ data }): Promise<SectionNav | null> =>
    withRequest(cms, async (client) => {
      try {
        const { root } = await client.tree({ root: data.root, depth: 1, locale: data.locale, select: { heading: true } });
        if (root.children.length === 0) return null;
        const page = (node: { id: string; sys: { title: string | null; url: string | null } }): SectionPage => ({
          id: node.id,
          title: node.sys.title ?? "",
          href: node.sys.url,
        });
        return { root: page(root), pages: root.children.map(page) };
      } catch (error) {
        // The section's page went away while the page was read: no navigation, rather than no page.
        if (isAroniaError(error, "not_found")) return null;
        throw error;
      }
    }),
  );
