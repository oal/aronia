# @aronia-cms/astro

- `@aronia-cms/astro` (`packages/astro`): TS in `src/` (built to `dist/`), the `.astro` components in `components/`
  (shipped as source; they import `../dist/…`, so build before testing). Its tests run a static Astro build of
  `test/fixture` over `test/fake-cms.ts` in a child process (`test/build-fixture.mjs`; spawn it asynchronously, the
  fake answers from the test's process) twice, the second from the change feed. `@astrojs/check` needs TypeScript 5 or
  6, so the starter pins TypeScript 6 for `astro check`; the workspace stays on TypeScript 7.
- The forms endpoint is in the middleware (`aroniaMiddleware(cms, { forms: { … } })`), on top of `@aronia-cms/forms`'s `createFormEndpoint`. The posted page is drawn with `context.rewrite(new Request(pageUrl, { method: "GET", … }))` inside `withFormRequestScope` from `@aronia-cms/forms/server`, so the site's whole middleware chain runs for it and the request's post never leaves that scope; its cache bypass includes `currentFormPost() !== null`. Astro has no public API to tell a page route from an endpoint before rendering, so an endpoint at a posted page address runs as a GET of that address. The fixture site and its tests are `test/forms-fixture/`, `test/forms-fixture.test.ts` and `test/forms.test.ts`.
