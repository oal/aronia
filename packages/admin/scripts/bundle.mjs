// The built review UI is committed in src/Aronia.Admin/bundle, which the .NET package embeds (so `dotnet build`
// needs no Node). `node scripts/bundle.mjs` copies dist/ there (run it after `pnpm build` when the UI changed);
// `--check` (part of `pnpm test`) fails while the committed bundle differs from dist/.
import { cpSync, existsSync, mkdirSync, readdirSync, readFileSync, rmSync, statSync } from "node:fs";
import { dirname, join, relative, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const here = dirname(fileURLToPath(import.meta.url));
const dist = resolve(here, "../dist");
const target = resolve(here, "../../../src/Aronia.Admin/bundle");

function files(root) {
  if (!existsSync(root)) return [];
  const out = [];
  const walk = (dir) => {
    for (const name of readdirSync(dir)) {
      const path = join(dir, name);
      if (statSync(path).isDirectory()) walk(path);
      else out.push(relative(root, path).split("\\").join("/"));
    }
  };
  walk(root);
  return out.sort();
}

if (!existsSync(join(dist, "index.html"))) {
  console.error("No build in packages/admin/dist: run `pnpm --filter @aronia-cms/admin build` first.");
  process.exit(1);
}

if (process.argv.includes("--check")) {
  const built = files(dist);
  const committed = files(target);
  const differs = built.length !== committed.length || built.some((f, i) => f !== committed[i] || !readFileSync(join(dist, f)).equals(readFileSync(join(target, f))));
  if (differs) {
    console.error(
      "src/Aronia.Admin/bundle is out of date with packages/admin's build.\n" +
        `  built:     ${built.join(", ")}\n  committed: ${committed.join(", ")}\n` +
        "Run `pnpm --filter @aronia-cms/admin build && pnpm --filter @aronia-cms/admin bundle` and commit src/Aronia.Admin/bundle.",
    );
    process.exit(1);
  }
  console.log("src/Aronia.Admin/bundle is current.");
} else {
  rmSync(target, { recursive: true, force: true });
  mkdirSync(target, { recursive: true });
  cpSync(dist, target, { recursive: true });
  console.log(`Copied ${files(target).length} files to ${relative(process.cwd(), target)}.`);
}
