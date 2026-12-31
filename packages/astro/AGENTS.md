# @aronia-cms/astro

- `@aronia-cms/astro` (`packages/astro`): TS in `src/` (built to `dist/`), the `.astro` components in `components/`
  (shipped as source; they import `../dist/…`, so build before testing). Its tests run a static Astro build of
  `test/fixture` over `test/fake-cms.ts` in a child process (`test/build-fixture.mjs`; spawn it asynchronously, the
  fake answers from the test's process) twice, the second from the change feed. `@astrojs/check` needs TypeScript 5 or
  6, so the starter pins TypeScript 6 for `astro check`; the workspace stays on TypeScript 7.
- The forms endpoint is in the middleware (`aroniaMiddleware(cms, { forms: { … } })`), on top of `@aronia-cms/forms`'s `createFormEndpoint`. The posted page is drawn through the middleware's same renderer with `next(new Request(pageUrl, { method: "GET", … }))` inside `withFormRequestScope` from `@aronia-cms/forms/server`; the request's copy numbers and post never leave that scope. The fixture site and its tests are `test/forms-fixture/`, `test/forms-fixture.test.ts` and `test/forms.test.ts`.
