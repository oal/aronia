import {
  createTagCollector,
  type BatchableKind,
  type BatchResult,
  type LocaleOf,
  type Query,
  type QueryBuilder,
  type SchemaShape,
  type SiteOf,
  type TagCollector,
} from "@aronia-cms/client";
import { addressLocale } from "@aronia-cms/preview";
import { aroniaOf, type AroniaLocals } from "./locals.js";
import type { PageContext } from "./page.js";

/** A shell's queries by name; an entry may be undefined and is left out of the batch. */
export type ShellQueries = Record<string, Query<unknown, BatchableKind> | undefined>;

/** What a shell's queries are built from: the request's typed builder, its site and its address locale. */
export interface ShellContext<S extends SchemaShape> {
  q: QueryBuilder<S, LocaleOf<S>>;
  site: SiteOf<S>;
  locale: LocaleOf<S>;
}

/** What is around every page, read beside it: queries built from the request's site and locale. */
export interface Shell<S extends SchemaShape, Q extends ShellQueries> {
  readonly queries: (context: ShellContext<S>) => Q;
}

/**
 * Declares the queries around every page, started beside `resolvePage` when it is given `shell` and read by
 * `readShell`: `defineShell<Schema>()(({ q, locale }) => ({ main: q.singleton("menu", { key: "main", locale }) }))`.
 */
export function defineShell<S extends SchemaShape>(): <const Q extends ShellQueries>(queries: (context: ShellContext<S>) => Q) => Shell<S, Q> {
  return (queries) => ({ queries });
}

/** One batch started for a request and shell, with the collector its tags go to. */
interface Started {
  locale: string;
  tags: TagCollector & { readonly tags: readonly string[] };
  answer: Promise<unknown>;
}

/** Started shells by the request or its Aronia locals (an Astro rewrite keeps the latter), then by shell. */
const startedShells = new WeakMap<object, WeakMap<object, Started>>();

function statesFor(key: object): WeakMap<object, Started> {
  let states = startedShells.get(key);
  if (states === undefined) {
    states = new WeakMap();
    startedShells.set(key, states);
  }
  return states;
}

function findShell(request: object | undefined, aronia: object, shell: object): Started | undefined {
  return (request === undefined ? undefined : startedShells.get(request)?.get(shell)) ?? startedShells.get(aronia)?.get(shell);
}

function rememberShell(request: object | undefined, aronia: object, shell: object, started: Started): void {
  statesFor(request ?? aronia).set(shell, started);
  statesFor(aronia).set(shell, started);
}

function startState<S extends SchemaShape, Q extends ShellQueries>(aronia: AroniaLocals<S>, shell: Shell<S, Q>, locale: string): Started {
  const tags = createTagCollector();
  let answer: Promise<unknown>;
  try {
    const queries = shell.queries({
      q: aronia.client.q,
      site: aronia.client.siteId as SiteOf<S>,
      locale: locale as LocaleOf<S>,
    });
    const defined: Record<string, Query<unknown, BatchableKind>> = {};
    for (const [name, query] of Object.entries(queries)) {
      if (query !== undefined) defined[name] = query;
    }
    answer = Object.keys(defined).length === 0 ? Promise.resolve({ meta: { cacheTags: [] } }) : aronia.client.withTags(tags).batch(defined);
  } catch (error) {
    answer = Promise.reject(error);
  }
  // The shell may never be read (a redirect returns without the layout): its rejection must not end the process.
  answer.catch(() => {});
  return { locale, tags, answer };
}

/**
 * Starts the shell's batch for a request and shell, without awaiting it: `resolvePage` calls this once the address's
 * locale is known. The batch tags stay in its own collector until `readShell` copies them to the page.
 */
export function startShell<S extends SchemaShape, Q extends ShellQueries>(
  astro: Pick<PageContext<S>, "request" | "locals">,
  aronia: AroniaLocals<S>,
  shell: Shell<S, Q>,
  locale: string,
): void {
  const request = astro.request ?? astro.locals;
  if (findShell(request, aronia, shell)?.locale === locale) return;
  rememberShell(request, aronia, shell, startState(aronia, shell, locale));
}

/**
 * The shell's answer for the request: one batch however many layouts and templates ask, on the 404 page too. The
 * locale is the page's route's, else the started answer's, else the address's, else the site's default; a started
 * answer in another locale is read again. The answer's tags reach the page in a finally, a failed read's included.
 * Without `resolvePage` having started it, the shell is read here, after the page.
 */
export async function readShell<S extends SchemaShape, Q extends ShellQueries>(astro: PageContext<S>, shell: Shell<S, Q>): Promise<BatchResult<Q>> {
  const aronia = aroniaOf(astro.locals);
  if (aronia.unknownHost) throw aronia.unknownHost;
  const request = astro.request ?? astro.locals;
  let started = findShell(request, aronia, shell);
  let locale = (aronia.page?.route.locale as string | undefined) ?? started?.locale;
  if (locale === undefined) {
    const site = await aronia.client.site();
    const url = aronia.url ?? astro.url;
    const request = { url: url.href, headers: astro.request?.headers ?? { get: () => null } };
    locale = addressLocale(site, request, { path: url.pathname, preview: aronia.preview !== null }) ?? site.defaultLocale;
  }
  if (started === undefined || started.locale !== locale) {
    started = startState(aronia, shell, locale);
    rememberShell(request, aronia, shell, started);
  }
  const state = started;
  try {
    return (await state.answer) as BatchResult<Q>;
  } finally {
    if (state.tags.tags.length > 0) aronia.tags.add(state.tags.tags);
  }
}
