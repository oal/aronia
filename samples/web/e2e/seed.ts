import { definePlan, type Plan } from "@aronia-cms/testing";
import type { Schema } from "../src/aronia.gen";

/**
 * What the browser tests work on, beside the sample's own seed (samples/seed/plan.yaml, applied first): a playground
 * page under the front page and a page under it. Global setup applies it; applying it again changes nothing.
 */
export const seed = definePlan({
  namespace: "6a0f3c2e-8d41-4b7a-9c5e-2f1d0b8a7e64",
  changeset: { title: "Seed the browser tests" },
  publish: true,
  steps: [
    {
      create: "landingPage",
      key: "playground",
      site: "main",
      locale: "en",
      parent: { path: "/" },
      fields: { slug: "playground", heading: "Playground", summary: "Pages the browser tests work on." },
    },
    { create: "landingPage", key: "greeting", site: "main", locale: "en", parent: { $key: "playground" }, fields: { slug: "greeting", heading: "Hello" } },
  ],
} as const satisfies Plan<Schema>);
