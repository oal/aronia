import react from "@vitejs/plugin-react";
import { defineConfig } from "vitest/config";

// The bundle the host serves at /admin (Aronia.Admin embeds it): hashed files under /admin/static/ (/admin/assets is the
// media library's address), no inline scripts or styles (the page's CSP allows only 'self'), no module preload polyfill
// (an inline helper otherwise).
export default defineConfig({
  base: "/admin/",
  plugins: [react()],
  build: {
    outDir: "dist",
    emptyOutDir: true,
    assetsDir: "static",
    assetsInlineLimit: 0,
    modulePreload: { polyfill: false },
    sourcemap: false,
    target: "es2022",
  },
  test: {
    environment: "happy-dom",
    // The preview pane's iframe stays empty: its messages are made by the tests.
    environmentOptions: { happyDOM: { settings: { disableIframePageLoading: true } } },
    include: ["test/**/*.test.{ts,tsx}"],
    setupFiles: ["test/setup.ts"],
    // The tests wait up to 10 seconds (test/setup.ts), and a busy machine takes its time.
    testTimeout: 30_000,
    hookTimeout: 60_000,
  },
});
