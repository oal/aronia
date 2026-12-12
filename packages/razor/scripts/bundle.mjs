// The built preview script is committed in src/Aronia.Razor/bundle, which the .NET package embeds (so `dotnet build` needs
// no Node). `node scripts/bundle.mjs` copies it there (run it after `pnpm build` when this package, @aronia-cms/preview or
// @aronia-cms/client changed); `--check` (part of `pnpm test`) fails while the committed one differs from the build.
import { copyFileSync, existsSync, mkdirSync, readFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const here = dirname(fileURLToPath(import.meta.url));
const built = resolve(here, "../dist/overlay.js");
const committed = resolve(here, "../../../src/Aronia.Razor/bundle/overlay.js");

if (!existsSync(built)) {
  console.error("No build in packages/razor/dist: run `pnpm --filter @aronia-cms/razor build` first.");
  process.exit(1);
}
if (process.argv.includes("--check")) {
  if (!existsSync(committed) || !readFileSync(built).equals(readFileSync(committed))) {
    console.error(
      "src/Aronia.Razor/bundle is out of date with packages/razor's build.\n" +
        "Run `pnpm build && pnpm --filter @aronia-cms/razor bundle` and commit src/Aronia.Razor/bundle.",
    );
    process.exit(1);
  }
  console.log("src/Aronia.Razor/bundle is current.");
} else {
  mkdirSync(dirname(committed), { recursive: true });
  copyFileSync(built, committed);
  console.log("Copied overlay.js to src/Aronia.Razor/bundle.");
}
