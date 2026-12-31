# npm packages

- `@aronia-cms/client/authoring` is generated from `docs/openapi/authoring.v1.json`: after regenerating the OpenAPI
  document, run `pnpm --filter @aronia-cms/client gen:authoring` and commit `packages/client/src/authoring.gen.ts` (a test
  fails while it is stale).
- An npm version enters `pnpm-lock.yaml` three days after its release at the earliest (`minimumReleaseAge`; a frozen install fails on a newer one): the urgent exception is in
  [CONTRIBUTING.md](../CONTRIBUTING.md#dependencies).
- Node 26's own `fetch` stalls for about half a second on a request after a short pause, on some Linux setups, without Aronia too. A front end that calls the host with
  `@aronia-cms/client` runs on Node 22 or 24 until that is fixed.
- The adapters (`tanstack-start`, `astro`, `react`) take part in the preview protocol: read [preview](preview/AGENTS.md) before you change how one reads a preview session.
- `@aronia-cms/forms` is the one implementation of a visitor form's wire contract: its framework-free root has the body reader, the same-origin rule, the sent cookie, the messages, `createFormEndpoint` and `enhanceForms`; `@aronia-cms/forms/react` draws it for React and `@aronia-cms/forms/astro` (the `components/` folder) draws it for Astro. `packages/razor/src/forms.ts` only imports `enhanceForms`, `@aronia-cms/tanstack-start` and `@aronia-cms/astro` mount `createFormEndpoint`, and `@aronia-cms/forms/server` holds the per-request form scope Astro uses (TanStack Start has its own in `packages/tanstack-start/src/forms.ts`). `tests/fixtures/forms` runs in `packages/forms/test/fixtures.test.ts`: change the cases first, never add a second parser or second status set. The React `Form` reads its post state as a prop (on TanStack Start, `formStateOf` in a server function), so an SSR render and its hydration match; the Astro `Form` reads it from the request's form scope or the sent cookie and query parameter, and each copy takes its `instance` prop (`0` when left out).
