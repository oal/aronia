# @aronia-cms/testing

[Playwright](https://playwright.dev) fixtures for a site on [Aronia](https://github.com/oal/aronia), an open-source CMS
for people and agents on .NET and PostgreSQL: a seed plan applied in global setup (`definePlan`, typed refs), a
changeset per worker that the browser sees through a preview token, a published sandbox subtree, and a `cms` fixture
that cleans up what a test made. Tests run in parallel against one host without seeing each other's drafts.

```sh
npm install -D @aronia-cms/testing @playwright/test
```

```ts
// e2e/fixtures.ts
import { aroniaTest } from "@aronia-cms/testing/playwright";
import { schema, type Schema } from "../src/aronia.gen";

export const test = aroniaTest<Schema>({ site: "main", schema });
export { expect } from "@aronia-cms/testing/playwright";
```

```ts
test("a draft shows in preview only", async ({ cms, page }) => {
  await cms.update(ref, { heading: "Draft" }, { locale: "en" });
  await page.goto("/about");
  // …
});
```

Aronia is pre-release: APIs may change without notice before 1.0. Documentation, the specification and the source
are at [github.com/oal/aronia](https://github.com/oal/aronia). Licensed under MPL-2.0.
