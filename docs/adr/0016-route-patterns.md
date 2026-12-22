# Routing by route patterns per content type, materialised on the server

Every routable content type declares a route pattern in C# with a typed builder. `.Parent().Slug()` makes a tree
page. `.MountedAt<SiteSettings>(s => s.NewsPage).Segment(a => a.PublishedOn, "yyyy").Slug()` makes a collection
mounted under a page chosen in site settings. `.Segment(p => p.Category, c => c.Slug)` takes a segment from a
referenced entry. The builder replaced string patterns (`{settings.newsPage}/…`), so renaming a property updates
its routes. Routes are materialised from published
state, with redirects kept from route history. They are recomputed through the reference index when something a
pattern depends on changes. This follows the CMSs with the longest history of routing: Craft's URI format per
section, Prismic's route resolvers, Drupal's Pathauto patterns, WordPress's hierarchical pages plus permalinks.
Headless CMSs that leave routing to the front end (Sanity, Contentful, Strapi) make every front end rebuild link
resolution, sitemaps, redirects and URL↔document mapping. Sanity's Presentation tool needs resolvers in both
directions for that reason.

## Anchors

Every route that isn't a tree page's is stored relative to an **anchor**: the anchor's path plus the rest
(`2027/hello`). There are two kinds of anchor:

- a **mount page**, from `.MountedAt<TSettings>(…)`;
- a **reference prefix**, the part of a pattern up to and including a segment taken from a referenced entry
  (`products/{category.slug}`). It is stored as a non-resolving `anchor` row, keyed by the referenced entry.

A pattern has at most one anchor, and the analyzer reports patterns with two (`ARN0009`). Resolving a path matches
the longest anchor prefix, then looks up the rest. Moving or renaming an anchor (a mount page's path, or a category's
slug) updates one row and adds one **prefix redirect**. It never rewrites every dependent route in the publish
transaction. (Only when another prefix comes to a path that one left does each page the first took from there get a
redirect of its own: [03](../spec/03-content-model.md).)

The first version of this ADR applied this only to mounts, and recomputed every route that used a referenced
entry's slug inside the publish. Renaming a category with 10,000 products would then have rewritten 10,000 routes
and added 10,000 redirects in one transaction, which is the fan-out mounts were designed to avoid.

## Considered options

- **Tree only (as in Optimizely or Umbraco):** simple, but large collections become thousands of children of one page.
- **No routing in the CMS (Sanity, Contentful):** a smaller core, but every front end pays for it.
- **Drop segments from referenced entries:** simpler, but category-shaped URLs are common and worth supporting.

## Consequences

- A route exists only where a page is live in that locale. Fallback routing is an explicit per-site mode
  (`none`, `redirect`, or `canonical` with `rel=canonical`). This matches Umbraco's behaviour and Google's guidance
  on untranslated duplicates.
- Tree pages keep full paths, because subtree moves are rarer and smaller.
- Moving a mount page with 50,000 articles under it, or renaming a category, is a single-row change plus one prefix
  redirect.
