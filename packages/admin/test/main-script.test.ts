// The admin's main script, which every page waits for: what main.tsx imports without `import()`. The field editors and
// the changeset page are chunks of their own, and one import from a module the shell uses would bring them all back.
import { existsSync, readFileSync } from "node:fs";
import { dirname, join, relative } from "node:path";
import { fileURLToPath } from "node:url";
import { expect, it } from "vitest";

const src = join(dirname(fileURLToPath(import.meta.url)), "..", "src");

function staticFrom(entry: string): string[] {
  const seen = new Set<string>();
  const visit = (file: string) => {
    if (seen.has(file)) return;
    seen.add(file);
    for (const [, from] of readFileSync(file, "utf8").matchAll(/^(?:import|export) (?!type\b)[^;"]*?from "(\.[^"]+)\.js";/gm)) {
      const path = join(dirname(file), from!);
      visit(existsSync(`${path}.tsx`) ? `${path}.tsx` : `${path}.ts`);
    }
  };
  visit(join(src, entry));
  return [...seen].map((f) => relative(src, f));
}

function mainScript(): string[] {
  return staticFrom("main.tsx");
}

it("leaves the field editors and the changeset page out of the main script", () => {
  const files = mainScript();
  expect(files).toContain("pages/content/NewEntry.tsx");
  expect(files.filter((f) => ["editor/Form.tsx", "editor/builtins.ts", "pages/ChangesetReview.tsx"].includes(f))).toEqual([]);
});

it("leaves the extension runtime and the section host out of the main script", () => {
  const files = mainScript();
  expect(files.filter((f) => ["extensions/runtime.tsx", "extensions/sections/runtime.tsx", "extensions/sections/SectionHost.tsx"].includes(f))).toEqual([]);
});

it("gives the section host no static path to the redirect dialog's entry picker", () => {
  const files = staticFrom("extensions/sections/SectionHost.tsx");
  expect(files).toContain("extensions/sections/CreateDialogs.tsx");
  expect(files).not.toContain("pages/content/RedirectDialog.tsx");
  expect(files).not.toContain("editor/Picker.tsx");
});
