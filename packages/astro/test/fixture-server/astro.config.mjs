// A site rendered on demand that has the middleware and not the integration (test/built-server.test.ts).
import node from "@astrojs/node";
import { defineConfig } from "astro/config";

export default defineConfig({ output: "server", adapter: node({ mode: "standalone" }), logLevel: "error" });
