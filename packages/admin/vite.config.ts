import react from "@vitejs/plugin-react";
import { createRequire } from "node:module";
import { resolve } from "node:path";
import { fileURLToPath } from "node:url";
import type { Plugin } from "vite";
import { defineConfig } from "vitest/config";

const here = (path: string) => fileURLToPath(new URL(path, import.meta.url));

/**
 * The shared modules an admin extension may import by bare name, and the entry that exports each (ADR 0047:
 * `@aronia-cms/admin-extensions` is the runtime in `src/extensions/runtime.tsx`; the rest re-export React's and
 * React DOM's own exports).
 */
export const SHARED_ENTRIES: Readonly<Record<string, string>> = {
  react: "react",
  "react-dom": "react-dom",
  "react-jsx-runtime": "react/jsx-runtime",
  "admin-extensions": "@aronia-cms/admin-extensions",
};

const require = createRequire(import.meta.url);

/** The module names the shared React entries re-export. */
export type SharedReactModule = "react" | "react-dom" | "react/jsx-runtime";

const SHARED_MODULE_FILES: Readonly<Record<SharedReactModule, string>> = {
  react: here("./src/extensions/shared/react.ts"),
  "react-dom": here("./src/extensions/shared/react-dom.ts"),
  "react/jsx-runtime": here("./src/extensions/shared/jsx-runtime.ts"),
};

/**
 * The source of a shared React entry: every named export of the module, read from the module itself, so the list is
 * React's own and can't go stale. A module that adds an export has it in the admin's import map after the next build.
 */
export function sharedModuleSource(name: SharedReactModule): string {
  const module = require(name) as Record<string, unknown>;
  const names = Object.keys(module)
    .filter((key) => key !== "default" && key !== "__esModule" && /^[A-Za-z_$][A-Za-z0-9_$]*$/.test(key))
    .sort();
  return [
    `// Generated at build time from ${JSON.stringify(name)}'s own export list (see packages/admin/vite.config.ts).`,
    `import Shared from ${JSON.stringify(name)};`,
    "export default Shared;",
    ...names.map((key) => `export const ${key} = Shared[${JSON.stringify(key)}];`),
    "",
  ].join("\n");
}

/** Replaces the shared React entry sources with their generated named exports. */
export function sharedReactExportsPlugin(): Plugin {
  return {
    name: "aronia-shared-react-exports",
    enforce: "pre",
    load(id) {
      const clean = id.split("?")[0] ?? "";
      const found = (Object.entries(SHARED_MODULE_FILES) as [SharedReactModule, string][]).find(([, file]) => file === clean);
      return found === undefined ? null : sharedModuleSource(found[0]);
    },
  };
}

/**
 * Puts the import map of the shared entry chunks into index.html, directly after `<head>` and so before every
 * modulepreload link and module script. The host hashes the inline map's contents for its content security policy.
 */
export function importMapPlugin(): Plugin {
  let active = false;
  return {
    name: "aronia-import-map",
    apply: "build",
    enforce: "post",
    configResolved(config) {
      active = resolve(config.root) === resolve(here(".")) && resolve(config.root, config.build.outDir) === resolve(here("./dist"));
    },
    generateBundle(_options, bundle) {
      if (!active) return;
      const imports: Record<string, string> = {};
      for (const item of Object.values(bundle)) {
        if (item.type === "chunk" && item.isEntry && Object.hasOwn(SHARED_ENTRIES, item.name)) {
          imports[SHARED_ENTRIES[item.name]!] = `/admin/${item.fileName}`;
        }
      }
      const missing = Object.values(SHARED_ENTRIES).filter((name) => !Object.hasOwn(imports, name));
      if (missing.length > 0) throw new Error(`Shared entries missing from the admin build: ${missing.join(", ")}`);
      const page = bundle["index.html"];
      if (!page || page.type !== "asset") throw new Error("The admin build has no index.html.");
      const html = typeof page.source === "string" ? page.source : Buffer.from(page.source).toString("utf8");
      const tag = `<script type="importmap">${JSON.stringify({ imports })}</script>`;
      if (!/<head(?:\s[^>]*)?>/i.test(html)) throw new Error("The admin build's index.html has no head.");
      page.source = html.replace(/<head(?:\s[^>]*)?>/i, (head) => `${head}${tag}`);
    },
  };
}

// The bundle the host serves at /admin (Aronia.Admin embeds it): hashed files under /admin/static/ (/admin/assets is the
// media library's address), no inline scripts or styles (the page's CSP allows only 'self', plus the import map's hash),
// no module preload polyfill (an inline helper otherwise).
export default defineConfig({
  base: "/admin/",
  plugins: [sharedReactExportsPlugin(), react(), importMapPlugin()],
  // Forms imports the public API by name; in the admin's own build that is the runtime in src/extensions/runtime.tsx.
  resolve: {
    alias: {
      "@aronia-cms/admin-extensions": here("./src/extensions/runtime.tsx"),
    },
  },
  build: {
    outDir: "dist",
    emptyOutDir: true,
    assetsDir: "static",
    assetsInlineLimit: 0,
    modulePreload: { polyfill: false },
    sourcemap: false,
    target: "es2022",
    rollupOptions: {
      // The shared entries' exports must survive: an extension resolves them through the page's import map.
      preserveEntrySignatures: "exports-only",
      input: {
        index: here("./index.html"),
        react: here("./src/extensions/shared/react.ts"),
        "react-dom": here("./src/extensions/shared/react-dom.ts"),
        "react-jsx-runtime": here("./src/extensions/shared/jsx-runtime.ts"),
        "admin-extensions": here("./src/extensions/runtime.tsx"),
      },
      output: {
        entryFileNames: "static/[name]-[hash].js",
        chunkFileNames: "static/[name]-[hash].js",
        assetFileNames: "static/[name]-[hash][extname]",
      },
    },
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
