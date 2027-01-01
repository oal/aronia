// The admin's shared entries for admin extensions (ADR 0046): the import map names this build's hashed files, and the
// React entry re-exports React's own export list, so the list cannot go stale.
import { createRequire } from "node:module";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { importMapPlugin, SHARED_ENTRIES, sharedModuleSource, type SharedReactModule } from "../vite.config.js";

const require = createRequire(import.meta.url);
const adminRoot = resolve(dirname(fileURLToPath(import.meta.url)), "..");

const ownExports = (name: SharedReactModule): string[] =>
  Object.keys(require(name) as Record<string, unknown>)
    .filter((key) => key !== "default" && key !== "__esModule" && /^[A-Za-z_$][A-Za-z0-9_$]*$/.test(key))
    .sort();

function exportedNames(source: string): string[] {
  return [...source.matchAll(/^export const ([A-Za-z_$][A-Za-z0-9_$]*) = Shared\["([A-Za-z_$][A-Za-z0-9_$]*)"\];$/gm)].map((match) => match[1]!);
}

describe("the shared entries of the admin's import map", () => {
  it("maps the four bare names an extension imports", () => {
    expect(SHARED_ENTRIES).toEqual({
      react: "react",
      "react-dom": "react-dom",
      "react-jsx-runtime": "react/jsx-runtime",
      "admin-extensions": "@aronia-cms/admin-extensions",
    });
  });

  it.each(["react", "react-dom", "react/jsx-runtime"] as const)("re-exports every named export of %s, read from the module itself", (name) => {
    const source = sharedModuleSource(name);
    expect(exportedNames(source)).toEqual(ownExports(name));
    expect(source).toContain(`import Shared from ${JSON.stringify(name)};`);
    expect(source).toContain("export default Shared;");
    expect(source).not.toContain("export *");
    // Every generated export is the module's own value.
    for (const key of ownExports(name)) expect(source).toContain(`export const ${key} = Shared[${JSON.stringify(key)}];`);
  });

  it("puts the import map directly after <head>, before every modulepreload and module script, with hashed files", () => {
    const plugin = importMapPlugin();
    const configure = plugin.configResolved as unknown as (config: { root: string; build: { outDir: string } }) => void;
    configure({ root: adminRoot, build: { outDir: "dist" } });
    const html = [
      "<!doctype html>",
      '<html lang="en">',
      "  <head>",
      '    <meta charset="utf-8" />',
      '    <script type="module" crossorigin src="/admin/static/index-AAA.js"></script>',
      '    <link rel="modulepreload" crossorigin href="/admin/static/react-impl-BBB.js">',
      "  </head>",
      '  <body><div id="root"></div></body>',
      "</html>",
    ].join("\n");
    const bundle: Record<string, unknown> = {
      "index.html": { type: "asset", fileName: "index.html", source: html },
      index: { type: "chunk", isEntry: true, name: "index", fileName: "static/index-AAA.js" },
      react: { type: "chunk", isEntry: true, name: "react", fileName: "static/react-CCC.js" },
      "react-dom": { type: "chunk", isEntry: true, name: "react-dom", fileName: "static/react-dom-DDD.js" },
      "react-jsx-runtime": { type: "chunk", isEntry: true, name: "react-jsx-runtime", fileName: "static/react-jsx-runtime-EEE.js" },
      "admin-extensions": { type: "chunk", isEntry: true, name: "admin-extensions", fileName: "static/admin-extensions-FFF.js" },
    };
    const generate = plugin.generateBundle as unknown as (options: unknown, bundle: Record<string, unknown>) => void;
    generate({}, bundle);
    const page = (bundle["index.html"] as { source: string }).source;
    const map = /<script type="importmap">(.*?)<\/script>/s.exec(page);
    expect(map).not.toBeNull();
    expect(JSON.parse(map![1]!)).toEqual({
      imports: {
        react: "/admin/static/react-CCC.js",
        "react-dom": "/admin/static/react-dom-DDD.js",
        "react/jsx-runtime": "/admin/static/react-jsx-runtime-EEE.js",
        "@aronia-cms/admin-extensions": "/admin/static/admin-extensions-FFF.js",
      },
    });
    expect(page.indexOf('<script type="importmap">')).toBe(page.indexOf("<head>") + "<head>".length);
    expect(page.indexOf('<script type="importmap">')).toBeLessThan(page.indexOf('rel="modulepreload"'));
    expect(page.indexOf('<script type="importmap">')).toBeLessThan(page.indexOf('<script type="module"'));
    // One file per shared module: the import map names each once.
    expect(new Set(Object.values(JSON.parse(map![1]!).imports as Record<string, string>)).size).toBe(4);
  });
});
