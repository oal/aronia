# Names

The product is **Aronia**, after the chokeberry: a dark blue-black berry with a violet bloom, which is also where the
admin's Berry palette comes from. One name runs through every surface, with no aliases.

**Names.** .NET: `Aronia.*` projects, namespaces and NuGet packages; the CLI is the `Aronia.Cli` tool with the command
`aronia`, its project file `aronia.json`; the template is `dotnet new aronia`. npm: the scope is `@aronia-cms`, not
`@aronia`, because the unscoped `aronia` package belongs to an unrelated project and npm won't create an organisation
named like someone else's package; the npx wrapper is the unscoped `aronia-cms`, whose command is still `aronia`.
Configuration is `Aronia:…`, environment variables `ARONIA_…`, headers `Aronia-…`, the HTML attribute `data-aronia`.

**Token prefixes** are `ar*_` (`aru_`, `ars_`, `arr_`, `arp_`, `aro_`, `arc_`), so a leaked token is recognisable by secret
scanners. **Diagnostic IDs** are `ARN` (`AR` alone is used by other analyzers). Problem type URLs use
`urn:aronia:problem:` until the project has a domain.

## Considered options

- **The scope `@aronia`:** shorter, but npm refuses an organisation named like an existing unscoped package.
- **Unprefixed tokens:** simpler, but secret scanning and a person reading a log can't tell an Aronia token from noise.
- **`AR` diagnostics:** shorter, but they collide with other analyzers' IDs.
