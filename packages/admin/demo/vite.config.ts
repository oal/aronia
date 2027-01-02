import react from "@vitejs/plugin-react";
import { fileURLToPath } from "node:url";
import { defineConfig } from "vite";

// The admin demonstration (demo/main.tsx): self-contained static files in artifacts/admin-demo with relative URLs, so
// a site can serve it from any folder (the marketing site serves it from /admin-demo/). Its own build: the admin's
// (vite.config.ts, dist/) is untouched.
const here = (path: string) => fileURLToPath(new URL(path, import.meta.url));

export default defineConfig({
  root: here("."),
  base: "./",
  publicDir: here("public"),
  plugins: [react()],
  resolve: {
    alias: {
      "@aronia-cms/admin-extensions": here("../src/extensions/runtime.tsx"),
    },
  },
  build: {
    outDir: here("../../../artifacts/admin-demo"),
    emptyOutDir: true,
    assetsDir: "static",
    assetsInlineLimit: 0,
    modulePreload: { polyfill: false },
    sourcemap: false,
    target: "es2022",
    rollupOptions: {
      input: { index: here("index.html"), "preview/comments": here("preview-comments.ts") },
      // The preview page names it, and isn't built: public/ is copied as it is.
      output: { entryFileNames: (chunk) => (chunk.name === "preview/comments" ? "preview/comments.js" : "static/[name]-[hash].js") },
    },
  },
});
