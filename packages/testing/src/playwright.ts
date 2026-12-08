// The Playwright fixtures (docs/spec/11-dx-testing.md#front-end-aronia-cmstesting):
//
//   import { aroniaTest } from "@aronia-cms/testing/playwright";
//   export const test = aroniaTest<Schema>({ site: "main", sandbox: { type: "landingPage", parent: seed.refs.home, fields: (name) => ({ slug: name, heading: name }) } });
//
// Each worker gets a changeset of its own and a preview token for it; every test's browser context carries the token
// (the front end's preview cookie), so the site it opens shows that worker's drafts over published content and no
// other worker's. `cms` writes there (or, with `published: true`, into the worker's published sandbox subtree) and
// cleans up after the test. The worker's end abandons its changeset, deletes its sandbox and revokes the token.

import { test as base, expect } from "@playwright/test";
import type { SchemaShape } from "@aronia-cms/client";
import type { DefinedPlan } from "./plan.js";
import { Cms, AroniaSession, PREVIEW_COOKIE, type LeftoverOptions, type AroniaTestingOptions, type Sandbox, type SandboxOptions, type WorkerSpace } from "./session.js";

export { expect };

export interface AroniaFixtureOptions<S extends SchemaShape> extends AroniaTestingOptions {
  /** Where each worker's sandbox subtree goes (needed only by tests that publish: `cms.create(…, { published: true })`, `sandbox`). */
  sandbox?: SandboxOptions<S>;
}

export interface AroniaTestFixtures<S extends SchemaShape> {
  /** Writes into the worker's changeset (or published into its sandbox), cleaned up after the test. */
  cms: Cms<S>;
  /** Whether the test's browser context views the site through the worker's preview token. Default true; `test.use({ aroniaPreview: false })` shows published content only. */
  aroniaPreview: boolean;
}

export interface AroniaWorkerFixtures {
  /** The worker's changeset and preview token. */
  aronia: WorkerSpace;
  /** The worker's published sandbox subtree (opened on first use, deleted when the worker ends). */
  sandbox: Sandbox;
}

/** The test function with the Aronia fixtures. */
export function aroniaTest<S extends SchemaShape>(options: AroniaFixtureOptions<S>) {
  return base.extend<AroniaTestFixtures<S>, AroniaWorkerFixtures>({
    aronia: [
      async ({}, use, workerInfo) => {
        const worker = await new AroniaSession(options).openWorker(`worker ${workerInfo.workerIndex}`);
        try {
          await use(worker);
        } finally {
          await worker.close();
        }
      },
      { scope: "worker" },
    ],
    sandbox: [async ({ aronia }, use) => use(await aronia.sandbox(options.sandbox)), { scope: "worker" }],
    aroniaPreview: [true, { option: true }],
    context: async ({ context, aronia, aroniaPreview, baseURL }, use) => {
      if (aroniaPreview) {
        if (!baseURL) throw new Error("Set use.baseURL in playwright.config: the preview cookie is the front end's.");
        // What the front end's handshake (/__aronia/preview) sets: the worker's preview token, HttpOnly.
        await context.addCookies([{ name: PREVIEW_COOKIE, value: aronia.previewToken, url: baseURL, httpOnly: true }]);
      }
      await use(context);
    },
    cms: async ({ aronia }, use) => {
      const cms = new Cms<S>(aronia, options.sandbox);
      try {
        await use(cms);
      } finally {
        await cms.cleanup();
      }
    },
  });
}

/**
 * Global setup that removes earlier runs' leftovers (a crashed worker's changeset and sandbox,
 * `AroniaSession.cleanupLeftovers`; `leftovers: false` skips it) and applies the seed plan (idempotent: its ids are
 * deterministic, so applying it again repairs what drifted). In `global-setup.ts`:
 * `export default aroniaGlobalSetup(seed, { site: "main" });`.
 */
export function aroniaGlobalSetup(seed: DefinedPlan, options: AroniaTestingOptions & { leftovers?: LeftoverOptions | false }): () => Promise<void> {
  return async () => {
    const session = new AroniaSession(options);
    if (options.leftovers !== false) await session.cleanupLeftovers(options.leftovers ?? {});
    await session.applyPlan(seed);
  };
}
