// The README's code examples compile as written.
import { spawnSync } from "node:child_process";
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { createRequire } from "node:module";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";

const packageRoot = join(dirname(fileURLToPath(import.meta.url)), "..");
const readme = readFileSync(join(packageRoot, "README.md"), "utf8");

/** Every fenced ts or tsx block, in order, with its language. */
function examples(): { language: string; code: string }[] {
  const blocks: { language: string; code: string }[] = [];
  for (const match of readme.matchAll(/```(ts|tsx)\r?\n([\s\S]*?)\r?\n```/g)) {
    blocks.push({ language: match[1]!, code: match[2]! });
  }
  return blocks;
}

describe("the README's examples", () => {
  it("compile", () => {
    const blocks = examples();
    expect(blocks.length).toBeGreaterThanOrEqual(3);
    const dir = mkdtempSync(join(packageRoot, ".readme-types-"));
    try {
      blocks.forEach((block, index) => {
        writeFileSync(join(dir, `example-${index}.${block.language}`), `${block.code}\n`);
      });
      writeFileSync(
        join(dir, "tsconfig.json"),
        JSON.stringify({
          extends: "../tsconfig.json",
          compilerOptions: {
            noEmit: true,
            paths: {
              "@aronia-cms/admin-extensions": ["../src/index.ts"],
              "@aronia-cms/admin-extensions/vite": ["../src/vite.ts"],
            },
          },
          include: ["./*.ts", "./*.tsx"],
        }),
      );
      const require = createRequire(import.meta.url);
      const tsc = join(dirname(require.resolve("typescript/package.json")), "bin", "tsc");
      const result = spawnSync(process.execPath, [tsc, "-p", "tsconfig.json"], { cwd: dir, encoding: "utf8" });
      expect(result.status, `${result.stdout}${result.stderr}`).toBe(0);
    } finally {
      rmSync(dir, { recursive: true, force: true });
    }
  });
});
