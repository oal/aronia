// The Vite helper: shared modules stay external, files are hashed, CSS is one file, and extension.json names the
// entry script, the stylesheets and the API version the package was built with.
import { mkdir, mkdtemp, readFile, readdir, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { build } from "vite";
import { afterEach, describe, expect, it } from "vitest";
import {
  adminExtensionViteConfig,
  extensionManifest,
  extensionViteConfig,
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
    expect(config.build?.rollupOptions?.external).toEqual([...EXTENSION_SHARED_MODULES]);
    expect(EXTENSION_SHARED_MODULES).toEqual(["react", "react-dom", "react/jsx-runtime", "@aronia-cms/admin-extensions"]);
    expect(config.build?.rollupOptions?.output).toMatchObject({ entryFileNames: "index-[hash].js", chunkFileNames: "chunk-[hash].js" });
    expect(config.build?.lib).toMatchObject({ entry: "src/entry.tsx", formats: ["es"] });
    expect(extensionViteConfig).toBe(adminExtensionViteConfig);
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
});
