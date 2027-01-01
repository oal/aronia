# The host

- Host names (M19-C, [02](../../docs/spec/02-architecture.md#one-process-two-host-names-m19)): `HostNames` (`Aronia.AspNetCore`) decides from configuration
  whether a site, in one locale, and the CMS (`Aronia:Admin:Origin` and the issuer) share an address, and `On(HttpContext)` what answers
  at a request's host; the core asks it through `ISharedAddresses`. `HostNames` and `SiteOrigins` compare host names in ASCII only
  (`SiteOrigins.Parse`, `IdnHost`): `Request.Host` has them decoded. An endpoint of the CMS carries
  `CmsSurface`, one of the rendered site `SiteSurface` (`HostNamesPolicy` takes the others out of routing); what a module maps
  through `IAroniaEndpoints` is the CMS's. An app's own endpoint answers on every name, so what renders the site from one
  (`SitePages.ComponentAsync`) asks `On` itself. `ReservedAddresses` refuses a page at the CMS's addresses, from route planning in
  `Routing`: a new top-level path the host serves joins `ReservedAddresses.Cms`.
- Endpoints restricted by host name ([02](../../docs/spec/02-architecture.md#one-process-two-host-names-m19)): `RequireHostName(host, port?)`
  adds one `HostNameMetadata`, and `HostNamePolicy` (order -999, registered in `AddAronia`) reads an endpoint's last metadata and
  takes non-matching endpoints out of routing so the next endpoint answers. A second `RequireHostName` call on the same endpoint
  replaces the first, as with `RequireHost`: one host per endpoint. A name without a port matches any port; a name with a port
  matches the request's explicit port, or the request scheme's default port (80 for http, 443 for https) when the Host header names
  none, and wins over the same name without a port. Names are compared case-insensitively in Unicode through `IdnMapping.GetUnicode`,
  so IDN names match in ASCII or Unicode form; IPv6 addresses keep their brackets. Use it instead of `RequireHost`, which throws on
  IPv6 hosts.
- Deploy a host as a single replica ([02](../../docs/spec/02-architecture.md#processes-and-roles)): remote MCP sessions are stateful and the token cache is per
  replica. The Data Protection key ring lives in Postgres (`data_protection_keys`), so sign-ins survive restarts. The blob directory must persist.
- `AgentTools.Contract.cs` is the tool contract of the remote MCP server, the admin's assistant and the CLI's stdio server ([Aronia.Mcp](../Aronia.Mcp/AGENTS.md)); `AgentTools.cs` is the host's part.
