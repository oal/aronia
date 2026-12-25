import { spawnSync } from "node:child_process";
import { mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { createRequire } from "node:module";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";

const packageRoot = join(dirname(fileURLToPath(import.meta.url)), "..");
const components = join(packageRoot, "components");

/**
 * Astro builds don't type-check `.astro` frontmatter, so `tsc` over the package's test files never sees the components'
 * `Props` declarations. Extract each frontmatter into a `.ts` file beside the package and type-check it: a broken `Props`
 * (an interface extending a conditional intersection, say) fails here.
 */
describe("the .astro components' frontmatter", () => {
  it("type-checks", () => {
    const require = createRequire(import.meta.url);
    const tsc = join(dirname(require.resolve("typescript/package.json")), "bin", "tsc");
    // Same depth as `components/`, so relative imports (`../dist/components.js`) resolve as they do in the `.astro` file.
    const dir = mkdtempSync(join(packageRoot, ".astro-types-"));
    try {
      const files = readdirSync(components).filter((name) => name.endsWith(".astro"));
      expect(files.length).toBeGreaterThan(0);
      for (const name of files) {
        const source = readFileSync(join(components, name), "utf8");
        const frontmatter = /^---\r?\n([\s\S]*?)\r?\n---/.exec(source)?.[1];
        if (frontmatter === undefined) throw new Error(`${name} has no frontmatter`);
        const declaration = /^\s*(?:export\s+)?(?:type|interface)\s+Props\s*</m.exec(frontmatter);
        let count = 0;
        if (declaration !== null) {
          count = 1;
          let depth = 0;
          for (let i = declaration.index + declaration[0].length; i < frontmatter.length; i++) {
            const ch = frontmatter[i];
            if (ch === "<") depth++;
            else if (ch === ">") {
              if (depth === 0) break;
              depth--;
            } else if (ch === "," && depth === 0) count++;
          }
        }
        const props = count === 0 ? "Props" : `Props<${Array(count).fill("any").join(", ")}>`;
        const globals = `declare const Astro: { props: ${props}; locals: any };\ndeclare const Fragment: any;\n`;
        writeFileSync(join(dir, `${name.slice(0, -".astro".length)}.ts`), `${frontmatter}\n${globals}`);
      }
      writeFileSync(join(dir, "tsconfig.json"), JSON.stringify({ extends: "../tsconfig.json", include: ["./*.ts"] }));
      const result = spawnSync(process.execPath, [tsc, "-p", "tsconfig.json", "--noEmit"], { cwd: dir, encoding: "utf8" });
      expect(result.status, `${result.stdout}${result.stderr}`).toBe(0);
    } finally {
      rmSync(dir, { recursive: true, force: true });
    }
  });
});
