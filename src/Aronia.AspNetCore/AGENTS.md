# The host

- Host names (M19-C, [02](../../docs/spec/02-architecture.md#one-process-two-host-names-m19)): `HostNames` (`Aronia.AspNetCore`) decides from configuration
  whether a site, in one locale, and the CMS (`Aronia:Admin:Origin` and the issuer) share an address, and `On(HttpContext)` what answers
  at a request's host; the core asks it through `ISharedAddresses`. Compare host names in ASCII only (`SiteOrigins.Parse`, `IdnHost`):
  `Request.Host` has them decoded. An endpoint of the CMS carries
  `CmsSurface`, one of the rendered site `SiteSurface` (`HostNamesPolicy` takes the others out of routing); what a module maps
  through `IAroniaEndpoints` is the CMS's. An app's own endpoint answers on every name, so what renders the site from one
  (`SitePages.ComponentAsync`) asks `On` itself. `ReservedAddresses` refuses a page at the CMS's addresses, from route planning in
  `Routing`: a new top-level path the host serves joins `ReservedAddresses.Cms`.
- Deploy a host as a single replica ([02](../../docs/spec/02-architecture.md#processes-and-roles)): remote MCP sessions are stateful and the token cache is per
  replica. The Data Protection key ring lives in Postgres (`data_protection_keys`), so sign-ins survive restarts. The blob directory must persist.
- `AgentTools` (`Aronia.AspNetCore`) is what both MCP servers' host side and the admin's assistant do to a tool's input and result: a change there is a change for both.
