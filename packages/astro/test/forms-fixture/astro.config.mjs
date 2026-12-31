// The forms fixture site (test/forms-fixture.test.ts): an on-demand Astro site with the forms endpoint, the
// sent-message cookie and page cache, and the full content policy so the browser proves no inline script is needed.
import node from "@astrojs/node";
import { defineConfig } from "astro/config";
import { aronia } from "../../dist/integration.js";

export default defineConfig({
  output: "server",
  adapter: node({ mode: "standalone" }),
  integrations: [aronia({ contentSecurity: {}, requireUrl: false })],
  logLevel: "error",
});
