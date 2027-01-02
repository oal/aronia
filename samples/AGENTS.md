# The samples

- `samples/Example.Razor` is the sample site in Razor: the CMS, the admin and the site in one host, over `samples/Example.Cms`'
  model, database and blobs (`dotnet run --project samples/Example.Razor`, http://localhost:5190). A change to what
  `samples/web` shows is a change to both: `scripts/e2e-razor.sh` (checks in `scripts/razor-e2e.mjs`) fails on any difference in
  status, headers, head, structured data, text, links or images that it doesn't name. It also drives the admin's preview pane on
  the Razor site, on the site's origin and another, and runs the published site in Production and without its database. Ports
  55447, 5197 and 3197 (`ARONIA_E2E_RAZOR_{PG_PORT,PORT,WEB_PORT}`); `ARONIA_E2E_RAZOR_ONLY=compare` (`docs`, `look`, `preview`,
  `refused`, `siteonly`, `production`) runs one part (`compare` holds the help centre at `http://docs.localhost:5197` too, `docs` its
  preview with a token of its own site); pictures of both sites in `artifacts/e2e-razor/shots`. The site-only host runs on
  5198 (`ARONIA_E2E_RAZOR_SITE_PORT`).
- `samples/Example.OpeningHoursEditor` is an admin extension as someone outside this repository would write one: it uses only the public
  API (`AddAdminExtension` and `@aronia-cms/admin-extensions`). Both hosts add it, for the landing page's opening hours and the section at `/admin/opening-hours`. Its build embeds
  `admin/dist`, which is never committed.
- After a change to the sample model, regenerate the front end's types:
  `cd samples && dotnet run --project ../src/Aronia.Cli -- codegen`, and commit `samples/web/src/aronia.gen.ts`
  with the manifest. A test fails while it is stale. After an intended change to codegen output, accept the new
  snapshots with `ARONIA_UPDATE_SNAPSHOTS=1` as for the generator.

## Running the sample site

```sh
podman run -d --name aronia-pg -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=aronia_example -p 127.0.0.1:5432:5432 docker.io/library/postgres:18
ConnectionStrings__aronia="Host=localhost;Port=5432;Username=postgres;Password=postgres;Database=aronia_example" \
  dotnet run --project samples/Example.Cms        # http://localhost:5180, Development environment
ConnectionStrings__aronia="Data Source=data/aronia.db" dotnet run --project samples/Example.Cms   # or on a SQLite file, without the first line
```

The sample commits no credentials: set `ConnectionStrings__aronia` (and `Aronia__Authoring__DevelopmentToken` for the Authoring API) in the environment.

The host also serves the review and approval UI at `/admin` (`AddAdmin()`) and the remote MCP server at `/mcp` (`AddMcp()`): without an identity provider its sign-in page offers
the local developer over loopback in development, beside passkeys (`scripts/e2e-mcp.sh` shows a run with a fake OIDC
provider). `aronia users invite` sends the invitation email to the host's log in development (the development sender).
Startup migrates the system schema and applies the model's schema plan. Uploads go to
`samples/Example.Cms/data/blobs` (ignored by git; `Blobs:Root` moves them). The Authoring API takes
`Authorization: Bearer $Aronia__Authoring__DevelopmentToken` (at least 16 characters; the scripts use
`aru_dev_local_example_token`); the Query API needs no token. Remove the container afterwards (`podman rm -f aronia-pg`).

`deploy/kitchensink/` runs the sample as the public demo (Docker Compose behind Dokploy's Traefik, a test environment;
its README has the steps). `cms.Dockerfile` pins the SDK image whose runtime the lock files follow: move its tag when they
move. A new project the host references outside `src/`, or a file a build reads from elsewhere in the repository, needs a
`COPY` there.

The front end (`samples/web`, TanStack Start) reads the host from `ARONIA_URL` (default `http://localhost:5180` in development; a production build doesn't start without it):

```sh
pnpm install && pnpm build                       # at the repository root
pnpm --filter example-web dev                    # Vite dev server (port 3000, or the next free one)
cd samples/web && ARONIA_URL=http://localhost:5180 pnpm start   # the production build, served with srvx on :3000
```

The contact page's form posts to `/__aronia/form`, which sends it on to the CMS with `ARONIA_FORMS_TOKEN`, a service token with the scope `forms:submit` (made with `aronia op tokens.create name="Website forms" kind=service 'scopes=["forms:submit"]' 'roles=["viewer"]' --json`). Without it a send answers 503 and asks the visitor to try again; the page itself still draws.

It renders whatever is published. Seed the sample content from `samples/`:
`dotnet run --project ../src/Aronia.Cli -- login` then `dotnet run --project ../src/Aronia.Cli -- seed` (pages, articles,
authors, tags, the site settings, the `main` and `footer` menus and redirects; applying it again changes nothing). The
first page is the site root `/`.

The sample model has two sites: `main`, the shop's journal, and `docs`, its help centre (`DocsSite`: guides as `docPage`, a type
only it allows, as `article`, `newsPage` and `siteSettings` are main's alone; both use the shared authors and tags). The seed fills
both. Both front ends pick the site by host name: the TanStack site serves main at http://localhost:3000 and the help centre at
http://docs.localhost:3000, the Razor host at http://localhost:5190 and http://docs.localhost:5190 (`*.localhost` is loopback in
browsers and curl; the origins are in each host's `appsettings.Development.json`). With two sites served, Query API reads, GraphQL
root fields and creates of pages, singletons and redirects name their site (`site=main`); the harnesses do.

What users are meant to copy belongs in the template, which is MIT-0; the samples and the docs are MPL-2.0 ([ADR 0027](../docs/adr/0027-mpl-2-0-with-mit-0-templates.md)).
