import { withRequest } from "@aronia-cms/tanstack-start/server";
import { createServerFn } from "@tanstack/react-start";
import { ArticleDetails, type ArticleDetailsResult } from "../graphql/article";
import { cms } from "./cms";

/**
 * The article page's details through GraphQL: the typed `graphql` call sends the trusted document's id in production
 * (its text in development), with the preview token in preview; its cache tags (the article's and its author's and
 * tags' `e:` tags) join the response's Cache-Tag beside resolvePage's, as a REST call's do.
 */
export const articleDetails = createServerFn({ method: "GET" })
  .validator((input: unknown): { id: string; locale: string } => {
    const { id, locale } = (input ?? {}) as { id?: unknown; locale?: unknown };
    if (typeof id !== "string" || !/^[0-9a-f-]{36}$/.test(id) || typeof locale !== "string" || !/^[a-z]{2}(-[A-Z]{2})?$/.test(locale)) {
      throw new TypeError("articleDetails needs an entry id and a locale.");
    }
    return { id, locale };
  })
  // In the request's site: the client is bound to it, but a GraphQL root field reads the site its arguments name.
  .handler(({ data }): Promise<ArticleDetailsResult> =>
    withRequest(cms, async (client) => (await client.graphql(ArticleDetails, { ...data, site: client.siteId })).data),
  );
