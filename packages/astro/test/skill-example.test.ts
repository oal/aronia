import { spawnSync } from "node:child_process";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";

const packageRoot = join(dirname(fileURLToPath(import.meta.url)), "..");

/** The agent skill's Astro example is a committed fixture in `test/skill-example`; `astro check` type-checks it. */
describe("the skill's Astro example", () => {
  it("type-checks with astro check", () => {
    const result = spawnSync(join(packageRoot, "node_modules", ".bin", "astro"), ["check"], {
      cwd: join(packageRoot, "test", "skill-example"),
      encoding: "utf8",
    });
    expect(result.status, `${result.stdout}${result.stderr}`).toBe(0);
    expect(`${result.stdout}${result.stderr}`).toContain("0 errors");
  }, 30_000);
});
