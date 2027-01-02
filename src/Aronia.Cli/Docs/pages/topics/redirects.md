# Redirects

Automatic redirects when pages move, manual redirects and 410s, prefix matching, rule precedence, and case folding.

> **At a glance**
>
> Aronia records automatic redirects when published pages move and supports manual `Redirect` entries for legacy paths and `410` retirements.
>
> - Changing a slug, moving a page or collection mount, or renaming a referenced entry's slug records an automatic redirect. Dry-running a live move in the shared draft previews the first 100 changed URLs ([automatic redirects](/docs/topics/redirects#automatic-redirects)).
> - The built-in `Aronia.Navigation.Redirect` type maps `from` to a `Link` with status `301`, `302`, `307`, or `308`. Status `410` retires a path or prefix and returns gone without a target ([manual redirects and 410s](/docs/topics/redirects#manual-redirects-and-410s)).
> - `from` may end in `/*`, cannot include a query or fragment, and is decoded once while keeping `%2F` encoded ([paths, prefixes, and encoding](/docs/topics/redirects#paths-prefixes-and-encoding)).
> - A duplicate source path returns `routeTaken`, a loop returns `redirectLoop`, and live pages win over redirects. A prefix redirect published after an exact redirect can still form an undetected loop ([collisions, loops, and precedence](/docs/topics/redirects#collisions-loops-and-precedence)).
> - Exact matches win before an uppercase path is retried lowercased. Use `dotnet aronia redirects ls` and `dotnet aronia redirects check` to list and trace rules ([addresses in another letter case](/docs/topics/redirects#addresses-in-another-letter-case), [inspecting redirects](/docs/topics/redirects#inspecting-redirects)).

Old addresses keep working in Aronia through automatic redirects when pages move, manual redirects and `410` rules, and case-folded path matching. For tree pages and mounted collections, see [Pages and routes](/docs/topics/routes).

## Automatic redirects

Routes come strictly from published state. Aronia records a redirect from the old URL whenever a published page's slug changes, a page moves in the tree, a collection's mount moves, or a referenced entry such as a category changes its slug. Inbound links continue to resolve to the new address.

A page served by a fallback route in a locale keeps its old fallback address as a permanent redirect when a page above it moves there. If the page later gets a variant of its own in that locale, or the section moves back, its old addresses lead directly to its new one. Dry-running a live move in the shared draft previews the first 100 URLs that will change along with the total count before anything goes live. A move recorded in a changeset returns no `moved` list. It returns only `visibility` when visibility widens.

## Manual redirects and 410s

Every model with pages includes the built-in `Aronia.Navigation.Redirect` entry type for manual redirects, such as legacy URLs from a site migration. It defines `from`, `to` as a `Link`, `status`, and `fromLocale` for host-per-locale sites. `GET /api/query/v1/sites/{site}/resolve` returns redirects as data, such as `{ "kind": "redirect", "location": "…", "status": 301 }`, instead of sending an HTTP redirect response.

A redirect's `to` field is required for redirect statuses `301`, `302`, `307`, and `308`, and refused for `410`. A draft with a missing or unexpected `to` shows a warning, and publishing it fails with `requiredMissing` or `fieldInvalid` on `/fields/to`.

A redirect with status `410` retires a path or prefix permanently without a `to` target. `resolve` returns `{ "kind": "gone", "locale": "en" }`, and front ends answer with HTTP `410` and their not-found page. Unlike route history's `404` `gone` result for an unpublished page, a `410` redirect is explicit and excluded from routes and sitemaps. A `410` also works on a prefix such as `/old-section/*`. It ends a redirect chain instead of continuing it, so another redirect can point to a gone path without forming a loop.

> **Warning: Update front-end packages before publishing a 410**
>
> Older `@aronia-cms/astro` and `@aronia-cms/tanstack-start` packages answer `500` for a gone path, so [update your front-end packages](/docs/how-to/upgrading#3-move-every-package-to-the-new-version) before publishing a `410` redirect.

Redirects under a reserved CMS path cannot be published. See [Reserved URL prefixes](/docs/topics/routes#reserved-url-prefixes).

## Paths, prefixes, and encoding

A redirect's `from` value is a path that may end in `/*` to match everything under a prefix. It accepts any path, including dots and uppercase such as `/v1.2/Old-Page`, so an old address that a slug cannot hold can redirect to a new page.

### Queries and fragments in from

Saving a draft whose `from` path contains a query string or fragment warns with `fieldInvalid` on `/fields/from`, and publishing fails validation. Omit the query or fragment to redirect every request for that path. If a published redirect already has one, it keeps its route and `dotnet aronia doctor` reports `redirectFrom`. Remove the query or fragment and publish again.

### Prefix redirects

A prefix redirect ending in `/*` keeps the rest of the path as requested, including encoded characters. With `/old/*` redirecting to `/new`, `/old/a%3Fb` leads to `/new/a%3Fb`. Case-folded matches lowercase the rest on this site after decoding, so `/Y/%C3%85%41` reaches `/new/%C3%A5a` in one redirect, and keep it unchanged for another host.

A target at or below its prefix does not answer for paths at or below it, including own-origin absolute targets. Case-differing targets such as `/files/*` to `/Files/new` and absolute own-origin URLs may publish. A same-case relative target at or below the prefix is refused with `redirectLoop`. Live redirects keep their routes through schema-plan recomputes.

### Target resolution

The `to` target can include a query string and resolves like a browser URL. From `/news`, the targets `news`, `?page=2`, and `/x/../news` all resolve back to `/news`. A prefix redirect must use a target starting with `/` or a full URL, or validation fails with `fieldInvalid` on `/fields/to`. A redirect that resolves to its own `from` path is refused with `redirectLoop` on `/fields/to`.

### Percent-encoding

Write `from` as you read it, such as `/blåbær` or `/old page`, or percent-encoded as `/bl%C3%A5b%C3%A6r`. Aronia decodes the path once while keeping the text you wrote. Two redirects that decode to the same path collide with `routeTaken`, and a redirect to its own encoded path is refused with `redirectLoop`.

Encode reserved URL characters: `%3F` for `?`, `%23` for `#`, and `%25` for `%`. An encoded slash, `%2F`, stays encoded and is never treated as a slash. A `.` or `..` segment, encoded or not, fails validation with `fieldInvalid`.

## Collisions, loops, and precedence

Redirects belong to their site, so two sites can redirect the same path without colliding or forming loops. Within a single site and locale, a second redirect from the same path returns `routeTaken`. On a host-per-locale site, the same path in a different locale via `fromLocale` is a separate redirect. A redirect that loops back to itself, directly or through other manual or prefix redirects, returns `redirectLoop`.

Case-only self-redirects are allowed so a static file or another app can answer there, such as `/old` to `/OLD` or `/files/*` to `/Files/new`. A retry at or below the target is a miss. A chain through another redirect back to its own path, or a prefix redirect whose target is below its own prefix in the same letter case, is still refused at publish.

> **Warning: A prefix redirect published after an exact redirect can loop undetected**
>
> If an exact redirect sends a path back under a prefix and you publish the prefix redirect afterward, the loop is not detected. For example, if `/new/a` to `/old/a` is already live, publishing `/old/*` to `/new` succeeds and `/old/a` will loop.

### Target locales

A manual redirect resolves its target in the locale of its `from` path and that locale's fallback chain, not the site's default locale. The target only needs to be live in that chain. While a redirect with a target is live, Aronia refuses with `referenced` any publish that removes the target from every locale in that chain. Removing the target from other locales is allowed. A `410` has no target and holds none live.

### Live page precedence

Publishing a redirect from a path with a live page returns `routeTaken`. This includes pages moved there by the same changeset or an earlier scheduled changeset via section, category, or mount. Publishing a page at a path that already redirects or is gone is allowed, and the redirect applies again if the page later moves or is unpublished. A `/*` prefix redirect can cover paths with live pages because it applies only where no page exists.

## Inspecting redirects

To list a site's redirects and trace where an address leads, open [**Redirects** in the admin](/docs/editor-guide/content#redirects) or run the CLI:

```sh
dotnet aronia redirects ls --site main
dotnet aronia redirects check /old-page --site main
```

`redirects check` follows the address on the published site and prints each redirect hop. Agents have the same two operations as the `list_redirects` and `check_address` [MCP tools](/docs/ref/mcp-tools).

## Addresses in another letter case

Paths match exactly first. If a path matches nothing and has an uppercase letter or a locale prefix in another case, Aronia looks it up once more folded in the invariant culture.

When the site's paths include the locale, a first segment that matches a locale prefix ignoring case is rewritten in the site's configured case and looked up in that locale. With locale `nb-NO`, both `/nb-no/veileder` and `/NB-NO/VEILEDER` return a `301` to `/nb-NO/veileder`. When the folded path matches a page, `resolve` returns a `301` to its canonical address. Front ends redirect instead of serving the page under the other case.

### Precedence and loops

Exact matches always win first, whether from a live page, a manual redirect, a `410`, or an earlier route-history address. For example, `/About` follows a manual redirect from `/About`, while `/ABOUT` still finds a page at `/about`. When the folded path matches a manual redirect, `410`, or earlier address, that answer applies as it does at its own path.

A prefix redirect found through the retry lowercases the remaining path on this site after decoding and re-encoding, so `/Y/%C3%85%41` takes one redirect. For another host, it keeps the remaining path as requested. A prefix redirect whose target is at or below its own prefix and at or below the requested path, including own-origin targets, is a miss. A fallback route stays temporary. Redirect mode keeps its status and target, and canonical mode returns a `301` to the fallback route's own address.

A retry whose answer leads back to the requested path is a miss. A direct manual redirect from `/old` to `/OLD` is allowed for a static file or another app, while a chain through another redirect back to its own path is refused as `redirectLoop` at publish. Unpublishing a redirect in a chain can still leave a loop among remaining redirects. For example, if `/B` points elsewhere, `/a` points to `/B`, and `/b` points to `/A`, unpublishing `/B` leaves `/a` and `/b` looping.

### Encoding and diagnostics

Paths are decoded once before case folding, so `/bl%C3%85B%C3%86R` reaches a redirect from `/blåbær`. An encoded slash, `%2F`, and non-UTF-8 bytes stay unchanged. Because slugs are lowercase, a stored path with uppercase outside the site's locale prefix, such as a manual redirect's `from` or an old address, is found only as written. `/old` does not find `/Old`.

The retry works identically across `resolve?path=`, `resolve?url=`, GraphQL, batches, typed reads, preview stacks, and Razor. A matched retry is not counted as missing in statistics.

In the admin and `aronia redirects check`, a retry step reports `origin: letterCase`. A retry that found a page has no entry to open, while one that found a manual redirect opens that redirect's entry. Reserved CMS paths are unchanged, so `/Admin` still belongs to the CMS on a shared hostname.

Source: https://getaronia.com/docs/topics/redirects
