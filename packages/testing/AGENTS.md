# @aronia-cms/testing

- `@aronia-cms/testing` (`packages/testing`): `definePlan` and the session in `src/` (framework-free, unit-tested against a
  fake Authoring API), the Playwright fixtures in `src/playwright.ts` (`@aronia-cms/testing/playwright`). The sample's suite
  is `samples/web/e2e` (`playwright.config.ts`; vitest only reads `test/`). `scripts/e2e-testing.sh` runs it: Postgres
  in Podman, the sample host seeded, the built front end, `playwright test` with two workers (Chromium's headless shell
  in `ARONIA_E2E_TESTING_PLAYWRIGHT`, default `~/.cache/aronia/playwright`, never in the repo), then checks the workers'
  changesets were abandoned and the sandboxes deleted. Ports 55445, 5195 and 3195 (`ARONIA_E2E_TESTING_*`).
