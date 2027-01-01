# Test a front end with Playwright

Run parallel Playwright tests against a real Aronia host using @aronia-cms/testing, with an isolated changeset per worker.

> **At a glance**
>
> `@aronia-cms/testing` runs Playwright workers in parallel against one running host, giving each worker an isolated previewed changeset and an optional published sandbox.
>
> - Global setup applies a seed plan whose deterministic IDs repair drift on each run. Each worker gets its own changeset and preview token in the `aronia_preview` cookie ([Define the seed](/docs/how-to/test-a-front-end#define-the-seed)).
> - Write tests using the `cms`, `page`, and `sandbox` fixtures. The fixtures require `baseURL` and connect to the host via `ARONIA_URL` and `ARONIA_TOKEN` ([Wire up the fixtures](/docs/how-to/test-a-front-end#wire-up-the-fixtures)).
> - Pass `leftovers: false` or `leftovers: { olderThanMs }` to `aroniaGlobalSetup` to control cleanup of changesets and sandboxes left behind by crashed runs ([Write tests](/docs/how-to/test-a-front-end#write-tests)).

`@aronia-cms/testing` runs [Playwright](https://playwright.dev) tests against a running host and front end. Tests run in parallel against one host without seeing each other's drafts, and published content changes only when a test publishes on purpose:

- Global setup applies a seed plan. Its IDs are deterministic, so running it again repairs any drift without changing other entries.
- Each worker gets its own changeset and a preview token for it. The fixture's `context` sends that token in the `aronia_preview` cookie, the same cookie used by the preview handshake. The site then shows the worker's drafts over published content without exposing other workers' drafts. Contexts you create with `browser.newContext()` do not carry this cookie.
- The `cms` fixture writes into the worker's changeset and removes what the test created or changed afterward, unless you pass `keep: true`.
- Each worker can also use a published sandbox under a parent page you choose. The fixture creates the sandbox on first use, when a test requests the `sandbox` fixture or creates an entry with `published: true`, and deletes it when the worker exits.

For .NET integration tests, see [Test your site](/docs/how-to/testing). For the host's parameters and members, see the [Aronia.Testing reference](/docs/ref/testing).

```sh
npm install -D @aronia-cms/testing @playwright/test
```

## Define the seed

`definePlan` takes a plan typed against your generated `Schema`, so a misspelled type, field, or key fails type-checking. It returns the plan with each key's entry ID in `refs`:

```ts
// e2e/seed.ts
import { definePlan, type Plan } from "@aronia-cms/testing";
import type { Schema } from "../src/aronia.gen";

export const seed = definePlan({
  namespace: "6a0f3c2e-8d41-4b7a-9c5e-2f1d0b8a7e64",
  changeset: { title: "Seed the browser tests" },
  publish: true,
  steps: [
    { create: "page", key: "playground", site: "main", locale: "en", parent: { path: "/" }, fields: { slug: "playground", heading: "Playground" } },
    { create: "page", key: "greeting", site: "main", locale: "en", parent: { $key: "playground" }, fields: { slug: "greeting", heading: "Hello" } },
  ],
} as const satisfies Plan<Schema>);
```

`seed.refs.greeting` uses the step's explicit `id` if you set one. Otherwise, it computes a UUIDv5 from the namespace and key. `deterministicId(namespace, key)` computes that UUIDv5 directly. Pick your own namespace UUID.

## Wire up the fixtures

```ts
// e2e/global-setup.ts
import { aroniaGlobalSetup } from "@aronia-cms/testing/playwright";
import { seed } from "./seed";

export default aroniaGlobalSetup(seed, { site: "main" });
```

```ts
// e2e/fixtures.ts
import { aroniaTest } from "@aronia-cms/testing/playwright";
import { schema, type Schema } from "../src/aronia.gen";
import { seed } from "./seed";

export const test = aroniaTest<Schema>({
  site: "main",
  schema,
  sandbox: { type: "page", parent: seed.refs.playground, locale: "en", fields: (name) => ({ slug: name, heading: `Sandbox ${name}` }) },
});

export { expect } from "@aronia-cms/testing/playwright";
```

In `playwright.config.ts`, set `globalSetup: "./e2e/global-setup.ts"` and `use.baseURL` to the front end's address. The fixtures need `baseURL` to set the preview cookie.

The fixtures connect to the host at `ARONIA_URL` (default `http://localhost:5180`) using the [Authoring API token](/docs/ref/authoring-api) in `ARONIA_TOKEN`. That token must be allowed to write, publish, and create preview tokens. Against a local development host, a loopback-only `Aronia:Authoring:DevelopmentToken` also works (see [Configuration](/docs/ref/configuration)). You can also pass `baseUrl` and `token` directly to `aroniaTest` and `aroniaGlobalSetup`.

## Write tests

```ts
// e2e/site.spec.ts
import { expect, test } from "./fixtures";
import { seed } from "./seed";

test("a draft shows in the worker's preview only", async ({ cms, page, browser }) => {
  await cms.update(seed.refs.greeting, { heading: "Draft heading" }, { locale: "en" });
  await page.goto("/playground/greeting");
  await expect(page.getByRole("heading", { level: 1 })).toHaveText("Draft heading");

  // A browser context of your own has no preview cookie: it sees the published page.
  const visitor = await browser.newContext();
  const published = await visitor.newPage();
  await published.goto("/playground/greeting");
  await expect(published.getByRole("heading", { level: 1 })).toHaveText("Hello");
  await visitor.close();
});

test("published state comes from the worker's sandbox", async ({ cms, sandbox, page }) => {
  await cms.create("page", { slug: "live", heading: "Live in the sandbox" }, { published: true });
  await page.goto(`/playground/${sandbox.name}/live`);
  await expect(page.getByRole("heading", { level: 1 })).toHaveText("Live in the sandbox");
});
```

- `cms.create(type, fields, options)` drafts an entry in the worker's changeset. With `published: true`, it publishes the entry in the sandbox under its root unless you specify `parent`.
- `cms.update(id, fields, options)` edits an entry in the changeset. Field names are checked against the schema.
- `cms.query` is a Query API client that reads through the worker's preview token, matching what the test's browser sees.
- `cms.authoring` is an Authoring API client for any other operation.
- `test.use({ aroniaPreview: false })` turns the preview cookie off, so the browser sees published content only.

> **Tip: Filter listings by your own sandbox**
>
> Sandbox pages are published, so they appear in every worker's listings. A test that counts a listing should filter by its own sandbox (`sandbox.root` or `sandbox.name`) instead of asserting against the whole site.

When a worker exits, the fixture deletes its sandbox, abandons its changeset, and revokes its preview token. If a worker crashes first, those resources stay behind. On the next run, global setup abandons worker changesets from other runs that are older than two hours and deletes their sandboxes. Pass `leftovers: false` to `aroniaGlobalSetup` to skip cleanup, or `leftovers: { olderThanMs }` to change the age threshold.

For a complete test suite built on these fixtures, see `samples/web/e2e` in the Aronia repository.

Source: https://getaronia.com/docs/how-to/test-a-front-end
