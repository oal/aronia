import { aroniaTest } from "@aronia-cms/testing/playwright";
import { schema, type Schema } from "../src/aronia.gen";
import { seed } from "./seed";

/** The test function: a changeset per worker seen through its preview token, and a published sandbox under the playground. */
export const test = aroniaTest<Schema>({
  site: "main",
  schema,
  sandbox: { type: "landingPage", parent: seed.refs.playground, locale: "en", fields: (name) => ({ slug: name, heading: `Sandbox ${name}` }) },
});

export { expect } from "@aronia-cms/testing/playwright";
