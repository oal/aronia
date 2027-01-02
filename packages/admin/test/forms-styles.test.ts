// Forms' styles stay inside Forms: no :global rule, and only the custom properties the public README lists.
import { readFileSync, readdirSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";

const here = dirname(fileURLToPath(import.meta.url));
const formsDir = join(here, "..", "src", "pages", "forms");
const readme = readFileSync(join(here, "..", "..", "admin-extensions", "README.md"), "utf8");

function publicTokens(): Set<string> {
  const section = /^## Styling\s*\n([\s\S]*?)^## /m.exec(readme)?.[1] ?? "";
  const tokens = new Set<string>();
  for (const match of section.matchAll(/`(--[a-z0-9-]+)`(?:\s+to\s+`(--[a-z0-9-]+)`)?/g)) {
    const from = match[1]!;
    const to = match[2];
    if (to !== undefined) {
      const start = /^--space-(\d+)$/.exec(from);
      const end = /^--space-(\d+)$/.exec(to);
      if (start && end) {
        for (let n = Number(start[1]); n <= Number(end[1]); n++) tokens.add(`--space-${n}`);
        continue;
      }
    }
    tokens.add(from);
    if (to !== undefined) tokens.add(to);
  }
  return tokens;
}

describe("the Forms section's styles", () => {
  const files = readdirSync(formsDir).filter((name) => name.endsWith(".css"));

  it("has no :global rule", () => {
    expect(files.length).toBeGreaterThan(0);
    for (const name of files) {
      const css = readFileSync(join(formsDir, name), "utf8");
      expect(css, name).not.toMatch(/:global\b/);
    }
  });

  it("uses only tokens the public README lists", () => {
    const allowed = publicTokens();
    expect(allowed.has("--text")).toBe(true);
    expect(allowed.has("--space-5")).toBe(true);
    const outside: string[] = [];
    for (const name of files) {
      const css = readFileSync(join(formsDir, name), "utf8");
      for (const match of css.matchAll(/var\(\s*(--[a-z0-9-]+)/g)) {
        const token = match[1]!;
        if (!allowed.has(token)) outside.push(`${name}: ${token}`);
      }
    }
    expect(outside).toEqual([]);
  });
});
