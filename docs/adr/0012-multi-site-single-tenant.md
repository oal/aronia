# Multi-site, one tenant

One installation serves several sites (host names, locales, trees) that share users, content types, media and
shared entries. There is no hard tenant isolation. This matches how .NET CMS customers run several brands or
markets on one installation. Hard multi-tenancy (tenant ids everywhere, isolated users and models) is a different
product, aimed at SaaS hosting.

## Consequences

- Schemas avoid assumptions that would block adding a tenant id later (no global uniqueness that should be
  per-tenant), but no tenant column is added now.
- Site-scoped grants cover "this team only edits this site".
- Multi-site is for one organisation's related sites (brands, markets, sub-sites): they share the model, users, media
  and deploys, so a model change ships to every site at once. Unrelated tenants, or teams whose model must move on its
  own schedule, use separate installs ([01](../spec/01-vision-scope.md#non-goals)).
- Shared entries belong to no site: every site may refer to them, and only a grant without a site limit changes them
  ([09](../spec/09-security.md#grant-limits-m21)).
- Sites come and go through the schema plan; a site is removed only once nothing of it is live, and then with
  everything it stored ([04](../spec/04-schema.md#removing-a-site)).
