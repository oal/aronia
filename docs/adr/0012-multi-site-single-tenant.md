# Multi-site, one tenant

One installation serves several sites (host names, locales, trees) that share users, content types, media and
shared entries. There is no hard tenant isolation. This matches how .NET CMS customers run several brands or
markets on one installation. Hard multi-tenancy (tenant ids everywhere, isolated users and models) is a different
product, aimed at SaaS hosting.

## Consequences

- Schemas avoid assumptions that would block adding a tenant id later (no global uniqueness that should be
  per-tenant), but no tenant column is added now.
- Site-scoped grants cover "this team only edits this site".
