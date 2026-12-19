# Multi-site: the next step

Aronia serves several sites from one install ([ADR 0012](../adr/0012-multi-site-single-tenant.md), host names in
configuration by [ADR 0029](../adr/0029-site-host-names-in-configuration.md)). The core holds up; the edges don't:
preview has one URL for every site, the TypeScript adapters serve one site per app, most of the admin ignores the site
switcher, a site can't be removed, and adding one misses documents in one case. This plan is what was decided; the
spec pages it names change with the code.

## Who multi-site is for

One organisation's related sites (brands, markets, sub-sites) sharing the model, users, media and deploys. Unrelated
tenants, or teams whose model must move on its own schedule, use separate installs. Say so in 01's non-goals and in ADR
0012's consequences.

## Preview addresses (amend ADR 0029)

- **One setting, per site:** `Aronia:Sites:{site}:PreviewUrl`, and `Aronia:Sites:{site}:Locales:{locale}:PreviewUrl` as an
  override on a `hostPerLocale` site only (refused on other strategies, as `Locales` is).
- **Removed, refused at startup** with a message naming the new key (as the old `Hosts` key is): `Aronia:Admin:PreviewUrl`
  (`AroniaAdminOptions.PreviewUrl`) and `Aronia:Mcp:PreviewUrl` (`McpToolset` options). The CLI's `aronia.json`
  `preview.url` goes too (the CLI reads the host's answer instead), and `aronia doctor` stops checking it.
- **Default:** with no `PreviewUrl`, a site (a `hostPerLocale` site's locale) previews at its own origin plus the standard
  route `/__aronia/preview?path=/#token={token}`; without an origin either, it has no preview and the admin says why.
  This replaces `HostNames.PreviewUrl` ("the first rendered site").
- **The value** is an origin (gets the standard route) or a template containing `{token}`; anything else stops startup.
- **The same-origin check** (`AdminPreviewOriginCheck`) runs for every site's preview origin, derived ones included.
- **The host builds every preview URL:** `sites.list` gives each site's resolved preview template (and per locale beside
  `origins`); `previewTokens.create` returns a ready `url`. The admin, MCP (`McpToolset`), the CLI (`ChangesetCommands`)
  and the assistant use those. The admin's page config no longer carries one `previewUrl`; its CSP `frame-src` lists every
  site's preview origin.
- **Aspire's `WithAronia` and `aronia dev`** set `Aronia__Sites__{site}__PreviewUrl` (they know the starter's site).

## The TypeScript adapters serve several sites

`@aronia-cms/tanstack-start` and `@aronia-cms/astro` pick the site per request in Razor's order (`SitePages.cs`): an
explicit `site` option, else the preview token's site, else the request's host name through `resolve?url=` (cached as
today). Each request gets a client bound to that site (`cms.forSite(site)`); a bare client on a schema with several sites
and no `site` option still throws for calls that need one. The rule lives in `@aronia-cms/preview`'s `resolveOfRequest`.

## Site lifecycle

- **A label:** `[Display("…")]` on the `ISite` class with `.resx` translations, as for types; in the manifest and
  `sites.list` (`label`, `labels`); the admin shows it before the host name. The id never changes.
- **Adding a site** whose locale no other site had: the `AddSite` plan step (`SchemaPlan.PlanSites`) emits
  `RebuildDocuments` for each type that can be a shared entry without variants (`CanBeEntry && !HasVariants`, no
  `AllowedSites`), as `AlterSite` does for an added locale. Without it such entries have no document in the new locale
  (404 by id, empty lists, `null` expansions). No reroute needed.
- **Removing a site** in two steps: the plan refuses while the site has anything live (unpublish it first, through a
  changeset and its review as usual); once nothing is live, `RemoveSite` is a destructive step (`allowDestructive`, a
  confirm token) that deletes the site's entries, drafts, history, routes, route history and redirects, revokes read and
  preview tokens for the site, removes grants limited to it, drops it from webhooks' `sites` (a webhook filtered only to
  it is disabled) and removes its `sites`/`locales` rows. The dry run lists all of it. Its `Aronia:Sites:{site}`
  configuration goes in the same deploy (startup already refuses a site the host doesn't serve). Removing a locale from
  a site follows later, the same way.

## Shared entries under a site limit

The rule as built becomes the stated one: entries of no site are their own place; a grant limited to a site never
changes them, only a grant without a site limit (a types grant on `Author`, say). Write it in 09 and the glossary. The
admin shows such an entry read-only ("Shared across sites") with the reason, from `sys.rights`, instead of failing on save.

## The admin follows the chosen site

- **Follows it, with "All sites":** Home's panels, the Changesets list (a new `site` filter on `changesets.list` in the
  core: changesets that touch the site) and the palette's search (`entries.search` with `site`; shared entries labelled).
- **Across all sites:** the media library, People, System, changeset review.
- **One site's:** Content's page tree, a site's own types, its settings and menus. Under "All sites" Content shows no
  tree but a card per site to open (its root page, what waits for review; Open chooses the site for the whole admin),
  and its index keeps only Assets and the types whose entries may be shared (`access.mine`'s `unsited`).
- The choice stays per tab; "All sites" is the default, and offered at all, only for someone whose grants cover
  several sites.
- Changesets may span sites; the list and the review show the sites a changeset touches.
- Each site has a mark, so sites tell apart at a glance in the switcher, on Content's cards and in the changeset chips:
  its favicon, loaded by the browser from the site's origin (`/favicon.ico`, then `/favicon.svg`; the admin's CSP adds
  the sites' origins to `img-src`), else its letters on one of eight tints picked from its id. All sites has a neutral
  mark.
- The editor's preview uses the entry's site's preview URL from `sites.list` (a shared entry: the chosen site's).

## Deferred

A media host per site, and approval rules per site (four-eyes for one site). Recorded in 12's open decisions.

## Proof

A second site in `samples/` (a docs-like site with its own origin and label), used by `e2e-admin.sh` (switching sites,
previewing each), `e2e-razor.sh`, an adapter fixture serving both sites, and integration tests for adding and removing a
site. The suites on Postgres and SQLite.
