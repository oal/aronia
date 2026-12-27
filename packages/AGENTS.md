# npm packages

- `@aronia-cms/client/authoring` is generated from `docs/openapi/authoring.v1.json`: after regenerating the OpenAPI
  document, run `pnpm --filter @aronia-cms/client gen:authoring` and commit `packages/client/src/authoring.gen.ts` (a test
  fails while it is stale).
- An npm version enters `pnpm-lock.yaml` three days after its release at the earliest (`minimumReleaseAge`; a frozen install fails on a newer one): the urgent exception is in
  [CONTRIBUTING.md](../CONTRIBUTING.md#dependencies).
- Node 26's own `fetch` stalls for about half a second on a request after a short pause, on some Linux setups, without Aronia too. A front end that calls the host with
  `@aronia-cms/client` runs on Node 22 or 24 until that is fixed.
- The adapters (`tanstack-start`, `astro`, `react`) take part in the preview protocol: read [preview](preview/AGENTS.md) before you change how one reads a preview session.
