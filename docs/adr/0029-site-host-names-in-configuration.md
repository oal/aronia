# Site host names in configuration, never in the database

A site's **origin** (`https://www.example.com`: where it is public) and its **aliases** (other host names it answers
on, which redirect to the origin) are read from the environment's configuration, `Aronia:Sites:{site}:Origin` and
`Aronia:Sites:{site}:Aliases`, and from nowhere else. They are not content, not part of the model's code, and never
stored in the database. The admin shows them (Settings → Sites) but can't change them; the Query API publishes the
origin (`GET /sites`) so front ends build canonical links, sitemaps and `robots.txt` from it instead of hard-coding a
domain. Whether a site may be indexed (`Indexable`) is configuration too, and defaults to true only in a production
environment.

**Why not in the database.** The same database moves between environments: production is restored into staging, and
environment sync pulls content into a developer's database (docs/spec/11-dx-testing.md#environment-sync). Aronia's
restored mode exists so that nothing a copied database holds reaches out from the wrong environment. Host names stored
with the content would travel with it: a staging host restored from production would answer as `www.example.com`,
write production URLs into its sitemaps and canonical links (and let them be indexed), and pick sites by production's
host names. Configuration belongs to the environment, so each one names its own origin and a copy changes nothing.

## Considered options

- **Host names on the site, in the database (Optimizely's site definitions, Wagtail's `Site` records, Umbraco's
  culture and hostnames, WordPress's `siteurl` and `home`).** Editors can change them without a deploy, but every
  restore into another environment needs a fix-up afterwards (a script, a search-and-replace over the database, or a
  person remembering), and forgetting it leaks production URLs into staging, or staging's into production. Aronia would
  need a post-restore step that restored mode can't do for you.
- **Values from the environment (Craft's site base URLs as `$PRIMARY_SITE_URL`, Statamic's `APP_URL` in `sites.yaml`).**
  The database may name a variable, but the value is the environment's. This is the same choice one step removed;
  Aronia's sites are already declared in code, so the only per-environment part, the host names, goes straight into
  configuration with nothing in the database at all.
- **Host names in the model's code (`[Site]`).** Shared by every environment, which is exactly what host names aren't.

## Consequences

- Changing a site's origin or aliases is a configuration change and a restart, not an edit. Nobody without access to
  the host's configuration can point a site somewhere else.
- `GET /sites` changes only on restart, so it is cached like other configuration reads.
- A restored or synced database needs nothing done to its sites: the host it runs under already names its own.
- `aronia doctor` warns when a production host serves a site without an origin.
- Per-locale origins (the `hostPerLocale` URL strategy) extend the same configuration
  (`Aronia:Sites:{site}:Locales:{locale}:Origin` and `:Aliases`, a section per locale so a locale can have aliases
  too), and `GET /sites` answers with `origins` per locale as it already did, so the shape a front end reads didn't
  change. A site with a host per locale refuses the site-level `Origin` and `Aliases`, and other sites refuse
  `Locales`, so a setting can't be ignored silently.
- **Preview addresses follow the same rule** (amended with the multi-site plan, docs/plans/multi-site.md). Where a site
  is previewed is per site and per environment, so it is `Aronia:Sites:{site}:PreviewUrl` (and
  `Aronia:Sites:{site}:Locales:{locale}:PreviewUrl` on a site with a host per locale, refused on other strategies as
  `Locales` is), never stored. The value is an origin, to which the standard route `/__aronia/preview?path=/#token={token}`
  is added, or a URL with `{token}`; anything else stops startup. Without it a site previews at its origin with the
  standard route (a site the host renders itself without an origin, on the CMS's address), and without an origin it
  has no preview. This replaces the one preview URL for every site (`Aronia:Admin:PreviewUrl`, `Aronia:Mcp:PreviewUrl`
  and `aronia.json`'s `preview.url`), which couldn't serve several sites: the old keys stop startup with a message
  naming the new one. The host builds every preview link (`sites.list`'s `preview` and `previews`,
  `preview.createToken`'s `url`), so the admin, MCP, the CLI and the assistant never put one together themselves; the
  admin's CSP frames every site's preview origin, and the same-origin warning is checked per site.
