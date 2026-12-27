# npm packages

- `@aronia-cms/client/authoring` is generated from `docs/openapi/authoring.v1.json`: after regenerating the OpenAPI
  document, run `pnpm --filter @aronia-cms/client gen:authoring` and commit `packages/client/src/authoring.gen.ts` (a test
  fails while it is stale).
- An npm version enters `pnpm-lock.yaml` three days after its release at the earliest (`minimumReleaseAge`; a frozen install fails on a newer one): the urgent exception is in
  [CONTRIBUTING.md](../CONTRIBUTING.md#dependencies).
