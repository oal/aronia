// The Vite helper: shared modules stay external, files are hashed, CSS is one file, and extension.json names the
// entry script, the stylesheets and the API version the package was built with.
import { spawnSync } from "node:child_process";
import { mkdir, mkdtemp, readFile, readdir, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { pathToFileURL } from "node:url";
import { build } from "vite";
import { afterEach, describe, expect, it } from "vitest";
import {
  adminExtensionViteConfig,
  extensionManifest,
  EXTENSION_MANIFEST_FILE,
  EXTENSION_SHARED_MODULES,
} from "../src/vite.js";
import { ADMIN_EXTENSIONS_API_VERSION } from "../src/index.js";

const roots: string[] = [];

afterEach(async () => {
  await Promise.all(roots.splice(0).map((root) => rm(root, { recursive: true, force: true })));
});

async function fixture(): Promise<string> {
  const root = await mkdtemp(join(tmpdir(), "aronia-admin-extension-"));
  roots.push(root);
  await writeFile(join(root, "package.json"), JSON.stringify({ name: "week-extension", private: true, type: "module" }));
  await writeFile(
    join(root, "index.html"),
    `<!doctype html><html><body><div id="root"></div><script type="module" src="/src/index.tsx"></script></body></html>`,
  );
  await mkdir(join(root, "src"));
  await writeFile(join(root, "src/styles.css"), ".week { display: grid; }\n");
  await writeFile(join(root, "src/other.css"), ".other { color: rebeccapurple; }\n");
  await writeFile(
    join(root, "src/index.tsx"),
    `import { defineExtension, useAdminLanguage, TextInputField } from "@aronia-cms/admin-extensions";
import { useState } from "react";
import { createPortal } from "react-dom";
import "./styles.css";
import "./other.css";

function Week() {
  const language = useAdminLanguage();
  const [value, setValue] = useState("");
  return <TextInputField label={language} value={value} onChange={setValue} />;
}

export default defineExtension({ editors: { week: { component: Week } } });
export { createPortal };
`,
  );
  await writeFile(join(root, "tsconfig.json"), JSON.stringify({ compilerOptions: { jsx: "react-jsx" } }));
  return root;
}

async function moduleFile(root: string, path: string, text: string): Promise<void> {
  const file = join(root, "node_modules", path);
  await mkdir(dirname(file), { recursive: true });
  await writeFile(file, text);
}

/** The shared modules as the admin's import map supplies them. */
async function sharedModules(root: string): Promise<void> {
  await moduleFile(root, "react/package.json", JSON.stringify({ name: "react", version: "19.0.0", type: "module", exports: { ".": "./index.js", "./jsx-runtime": "./jsx-runtime.js" } }));
  await moduleFile(root, "react/index.js", "export function useSyncExternalStore(store) { return store; }\nexport function useState(value) { return [value, () => undefined]; }\n");
  await moduleFile(root, "react/jsx-runtime.js", "export function jsx(type, props) { return { type, props }; }\nexport const jsxs = jsx;\nexport const Fragment = Symbol.for('react.fragment');\n");
  await moduleFile(root, "react-dom/package.json", JSON.stringify({ name: "react-dom", version: "19.0.0", type: "module", exports: { ".": "./index.js" } }));
  await moduleFile(root, "react-dom/index.js", "export function createPortal(node) { return node; }\n");
  await moduleFile(root, "@aronia-cms/admin-extensions/package.json", JSON.stringify({ name: "@aronia-cms/admin-extensions", version: "0.1.0", type: "module", exports: { ".": "./index.js" } }));
  await moduleFile(root, "@aronia-cms/admin-extensions/index.js", "export function defineExtension(extension) { return extension; }\n");
}

/** A CommonJS dependency that reads NODE_ENV and requires React, as many published packages do. */
async function commonJsReactDependency(root: string): Promise<void> {
  await moduleFile(root, "react-user/package.json", JSON.stringify({ name: "react-user", version: "1.0.0", main: "index.js" }));
  await moduleFile(
    root,
    "react-user/index.js",
    `"use strict";
if (process.env.NODE_ENV !== "production") throw new Error("NODE_ENV is " + process.env.NODE_ENV);
var React = require("react");
module.exports = { useSyncExternalStore: React.useSyncExternalStore };
`,
  );
}

describe("the Vite helper", () => {
  it("names the API version the package was built with", () => {
    expect(extensionManifest("index-abc123.js", ["index-def456.css"])).toEqual({ api: ADMIN_EXTENSIONS_API_VERSION, script: "index-abc123.js", styles: ["index-def456.css"] });
  });

  it("keeps the shared modules external, hashes names and emits one CSS file", () => {
    const config = adminExtensionViteConfig({ root: "/tmp/example", entry: "src/entry.tsx", outDir: "build" });
    expect(config.root).toBe("/tmp/example");
    expect(config.base).toBe("./");
    expect(config.build?.outDir).toBe("build");
    expect(config.build?.cssCodeSplit).toBe(false);
    expect(config.build?.rollupOptions?.external).toBeUndefined();
    expect(config.define).toEqual({ "process.env.NODE_ENV": JSON.stringify("production") });
    expect(config.oxc).toEqual({ jsx: { development: false } });
    expect(EXTENSION_SHARED_MODULES).toEqual(["react", "react-dom", "react/jsx-runtime", "@aronia-cms/admin-extensions"]);
    expect(config.build?.rollupOptions?.output).toMatchObject({ entryFileNames: "index-[hash].js", chunkFileNames: "chunk-[hash].js" });
    expect(config.build?.lib).toMatchObject({ entry: "src/entry.tsx", formats: ["es"] });
  });

  it("builds a real extension to hashed files, one stylesheet and extension.json", async () => {
    const root = await fixture();
    const before = process.env["NODE_ENV"];
    process.env["NODE_ENV"] = "production";
    try {
      await build({ ...adminExtensionViteConfig({ root }), logLevel: "silent" });
    } finally {
      if (before === undefined) delete process.env["NODE_ENV"];
      else process.env["NODE_ENV"] = before;
    }
    const outDir = join(root, "dist");
    const files = (await readdir(outDir)).sort();
    const manifest = JSON.parse(await readFile(join(outDir, EXTENSION_MANIFEST_FILE), "utf8")) as { api: number; script: string; styles: string[] };
    expect(manifest.api).toBe(ADMIN_EXTENSIONS_API_VERSION);
    expect(manifest.script).toMatch(/^index-[A-Za-z0-9_-]+\.js$/);
    expect(manifest.styles).toHaveLength(1);
    expect(manifest.styles[0]).toMatch(/^index-[A-Za-z0-9_-]+\.css$/);
    expect(files).toEqual([EXTENSION_MANIFEST_FILE, manifest.script, manifest.styles[0]].sort());

    const script = await readFile(join(outDir, manifest.script), "utf8");
    expect(script).toMatch(/from\s*["']react["']/);
    expect(script).toMatch(/from\s*["']react\/jsx-runtime["']/);
    expect(script).toMatch(/from\s*["']react-dom["']/);
    expect(script).toMatch(/from\s*["']@aronia-cms\/admin-extensions["']/);
    // Everything else is bundled.
    expect(script).not.toMatch(/from\s*["']\.\/src/);
    expect(script).not.toMatch(/import\s*["'][^"']*\.css["']/);
    const styles = await readFile(join(outDir, manifest.styles[0]!), "utf8");
    expect(styles).toContain(".week{display:grid}");
    expect(styles).toContain(".other{color:#639}");
  });

  it("refuses a build that imports @aronia-cms/client at runtime, and says what to import instead", async () => {
    const root = await fixture();
    await writeFile(
      join(root, "src/index.tsx"),
      `import { isAroniaError } from "@aronia-cms/client";
import { defineExtension } from "@aronia-cms/admin-extensions";
export const check = isAroniaError;
export default defineExtension({ editors: {} });
`,
    );
    let message = "";
    try {
      await build({ ...adminExtensionViteConfig({ root }), logLevel: "silent" });
    } catch (error) {
      message = error instanceof Error ? error.message : String(error);
    }
    expect(message).toContain("must not bundle @aronia-cms/client");
    expect(message).toContain('import isAroniaError from "@aronia-cms/admin-extensions"');
    expect(message).toContain("useAuthoring()");
  });

  it("refuses a runtime import of @aronia-cms/client/authoring too", async () => {
    const root = await fixture();
    await writeFile(
      join(root, "src/index.tsx"),
      `import { createAuthoringClient } from "@aronia-cms/client/authoring";
import { defineExtension } from "@aronia-cms/admin-extensions";
export const make = createAuthoringClient;
export default defineExtension({ editors: {} });
`,
    );
    let message = "";
    try {
      await build({ ...adminExtensionViteConfig({ root }), logLevel: "silent" });
    } catch (error) {
      message = error instanceof Error ? error.message : String(error);
    }
    expect(message).toContain("must not bundle @aronia-cms/client/authoring");
    expect(message).toContain('import isAroniaError from "@aronia-cms/admin-extensions"');
    expect(message).toContain("useAuthoring()");
  });

  it("names import type when a named type import is refused under verbatimModuleSyntax, and allows import type", async () => {
    const root = await fixture();
    await writeFile(join(root, "tsconfig.json"), JSON.stringify({ compilerOptions: { jsx: "react-jsx", verbatimModuleSyntax: true } }));
    await writeFile(
      join(root, "src/index.tsx"),
      `import { type JsonValue } from "@aronia-cms/client";
import { defineExtension } from "@aronia-cms/admin-extensions";
const value: JsonValue = null;
export { value };
export default defineExtension({ editors: {} });
`,
    );
    let message = "";
    try {
      await build({ ...adminExtensionViteConfig({ root }), logLevel: "silent" });
    } catch (error) {
      message = error instanceof Error ? error.message : String(error);
    }
    expect(message).toContain("must not bundle @aronia-cms/client");
    expect(message).toContain("`import type`");

    await writeFile(
      join(root, "src/index.tsx"),
      `import type { JsonValue } from "@aronia-cms/client";
import { defineExtension } from "@aronia-cms/admin-extensions";
const value: JsonValue = null;
export { value };
export default defineExtension({ editors: {} });
`,
    );
    await build({ ...adminExtensionViteConfig({ root }), logLevel: "silent" });
  });

  it("refuses an alias whose resolved file is in @aronia-cms/client", async () => {
    const root = await fixture();
    const { createRequire } = await import("node:module");
    const clientFile = createRequire(import.meta.url).resolve("@aronia-cms/client");
    await writeFile(
      join(root, "src/index.tsx"),
      `import { isAroniaError } from "client-file";
import { defineExtension } from "@aronia-cms/admin-extensions";
export const check = isAroniaError;
export default defineExtension({ editors: {} });
`,
    );
    let message = "";
    try {
      await build({
        ...adminExtensionViteConfig({ root }),
        resolve: { alias: { "client-file": clientFile } },
        logLevel: "silent",
      });
    } catch (error) {
      message = error instanceof Error ? error.message : String(error);
    }
    expect(message).toContain("must not bundle @aronia-cms/client");
  });

  it("allows type-only imports from @aronia-cms/client", async () => {
    const root = await fixture();
    await writeFile(
      join(root, "src/index.tsx"),
      `import type { JsonValue } from "@aronia-cms/client";
import { type AuthoringResult } from "@aronia-cms/client/authoring";
import { defineExtension } from "@aronia-cms/admin-extensions";
const value: JsonValue = null;
const result: AuthoringResult<"access.mine"> | null = null;
export { value, result };
export default defineExtension({ editors: {} });
`,
    );
    await build({ ...adminExtensionViteConfig({ root }), logLevel: "silent" });
    const outDir = join(root, "dist");
    const manifest = JSON.parse(await readFile(join(outDir, EXTENSION_MANIFEST_FILE), "utf8")) as { script: string };
    const script = await readFile(join(outDir, manifest.script), "utf8");
    expect(script).not.toContain("@aronia-cms/client");
  });

  it("runs an extension that uses a CommonJS dependency requiring React, built in development mode", async () => {
    const root = await fixture();
    await commonJsReactDependency(root);
    await sharedModules(root);
    await writeFile(
      join(root, "src/index.tsx"),
      `import { defineExtension } from "@aronia-cms/admin-extensions";
import { useSyncExternalStore } from "react-user";

function Week() {
  const available = useSyncExternalStore;
  return <div>{typeof available}</div>;
}

export default defineExtension({ editors: { week: { component: Week } } });
`,
    );
    const before = process.env["NODE_ENV"];
    process.env["NODE_ENV"] = "development";
    try {
      await build({ ...adminExtensionViteConfig({ root }), logLevel: "silent" });
    } finally {
      if (before === undefined) delete process.env["NODE_ENV"];
      else process.env["NODE_ENV"] = before;
    }
    const outDir = join(root, "dist");
    const manifest = JSON.parse(await readFile(join(outDir, EXTENSION_MANIFEST_FILE), "utf8")) as { script: string };
    const scriptPath = join(outDir, manifest.script);
    const script = await readFile(scriptPath, "utf8");
    expect(script).toMatch(/from\s*["']react\/jsx-runtime["']/);
    expect(script).not.toMatch(/jsx-dev-runtime/);
    expect(script).not.toMatch(/process\.env\.NODE_ENV/);
    // Run it as a browser would: without process, and with the shared modules supplied.
    const run = spawnSync(
      process.execPath,
      [
        "--input-type=module",
        "-e",
        `delete globalThis.process;
const loaded = await import(${JSON.stringify(pathToFileURL(scriptPath).href)});
const Week = loaded.default.editors.week.component;
const element = Week();
console.log(element.type + ":" + element.props.children);
`,
      ],
      { encoding: "utf8" },
    );
    expect(run.stderr).toBe("");
    expect(run.status).toBe(0);
    expect(run.stdout.trim()).toBe("div:function");
  });
});
