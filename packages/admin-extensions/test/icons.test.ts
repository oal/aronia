// The icon names an extension's section may use match the shared fixture.
import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { ADMIN_ICON_NAMES } from "../src/sections.js";

const here = dirname(fileURLToPath(import.meta.url));

describe("section icons", () => {
  it("matches the shared fixture", () => {
    const fixture = JSON.parse(readFileSync(join(here, "../../../tests/fixtures/admin-sections/icons.json"), "utf8")) as { icons: string[] };
    expect(ADMIN_ICON_NAMES).toEqual(fixture.icons);
  });
});
