# @aronia-cms/astro

- `@aronia-cms/astro` (`packages/astro`): TS in `src/` (built to `dist/`), the `.astro` components in `components/`
  (shipped as source; they import `../dist/…`, so build before testing). Its tests run a static Astro build of
  `test/fixture` over `test/fake-cms.ts` in a child process (`test/build-fixture.mjs`; spawn it asynchronously, the
  fake answers from the test's process) twice, the second from the change feed. `@astrojs/check` needs TypeScript 5 or
  6, so the starter pins TypeScript 6 for `astro check`; the workspace stays on TypeScript 7.
