// A site rendered on demand that has the middleware and not the integration (test/built-server.test.ts), or, with CONTENT_SECURITY set,
// the integration with the full policy.
import node from "@astrojs/node";
import { defineConfig } from "astro/config";
import { aronia } from "../../dist/integration.js";

const policy = process.env["CONTENT_SECURITY"] !== undefined;

export default defineConfig({
  output: "server",
  outDir: policy ? "./dist/policy" : "./dist/plain",
  adapter: node({ mode: "standalone" }),
  integrations: policy ? [aronia({ contentSecurity: {}, requireUrl: false })] : [],
  logLevel: "error",
});
