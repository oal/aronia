# Admin extensions run in the admin's page

A package, or the host's own project, can add to the admin: first editors for fields, later sections and places inside the admin's own pages. **An admin
extension is a script the host serves and the admin loads into its own page, with the admin's React and a small public API.**

## Considered options

- **An iframe per extension.** It keeps a faulty or hostile script away from the admin, but a field editor in a frame has its own focus order, sizes, overlays and
  styles, and every value crosses by message. The isolation buys little: the package's .NET code already runs inside the host.
- **Build the admin from source with the site's extensions in it.** One build and no loading, but every site then needs Node and a build of the admin, and an
  upgrade of Aronia can break that build.
- **Describe editors as data the admin draws.** Safe and stable, and too narrow for what a custom editor is for.
- **Scripts that import the shared modules from fixed addresses** instead of through an import map. It needs no change to the content security policy. But a tab
  opened before an upgrade would load the new version's React beside its own, and hooks then fail.

## Decision

- **React and the API are shared through an import map** in the admin's page. An extension's built files import `react` and `@aronia-cms/admin-extensions` by
  name, and the map leads to this build's files. The host allows the map by its hash in the content security policy. Everything else an extension uses, it
  brings itself. After an upgrade an old tab can't load the old files and falls back.
- **The host knows an extension before any of its code runs.** Its registration in C# names what it adds, and the files its build made name the version of the API
  they were built for. The admin's start is the same size with ten extensions as with none.
- **A script runs with all that the signed-in person may do**, approval within the step-up window included. So extensions come only from the host's code and its
  packages. None can be installed or uploaded in the admin.
- **The API has a version of its own.** The admin refuses an extension built for another one. The admin's own components aren't in the API unless they are
  put there on purpose.
- **An extension adds no field kinds.** A custom editor edits a value of a kind the core knows, so storage, validation, the APIs, generated types and comparison work
  without the extension. Rich text, references, files and lists with keyed items keep their editors, which carry rules the core depends on.
- **A section is at `/admin/{extension}`.** An extension declares one section in C# with its titles, icon and the operations that show it, and a section named as one of the admin's own addresses
  is refused at startup. The admin serves it at one route, gives its component the rest of the address, and offers its own links and hooks for moving inside it.

## Consequences

- An editor that is missing, fails to load, was built for another version or throws gives way to the built-in one. Content never depends on an extension.
  A section has no built-in page to give way to: when it fails, the admin says so, and the content stays reachable through the API and the CLI.
- The router, React Aria and React Query are never shared. The admin offers components and hooks of its own instead, so a package's dependencies
  don't tie the admin's versions.
- The content security policy stays `'self'`. An extension that needs another origin, such as a map's tiles, goes through an endpoint of the host until there is
  a setting for it, which the host's configuration and not the package will decide.
- The API is experimental, and may break in any release, until one of Aronia's own packages has used it over several. `Aronia.Forms` is meant to be that package.
- Changing React's major version in the admin is a new version of the API.
