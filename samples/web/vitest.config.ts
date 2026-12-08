import viteReact from "@vitejs/plugin-react";
import { defineConfig } from "vitest/config";

// Unit tests for templates and helpers. The Start plugin isn't needed to render components.
export default defineConfig({
  plugins: [viteReact()],
  // e2e/ is the Playwright suite (scripts/e2e-testing.sh runs it against a running site).
  test: { include: ["test/**/*.test.{ts,tsx}"] },
});
