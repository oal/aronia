import type { Site } from "@aronia-cms/client";
import { addressLocale } from "@aronia-cms/preview";
import { schema, type Schema } from "./aronia.gen";

/**
 * The words the front end writes itself, by locale.
 * To add a language, copy the English block, translate it, and add it to `languages` with its locale code.
 * A locale without a block uses English.
 */
export interface Words {
  blog: string;
  posts: string;
  main: string;
  search: string;
  /** The last part of the search page's address. Lower case: a to z, digits and hyphens, as in a slug. */
  searchPath: string;
  searchLink: string;
  feed: string;
  madeWith: (name: string) => string;
  readNext: string;
  minutes: (count: number) => string;
  photoCredit: (credit: string) => string;
  tagged: string;
  tags: string;
  postsTagged: (label: string) => string;
  tagCount: (count: number) => string;
  nothingHere: string;
  pages: string;
  previous: string;
  next: string;
  pageTitle: (title: string, page: number) => string;
  searchPosts: string;
  searchBestMatches: (count: number) => string;
  searchFound: (count: number) => string;
  pageNotFound: string;
  notFoundLead: string;
  newestPosts: string;
  notFoundOr: string;
  errorTitle: string;
  errorText: string;
}

const en: Words = {
  blog: "Blog",
  posts: "Posts",
  main: "Main",
  search: "Search",
  searchPath: "search",
  searchLink: "search",
  feed: "Feed",
  madeWith: (name) => `${name} is made with Aronia.`,
  readNext: "Read next",
  minutes: (count) => `${count} min read`,
  photoCredit: (credit) => `Photo: ${credit}`,
  tagged: "Tagged",
  tags: "Tags",
  postsTagged: (label) => `Posts tagged ${label}.`,
  tagCount: (count) => (count === 1 ? "1 post" : `${count} posts`),
  nothingHere: "Nothing here yet.",
  pages: "Pages",
  previous: "Previous",
  next: "Next",
  pageTitle: (title, page) => `${title}, page ${page}`,
  searchPosts: "Search posts",
  searchBestMatches: (count) => `The ${count} best matches.`,
  searchFound: (count) =>
    count === 0 ? "Nothing matches that. Try another word, or a tag." : count === 1 ? "1 post found." : `${count} posts found.`,
  pageNotFound: "Page not found",
  notFoundLead: "Nothing is published at this address. Try the ",
  newestPosts: "newest posts",
  notFoundOr: " or a ",
  errorTitle: "Something went wrong",
  errorText: "The page couldn't be loaded. Please try again later.",
};

const languages: Record<string, Words> = {
  en,
};

export function wordsOf(locale: string): Words {
  return languages[locale] ?? languages[locale.split("-")[0] ?? ""] ?? en;
}

/** Whether the last part of a path is any language's word for search: a cheap check before reading the site. */
export function mayBeSearchPath(path: string): boolean {
  const last = path.split("/").pop() ?? "";
  return Object.values(languages).some((words) => words.searchPath === last);
}

export type Locale = Schema["sites"]["main"]["locales"];

const site: { readonly locales: readonly string[]; readonly defaultLocale: string; readonly urlStrategy: string } = schema.sites.main;

/** Whether the request host names the locale and the path does not. */
export const usesHostLocale = site.urlStrategy === "hostPerLocale";

/** The locale a path is in: its prefix on a site that puts locales in paths, else the site's default. */
export function localeOfPath(path: string): Locale {
  const first = path.split("/")[1] ?? "";
  const prefixed = site.urlStrategy === "localePrefix" || site.urlStrategy === "localePrefixExceptDefault";
  return (prefixed && site.locales.includes(first) ? first : site.defaultLocale) as Locale;
}

/** The locale of the page being shown: its entry's, else the address's. */
export function localeOf(page: { entry: { locale: string } } | null | undefined, path: string): Locale {
  return (page?.entry.locale as Locale | undefined) ?? localeOfPath(path);
}

/** The locale of a request before a page is resolved: the request host's on a site with a host per locale, else the path's. */
export function localeOfRequest(
  site: Site,
  request: { url: string; headers: { get(name: string): string | null } },
  path: string,
  preview = false,
): Locale {
  return (addressLocale(site, request, { path, preview }) ?? site.defaultLocale) as Locale;
}

/** A page's URL with an endpoint's name after its path, as Razor's SiteRequest.EndpointUrl does. */
export function endpointUrl(url: string | null | undefined, name: string): string | null {
  if (!url) return null;
  const end = url.search(/[?#]/);
  const path = end < 0 ? url : url.slice(0, end);
  const rest = end < 0 ? "" : url.slice(end);
  return (path.endsWith("/") ? path : `${path}/`) + name + rest;
}
