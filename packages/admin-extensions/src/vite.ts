// @aronia-cms/admin-extensions/vite: the Vite library config of an admin extension. The shared modules
// stay external and resolve through the admin's import map; files are hashed; CSS is one file; and
// extension.json names the built files and the API version the package was built with.
import { existsSync, readFileSync, realpathSync } from "node:fs";
import { createRequire } from "node:module";
import { dirname, isAbsolute, join, sep } from "node:path";
import { esmExternalRequirePlugin, type Plugin, type UserConfig } from "vite";
import { ADMIN_EXTENSIONS_API_VERSION } from "./version.js";

/** Bare module names the admin's import map provides. Everything else an extension uses, it bundles. */
export const EXTENSION_SHARED_MODULES = [
  "react",
  "react-dom",
  "react/jsx-runtime",
  "@aronia-cms/admin-extensions",
] as const;

export const EXTENSION_MANIFEST_FILE = "extension.json";

export interface AdminExtensionViteOptions {
  /** The extension's entry module, relative to `root` (default `src/index.tsx`). */
  entry?: string;
  /** Output directory, relative to `root` (default `dist`). */
  outDir?: string;
  /** Vite's root (default `process.cwd()`). */
  root?: string;
  /** Whether to write source maps (default false). */
  sourcemap?: boolean;
}

/**
 * The manifest extension.json the host reads: its API version, its entry script and its stylesheets,
 * each a file name in the extension's output directory.
 */
export function extensionManifest(script: string, styles: readonly string[]): { api: typeof ADMIN_EXTENSIONS_API_VERSION; script: string; styles: readonly string[] } {
  return { api: ADMIN_EXTENSIONS_API_VERSION, script, styles };
}

/** Writes extension.json beside the build's hashed entry and stylesheets. */
function extensionManifestPlugin(): Plugin {
  return {
    name: "aronia-admin-extension-manifest",
    apply: "build",
    enforce: "post",
    generateBundle(_options, bundle) {
      const entries = Object.values(bundle).filter((item) => item.type === "chunk" && item.isEntry);
      if (entries.length !== 1) {
        throw new Error(`An admin extension build must have one entry chunk; it has ${entries.length}.`);
      }
      const script = entries[0]!.fileName.split("/").pop()!;
      const styles = Object.values(bundle)
        .filter((item) => item.type === "asset" && item.fileName.endsWith(".css"))
        .map((item) => item.fileName.split("/").pop()!)
        .sort();
      this.emitFile({
        type: "asset",
        fileName: EXTENSION_MANIFEST_FILE,
        source: `${JSON.stringify(extensionManifest(script, styles), null, 2)}\n`,
      });
    },
  };
}

/** The folder of the installed `@aronia-cms/client` package, found by walking up from its entry file. */
function clientPackageFolder(): string | null {
  try {
    let folder = dirname(createRequire(import.meta.url).resolve("@aronia-cms/client"));
    while (true) {
      const manifest = join(folder, "package.json");
      if (existsSync(manifest)) {
        try {
          if ((JSON.parse(readFileSync(manifest, "utf8")) as { name?: string }).name === "@aronia-cms/client") return realpathSync(folder);
        } catch {
          // Try the parent folder.
        }
      }
      const parent = dirname(folder);
      if (parent === folder) return null;
      folder = parent;
    }
  } catch {
    return null;
  }
}

/**
 * Refuses a build that would bundle `@aronia-cms/client`: `isAroniaError` must be the admin's copy (an instanceof
 * test, which a second copy answers false to), and the Authoring API client is the admin's `useAuthoring()`.
 * `import type` is erased before this sees it and stays allowed; `import { type X }` under `verbatimModuleSyntax`
 * is a runtime import and is refused like any other.
 */
function noClientBundlePlugin(): Plugin {
  const clientFolder = clientPackageFolder();
  const isClientFile = (id: string): boolean => {
    if (clientFolder === null) return false;
    const file = id.replace(/[?#].*$/, "");
    if (!isAbsolute(file)) return false;
    let real: string;
    try {
      real = realpathSync(file);
    } catch {
      real = file;
    }
    return real === clientFolder || real.startsWith(`${clientFolder}${sep}`);
  };
  const refuse = (source: string): never => {
    throw new Error(
      `An admin extension must not bundle ${source}. Use \`import type\` for types from "@aronia-cms/client". ` +
        'Instead import isAroniaError from "@aronia-cms/admin-extensions", ' +
        "and get the Authoring API client from useAuthoring().",
    );
  };
  return {
    name: "aronia-admin-extension-no-client",
    apply: "build",
    enforce: "pre",
    async resolveId(source, importer) {
      if (source === "@aronia-cms/client" || source.startsWith("@aronia-cms/client/")) return refuse(source);
      if (isClientFile(source)) return refuse("@aronia-cms/client");
      const resolved = await this.resolve(source, importer, { skipSelf: true });
      if (resolved !== null && isClientFile(resolved.id)) return refuse("@aronia-cms/client");
      return null;
    },
  };
}

/** The CSS output name, as `assets/name-[hash].css` or `index-[hash].css` for each stylesheet. */
function assetFileNames(): (asset: { name?: string | undefined; names?: readonly string[] | undefined }) => string {
  return (asset) => {
    const names = asset.names !== undefined ? asset.names : asset.name !== undefined ? [asset.name] : [];
    return names.some((name) => name.endsWith(".css")) ? "index-[hash][extname]" : "assets/[name]-[hash][extname]";
  };
}

/**
 * The Vite config for an admin extension: an ES library build with hashed `index-[hash].js` and
 * `index-[hash].css` names, the shared modules external, and extension.json written beside them.
 *
 * ```ts
 * import { defineConfig } from "vite";
 * import { adminExtensionViteConfig } from "@aronia-cms/admin-extensions/vite";
 * export default defineConfig(adminExtensionViteConfig());
 * ```
 */
export function adminExtensionViteConfig(options: AdminExtensionViteOptions = {}): UserConfig {
  const root = options.root ?? process.cwd();
  const entry = options.entry ?? "src/index.tsx";
  const outDir = options.outDir ?? "dist";
  return {
    root,
    base: "./",
    define: {
      "process.env.NODE_ENV": JSON.stringify("production"),
    },
    oxc: {
      jsx: {
        development: false,
      },
    },
    plugins: [noClientBundlePlugin(), esmExternalRequirePlugin({ external: [...EXTENSION_SHARED_MODULES] }), extensionManifestPlugin()],
    build: {
      outDir,
      emptyOutDir: true,
      sourcemap: options.sourcemap ?? false,
      target: "es2022",
      cssCodeSplit: false,
      assetsInlineLimit: 0,
      lib: {
        entry,
        formats: ["es"],
      },
      rollupOptions: {
        output: {
          entryFileNames: "index-[hash].js",
          chunkFileNames: "chunk-[hash].js",
          assetFileNames: assetFileNames() as never,
        },
      },
    },
  };
}
