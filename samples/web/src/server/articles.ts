import type { EntryList, Selected } from "@aronia-cms/client";
import { withRequest } from "@aronia-cms/tanstack-start/server";
import { createServerFn } from "@tanstack/react-start";
import type { Schema } from "../aronia.gen";
import { cms } from "./cms";

/** What the journal and the front page show of an article: the typed `select` below narrows the listing to these fields. */
const latestSelect = { heading: true, summary: true, publishedOn: true, kind: true, hero: true } as const;

/** An article as the journal's listing returns it. */
export type LatestArticle = Selected<Schema, "article", typeof latestSelect>;

/**
 * The newest articles in a locale, for the journal and the front page: a listing through the query engine, newest
 * first, with only the fields the cards show (a typed `select`: the result type has those fields and nothing else). Its
 * cache tags (the listing's `l:main:article:{locale}` and each article's `e:` tag) are added to the response's
 * `Cache-Tag` beside the page's own from `resolvePage` (`withRequest` merges the tags of every server function a
 * request calls), and in preview it lists the preview stack.
 */
export const latestArticles = createServerFn({ method: "GET" })
  .validator((locale: unknown): string => {
    if (typeof locale !== "string" || !/^[a-z]{2}(-[A-Z]{2})?$/.test(locale)) {
      throw new TypeError("latestArticles needs a locale such as en or nb.");
    }
    return locale;
  })
  .handler(({ data: locale }): Promise<EntryList<LatestArticle>> =>
    withRequest(cms, (client) =>
      client.entries("article", {
        locale: locale as Schema["sites"]["main"]["locales"],
        sort: ["-publishedOn"],
        limit: 10,
        select: latestSelect,
      }),
    ),
  );
