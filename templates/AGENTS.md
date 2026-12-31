# The project template and starters

- The template's content (`templates/Aronia.Templates/content/aronia`) is a real project named `AroniaStarter` (the
  template's `sourceName`) with Aronia versions written as `0.0.0-aronia`, which packing replaces with the package's
  version. After a change to the starter model, regenerate its committed `aronia.schema.json` and `web/src/aronia.gen.ts`
  (build a generated project, or `aronia codegen --manifest … --out …`; `CodegenTests` and the E2E fail while they are
  stale), and rewrite its skill with `ARONIA_E2E_UPDATE=1 scripts/e2e-template.sh`.
- npm package changes that the starter uses need the template E2E, which nightly runs (the sample front end uses the workspace packages,
  the starter the packed tarballs).
- The Razor starter is in the template's `AroniaStarter.Cms` (`App.razor`, `Layouts`, `Templates`, `wwwroot`; left out of the other front ends).
  `ARONIA_E2E_TPL_ONLY=razor scripts/e2e-template.sh` proves it alone, in about a minute.
- The blog starter (`--starter blog`, with any front end) is the template's `starters/blog/`, laid over the rest by a second source in `template.json`:
  it holds only files that differ, and a base file it replaces must be in the base source's `(blog)` excludes. Shared files differ by `//#if (blog)`.
  The same site is written three times (`AroniaStarter.Cms`, `web`, `web-astro`): a change to what it shows is a change to all three. `web-shared/` (the
  generated types and the numbered-paging rules, `paging.ts`) goes to both JavaScript front ends, and `AroniaStarter.Cms/Paging.cs` holds the same paging rules for
  Razor. The stylesheet and font they use are the Razor host's (`wwwroot/`), copied to `web/src/styles/`.
  Its model is `AroniaStarter.Model` with a manifest, GraphQL schema and skill of its own. After a change there, `ARONIA_E2E_UPDATE=1
  ARONIA_E2E_TPL_ONLY=blog scripts/e2e-template.sh` writes them back; without `ARONIA_E2E_UPDATE` it is the proof, and
  `ARONIA_E2E_TPL_ONLY=blog-razor` (`-tanstack`, `-astro`, `-none`) runs one front end, and `ARONIA_E2E_TPL_HOLD=<file>` keeps
  the seeded blog running while the file exists. No model type is called `Blog`: it would clash with the namespace of a project named
  `Acme.Blog`, which is what those passes make.
- The template E2E's last pass is the Astro starter (`--frontend astro`, the template's `web-astro/` renamed to `web/`):
  built, `astro check`ed and `astro build`ed, then run under `aronia dev` (page, 404, preview with an `Origin` header on
  the handshake's form post, no page cache under the dev server, a publish seen on the next request). Its AppHost is built, not run. Astro 7
  starts `astro dev` in the background when it detects a coding agent (`CLAUDECODE` and friends), which looks like a
  crash to Aspire and `aronia dev`: the starter's `dev` script is `astro dev --ignore-lock`, which stays in the
  foreground. Under load a source-built SDK sometimes crashes a build ("Internal CLR error"); the scripts that build source
  `scripts/build-retry.sh`, which runs a build again only for that crash, at most three retries.
- What users are meant to copy belongs in the template, which is MIT-0; the samples and the docs are MPL-2.0 ([ADR 0027](../docs/adr/0027-mpl-2-0-with-mit-0-templates.md)).
